import { useId, useLayoutEffect, useState } from 'react';
import { Download } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { useMessages } from '@/i18n';
import { sdkDownloadMessages } from '@/i18n/sdkDownloads';
import { saveDownload } from '@/lib/verifiedDownloads';
import { fetchSdkCatalog, fetchSdkPackage, getSdkArtifactName, getSdkLabel, type SdkCatalog } from '@/lib/verifiedSdkDownloads';

type CatalogState =
  | { status: 'loading' }
  | { status: 'unavailable' }
  | { status: 'available'; catalog: SdkCatalog; signal: AbortSignal; catalogIsFresh: () => boolean };

const selectClass = 'h-9 min-w-0 w-full rounded-md border border-input bg-background px-2 text-sm text-foreground focus-visible:outline-2 focus-visible:outline-ring';

export function HubSdkDownloads() {
  const t = useMessages(sdkDownloadMessages);
  const id = useId();
  const [attempt, setAttempt] = useState(0);

  return (
    <section aria-labelledby={id} className="min-w-0 space-y-3 rounded-lg border border-border p-3 sm:p-4">
      <h3 id={id} className="text-sm font-semibold">{t.title}</h3>
      <p className="text-xs text-muted-foreground">{t.description}</p>
      <SdkCatalogContent key={attempt} onRetry={() => setAttempt((value) => value + 1)} />
    </section>
  );
}

function SdkCatalogContent({ onRetry }: { onRetry: () => void }) {
  const t = useMessages(sdkDownloadMessages);
  const id = useId();
  const [state, setState] = useState<CatalogState>({ status: 'loading' });
  const [sdk, setSdk] = useState('');
  const [version, setVersion] = useState('');
  const [download, setDownload] = useState<'idle' | 'pending' | 'error'>('idle');

  // Abort synchronously on removal (including a closed setup dialog or changed method).
  // The abort flag also guards asynchronous work that cannot itself be canceled.
  useLayoutEffect(() => {
    const controller = new AbortController();
    let expiryTimer: number | undefined;
    void fetchSdkCatalog(controller.signal).then((catalog) => {
      if (controller.signal.aborted) return;
      function catalogIsFresh() {
        if (controller.signal.aborted) return false;
        if (catalog.expiresAt > Date.now()) return true;
        controller.abort();
        setState({ status: 'unavailable' });
        return false;
      }
      function scheduleExpiry() {
        if (!catalogIsFresh()) return;
        const remaining = catalog.expiresAt - Date.now();
        expiryTimer = window.setTimeout(scheduleExpiry, Math.min(remaining, 2_147_483_647));
      }
      setState({ status: 'available', catalog, signal: controller.signal, catalogIsFresh });
      scheduleExpiry();
    }).catch(() => {
      if (!controller.signal.aborted) setState({ status: 'unavailable' });
    });
    return () => {
      controller.abort();
      window.clearTimeout(expiryTimer);
    };
  }, []);

  if (state.status === 'loading') {
    return <p role="status" className="text-xs text-muted-foreground">{t.loading}</p>;
  }
  if (state.status === 'unavailable') {
    return (
      <div className="space-y-2">
        <p role="status" className="text-xs text-muted-foreground">{t.unavailable}</p>
        <Button type="button" variant="outline" onClick={onRetry}>{t.retry}</Button>
      </div>
    );
  }

  const { catalog, signal, catalogIsFresh } = state;
  const languages = [...new Set(catalog.artifacts.map((entry) => entry.sdk))];
  const versions = catalog.artifacts.filter((entry) => entry.sdk === sdk);
  const artifact = versions.find((entry) => entry.version === version);
  const canVerify = Boolean(globalThis.crypto?.subtle);
  const pending = download === 'pending';

  function downloadManifest() {
    if (catalogIsFresh()) saveDownload(catalog.manifest, 'manifest.json');
  }

  function downloadSignature() {
    if (catalogIsFresh()) saveDownload(catalog.signature, 'manifest.sig');
  }

  async function downloadPackage() {
    if (!artifact || !canVerify || pending || !catalogIsFresh()) return;
    setDownload('pending');
    try {
      const bytes = await fetchSdkPackage(artifact, signal);
      if (!catalogIsFresh()) return;
      saveDownload(bytes, getSdkArtifactName(artifact));
      setDownload('idle');
    } catch {
      if (catalogIsFresh()) setDownload('error');
    }
  }

  return (
    <div className="min-w-0 space-y-3">
      <div className="grid min-w-0 gap-2 sm:grid-cols-2">
        <div className="min-w-0 space-y-1">
          <label className="block text-xs font-medium" htmlFor={`${id}-language`}>{t.language}</label>
          <select
            id={`${id}-language`}
            className={selectClass}
            value={sdk}
            disabled={pending}
            onChange={(event) => {
              setSdk(event.target.value);
              setVersion('');
              setDownload('idle');
            }}
          >
            <option value="">{t.chooseLanguage}</option>
            {languages.map((entry) => <option key={entry} value={entry}>{getSdkLabel(entry)}</option>)}
          </select>
        </div>
        <div className="min-w-0 space-y-1">
          <label className="block text-xs font-medium" htmlFor={`${id}-version`}>{t.version}</label>
          <select
            id={`${id}-version`}
            className={selectClass}
            value={version}
            disabled={!sdk || pending}
            onChange={(event) => {
              setVersion(event.target.value);
              setDownload('idle');
            }}
          >
            <option value="">{t.chooseVersion}</option>
            {versions.map((entry) => <option key={entry.version} value={entry.version}>{entry.version}</option>)}
          </select>
        </div>
      </div>
      <Button type="button" size="lg" className="w-full sm:w-fit" disabled={!artifact || pending || !canVerify} onClick={downloadPackage}>
        <Download aria-hidden />
        {pending ? t.checking : t.download}
      </Button>
      {!canVerify && <p role="status" className="text-xs text-muted-foreground">{t.httpsRequired}</p>}
      {download === 'error' && (
        <div className="space-y-2">
          <p role="alert" className="text-xs text-destructive">{t.failed}</p>
          <Button type="button" className="max-w-full h-auto min-h-9 whitespace-normal" variant="outline" onClick={onRetry}>{t.refresh}</Button>
        </div>
      )}
      {artifact && (
        <div className="space-y-2 text-xs text-muted-foreground">
          <p className="wrap-anywhere font-mono text-foreground">{getSdkArtifactName(artifact)}</p>
          <dl>
            <dt>SHA-256</dt>
            <dd className="break-all font-mono text-foreground">{artifact.sha256}</dd>
          </dl>
        </div>
      )}
      <div className="flex flex-wrap gap-2">
        <Button type="button" variant="outline" className="max-w-full h-auto min-h-9 whitespace-normal" onClick={downloadManifest}>{t.manifest}</Button>
        <Button type="button" variant="outline" className="max-w-full h-auto min-h-9 whitespace-normal" onClick={downloadSignature}>{t.signature}</Button>
      </div>
      <p className="text-xs text-muted-foreground">{t.verification}</p>
    </div>
  );
}
