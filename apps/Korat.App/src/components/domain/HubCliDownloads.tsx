import { useEffect, useId, useState } from 'react';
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
          ? 'Checking this Hub for CLI packages…'
          : 'No verified CLI packages are available from this Hub. Ask your Hub administrator for the approved installer.'}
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
          <label htmlFor={id} className="block text-xs font-medium">CLI version and platform</label>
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
            {catalog.artifacts.length > 1 && <option value="">Choose a version and platform</option>}
            {catalog.artifacts.map((entry) => (
              <option key={getArtifactName(entry)} value={getArtifactName(entry)}>{getArtifactLabel(entry)}</option>
            ))}
          </select>
        </div>
        <Button type="button" size="sm" disabled={!artifact || pending || !canVerify} onClick={downloadArchive}>
          <Download aria-hidden />
          {pending ? 'Checking archive…' : 'Download from this Hub'}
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
        }}>Download manifest</button>
        <button type="button" className="text-xs font-medium text-primary underline underline-offset-2" onClick={() => {
          if (catalogIsFresh()) saveCliDownload(catalog.signature, 'manifest.sig');
        }}>Download signature</button>
      </div>
      <p className="text-xs text-muted-foreground">
        Verify the manifest signature (RSA PKCS#1 v1.5 with SHA-256) using the release public key from your Hub administrator before installing.
      </p>
      {artifact && (
        <p className="text-xs text-muted-foreground">
          After verification, extract the archive, rename <code>{windows ? 'Korat.Cli.exe' : 'Korat.Cli'}</code> to{' '}
          <code>{windows ? 'korat.exe' : 'korat'}</code>, and put it in a directory on your <code>PATH</code> before signing in.
        </p>
      )}
      {!canVerify && <p className="text-xs text-muted-foreground">Open this Hub over HTTPS to verify and download an archive in your browser.</p>}
      {download === 'error' && (
        <p role="alert" className="text-xs text-destructive">The download is unavailable or failed verification. Refresh to check for a new catalog, then try again.</p>
      )}
    </div>
  );
}
