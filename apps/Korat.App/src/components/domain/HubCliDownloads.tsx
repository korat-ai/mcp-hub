import { useId, useLayoutEffect, useState } from 'react';
import { useMessages } from '@/i18n';
import { onboardingMessages } from '@/i18n/onboarding';
import { Download } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { CommandLine } from '@/components/domain/CommandLine';
import {
  fetchCliArchive,
  fetchCliBundle,
  fetchCliCatalog,
  getCliBundleName,
  getArtifactLabel,
  getArtifactName,
  saveDownload,
  type CliCatalog,
} from '@/lib/verifiedDownloads';

type DownloadState =
  | { status: 'loading' | 'unavailable' }
  | { status: 'available'; catalog: CliCatalog; signal: AbortSignal; catalogIsFresh: () => boolean };

export function HubCliDownloads({ hosted }: { hosted: boolean }) {
  const t = useMessages(onboardingMessages);
  const id = useId();
  const [state, setState] = useState<DownloadState>({ status: 'loading' });
  const [selection, setSelection] = useState('');
  const [download, setDownload] = useState<'idle' | 'archive' | 'bundle' | 'error'>('idle');

  // Removal must abort verification and download before a pending operation can save its result.
  useLayoutEffect(() => {
    const controller = new AbortController();
    let expiryTimer: number | undefined;
    void fetchCliCatalog(controller.signal).then((catalog) => {
      if (controller.signal.aborted) return;
      function catalogIsFresh() {
        if (controller.signal.aborted) return false;
        if (catalog.expiresAt > Date.now()) return true;
        controller.abort();
        setState({ status: 'unavailable' });
        return false;
      }
      function expire() {
        if (!catalogIsFresh()) return;
        const remaining = catalog.expiresAt - Date.now();
        expiryTimer = window.setTimeout(expire, Math.min(remaining, 2_147_483_647));
      }
      setState({ status: 'available', catalog, signal: controller.signal, catalogIsFresh });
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

  const { catalog, signal, catalogIsFresh } = state;
  const selectedName = catalog.artifacts.length === 1 ? getArtifactName(catalog.artifacts[0]) : selection;
  const artifact = catalog.artifacts.find((entry) => getArtifactName(entry) === selectedName);
  const windows = artifact?.platform === 'win-x64';
  const canVerify = Boolean(globalThis.crypto?.subtle);
  const hasBundle = catalog.signatureSha256 !== null;
  const pending = download === 'archive' || download === 'bundle';

  async function downloadArtifact(kind: 'archive' | 'bundle') {
    if (!artifact || !canVerify || pending || (kind === 'bundle' && !hasBundle) || !catalogIsFresh()) return;
    setDownload(kind);
    try {
      const bytes = kind === 'bundle'
        ? await fetchCliBundle(catalog, artifact, signal)
        : await fetchCliArchive(artifact, signal);
      if (!catalogIsFresh()) return;
      saveDownload(bytes, kind === 'bundle' ? getCliBundleName(artifact) : getArtifactName(artifact));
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
        <Button type="button" size="sm" disabled={!artifact || pending || !canVerify} onClick={() => void downloadArtifact('archive')}>
          <Download aria-hidden />
          {download === 'archive' ? t.checkingArchive : t.downloadArchive}
        </Button>
      </div>
      {hasBundle && (
        <div className="min-w-0 space-y-2">
          <Button type="button" size="sm" variant="outline" className="h-auto min-h-9 max-w-full whitespace-normal" aria-describedby={`${id}-bundle`} disabled={!artifact || pending || !canVerify} onClick={() => void downloadArtifact('bundle')}>
            <Download aria-hidden />
            {download === 'bundle' ? t.preparingCliBundle : t.downloadCliBundle}
          </Button>
          <details className="min-w-0 space-y-2">
            <summary className="cursor-pointer py-1 text-xs font-medium text-foreground">{t.cliBundleSteps}</summary>
            <p id={`${id}-bundle`} className="text-xs text-muted-foreground">{t.cliBundleDescription}</p>
            {artifact && (
              <CommandLine command={`python3 -IB install_cli.py --bundle ${getCliBundleName(artifact)} --public-key release-public-key.pem --version ${artifact.version} --platform ${artifact.platform} --output ./korat-cli-${artifact.version}-${artifact.platform}`} />
            )}
          </details>
        </div>
      )}
      {artifact && (
        <dl className="space-y-1 text-xs text-muted-foreground">
          <dt>
            <span className="block wrap-anywhere font-mono text-foreground">{getArtifactName(artifact)}</span>
            SHA-256
          </dt>
          <dd className="break-all font-mono text-foreground">{artifact.sha256}</dd>
        </dl>
      )}
      <div className="flex flex-wrap gap-x-4 gap-y-2">
        <button type="button" className="text-xs font-medium text-primary underline underline-offset-2" onClick={() => {
          if (catalogIsFresh()) saveDownload(catalog.manifest, 'manifest.json');
        }}>{t.downloadManifest}</button>
        <button type="button" className="text-xs font-medium text-primary underline underline-offset-2" onClick={() => {
          if (catalogIsFresh()) saveDownload(catalog.signature, 'manifest.sig');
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
