import { useEffect, useId, useState } from 'react';
import { useMessages } from '@/i18n';
import { onboardingMessages } from '@/i18n/onboarding';
import { Download } from 'lucide-react';
import { Button } from '@/components/ui/button';
import {
  fetchCliArchive,
  fetchCliCatalog,
  getArtifactLabel,
  getArtifactName,
  saveCliDownload,
  type CliCatalog,
} from '@/lib/verifiedDownloads';

type DownloadState =
  | { status: 'loading' | 'unavailable' }
  | { status: 'available'; catalog: CliCatalog; signal: AbortSignal };

export function HubCliDownloads({ hosted }: { hosted: boolean }) {
  const t = useMessages(onboardingMessages);
  const id = useId();
  const [state, setState] = useState<DownloadState>({ status: 'loading' });
  const [selection, setSelection] = useState('');
  const [download, setDownload] = useState<'idle' | 'pending' | 'error'>('idle');

  useEffect(() => {
    const controller = new AbortController();
    let expiryTimer: number | undefined;
    void fetchCliCatalog(controller.signal).then((catalog) => {
      if (controller.signal.aborted) return;
      setState({ status: 'available', catalog, signal: controller.signal });
      function expire() {
        const remaining = catalog.expiresAt - Date.now();
        if (remaining <= 0) {
          controller.abort();
          setState({ status: 'unavailable' });
        } else {
          expiryTimer = window.setTimeout(expire, Math.min(remaining, 2_147_483_647));
        }
      }
      expire();
    }).catch(() => {
      if (!controller.signal.aborted) setState({ status: 'unavailable' });
    });
    return () => {
      controller.abort();
      window.clearTimeout(expiryTimer);
    };
  }, []);

  if (state.status !== 'available') {
    if (hosted) return null;
    return (
      <p className="text-xs text-muted-foreground" role="status">
        {state.status === 'loading'
          ? t.checkingPackages
          : t.packagesUnavailable}
      </p>
    );
  }

  const { catalog, signal } = state;
  const selectedName = catalog.artifacts.length === 1 ? getArtifactName(catalog.artifacts[0]) : selection;
  const artifact = catalog.artifacts.find((entry) => getArtifactName(entry) === selectedName);
  const windows = artifact?.platform === 'win-x64';
  const canVerify = Boolean(globalThis.crypto?.subtle);
  const pending = download === 'pending';

  function catalogIsFresh() {
    if (signal.aborted) return false;
    if (catalog.expiresAt > Date.now()) return true;
    setState({ status: 'unavailable' });
    return false;
  }

  async function downloadArchive() {
    if (!artifact || !canVerify || pending || !catalogIsFresh()) return;
    setDownload('pending');
    try {
      const bytes = await fetchCliArchive(artifact, signal);
      if (!catalogIsFresh()) return;
      saveCliDownload(bytes, getArtifactName(artifact));
      setDownload('idle');
    } catch {
      if (catalogIsFresh()) setDownload('error');
    }
  }

  return (
    <div className={`min-w-0 space-y-3 py-1 ${hosted ? 'mt-3 border-t border-border pt-3' : ''}`}>
      <div className="grid min-w-0 gap-2 sm:grid-cols-[minmax(0,1fr)_auto] sm:items-end">
        <div className="min-w-0 space-y-1">
          <label htmlFor={id} className="block text-xs font-medium">{t.cliPlatform}</label>
          <select
            id={id}
            value={selectedName}
            disabled={pending}
            onChange={(event) => {
              setSelection(event.target.value);
              setDownload('idle');
            }}
            className="h-9 w-full rounded-md border border-input bg-background px-2 text-sm text-foreground focus-visible:outline-2 focus-visible:outline-ring"
          >
            {catalog.artifacts.length > 1 && <option value="">{t.choosePlatform}</option>}
            {catalog.artifacts.map((entry) => (
              <option key={getArtifactName(entry)} value={getArtifactName(entry)}>{getArtifactLabel(entry)}</option>
            ))}
          </select>
        </div>
        <Button type="button" size="sm" disabled={!artifact || pending || !canVerify} onClick={downloadArchive}>
          <Download aria-hidden />
          {pending ? t.checkingArchive : t.downloadArchive}
        </Button>
      </div>
      {artifact && (
        <dl className="space-y-1 text-xs text-muted-foreground">
          <dt>SHA-256</dt>
          <dd className="break-all font-mono text-foreground">{artifact.sha256}</dd>
        </dl>
      )}
      <div className="flex flex-wrap gap-x-4 gap-y-2">
        <button type="button" className="text-xs font-medium text-primary underline underline-offset-2" onClick={() => {
          if (catalogIsFresh()) saveCliDownload(catalog.manifest, 'manifest.json');
        }}>{t.downloadManifest}</button>
        <button type="button" className="text-xs font-medium text-primary underline underline-offset-2" onClick={() => {
          if (catalogIsFresh()) saveCliDownload(catalog.signature, 'manifest.sig');
        }}>{t.downloadSignature}</button>
      </div>
      <p className="text-xs text-muted-foreground">
        {t.verifySignature}
      </p>
      {artifact && (
        <p className="text-xs text-muted-foreground">
          {t.extractRename}{' '}<code>{windows ? 'Korat.Cli.exe' : 'Korat.Cli'}</code>{' '}{t.renameTo}{' '}
          <code>{windows ? 'korat.exe' : 'korat'}</code>{t.moveToPath}{' '}<code>PATH</code>{' '}{t.beforeSigningIn}
        </p>
      )}
      {!canVerify && <p className="text-xs text-muted-foreground">{t.verificationHttps}</p>}
      {download === 'error' && (
        <p role="alert" className="text-xs text-destructive">{t.downloadFailed}</p>
      )}
    </div>
  );
}
