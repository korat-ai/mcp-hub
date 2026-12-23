import { useLocale, useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import { useId, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Info } from 'lucide-react';
import { api } from '@/lib/api';
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
  DialogTrigger,
} from '@/components/ui/dialog';

// Injected at build time by vite.config.ts (git revision + ISO build time).
const COMMIT = (import.meta.env.VITE_COMMIT_SHA as string | undefined) ?? 'dev';
const SHORT_COMMIT = COMMIT.slice(0, 8);
const BUILD_TIME = (import.meta.env.VITE_BUILD_TIME as string | undefined) ?? null;
const REPO_URL = 'https://github.com/korat-ai/mcp-hub';

function formatTime(iso: unknown, locale: string): string {
  if (typeof iso !== 'string' || !iso) return '—';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString(locale);
}

/** "registry.fly.io/korat-dev:deployment-01KT…" → "deployment-01KT…" */
function shortRelease(imageRef: string): string {
  const idx = imageRef.lastIndexOf(':');
  return idx >= 0 ? imageRef.slice(idx + 1) : imageRef;
}

function isFullCommit(value: unknown): value is string {
  return typeof value === 'string' && /^[a-f0-9]{40}$/i.test(value) && value !== '0'.repeat(40);
}

function compareRevisions(consoleCommit: unknown, serverCommit: unknown) {
  if (!isFullCommit(consoleCommit) || !isFullCommit(serverCommit)) return 'versionUnknown';
  return consoleCommit.toLowerCase() === serverCommit.toLowerCase() ? 'versionMatch' : 'versionMismatch';
}

function metadataValue(value: unknown): string {
  return typeof value === 'string' ? value : '—';
}

function Row({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="flex flex-col gap-0.5 sm:flex-row sm:items-baseline sm:justify-between sm:gap-4">
      <span className="text-[11px] uppercase tracking-wide text-muted-foreground shrink-0">{label}</span>
      <span className="min-w-0 text-[12px] font-mono break-all sm:text-right">{children}</span>
    </div>
  );
}

function VersionDetails() {
  const t = useMessages(shell);
  const locale = useLocale();
  // Each opening mounts a separate query so neither cached data nor an earlier
  // in-flight check can stand in for a fresh response.
  const instance = useId();
  const version = useQuery({
    queryKey: ['meta', 'version', instance],
    queryFn: ({ signal }) => api.meta.version(signal),
    gcTime: 0,
    // Attempt the check now. An offline opening must not queue a later request.
    networkMode: 'always',
    retry: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    refetchOnMount: 'always',
    refetchInterval: false,
  });
  const checking = version.fetchStatus === 'fetching';
  const data = version.isSuccess && version.isFetchedAfterMount && version.fetchStatus === 'idle'
    ? version.data : undefined;
  const status = checking ? 'versionChecking' : compareRevisions(COMMIT, data?.commit);

  return (
    <div
      role="region"
      aria-label={t.info}
      tabIndex={0}
      className="min-h-0 min-w-0 space-y-4 overflow-y-auto wrap-anywhere rounded-sm focus-visible:outline-2 focus-visible:outline-[var(--takt-focus)]"
    >
      <p role="status" className="rounded-lg border bg-muted/50 px-3 py-2 text-sm leading-snug">
        {t[status]}
      </p>

      {/* Maturity note — single source of truth for beta / Windows-alpha signals (#116) */}
      <p className="text-[11px] text-muted-foreground leading-relaxed">
        <span className="font-semibold text-foreground">beta</span> · {t.maturity}{' '}
        <span className="font-semibold">{t.windows}</span> · {t.testing}
      </p>

      <section className="flex flex-col gap-1.5">
        <h3 className="text-[10px] font-semibold uppercase tracking-widest text-muted-foreground">
          {t.console}
        </h3>
        <Row label={t.commit}>
          {COMMIT !== 'dev' ? (
            <a href={`${REPO_URL}/commit/${COMMIT}`} target="_blank" rel="noreferrer" className="underline underline-offset-2">
              {COMMIT}
            </a>
          ) : (
            COMMIT
          )}
        </Row>
        <Row label={t.built}>{formatTime(BUILD_TIME, locale)}</Row>
      </section>

      <section className="flex flex-col gap-1.5">
        <h3 className="text-[10px] font-semibold uppercase tracking-widest text-muted-foreground">
          {t.server}
        </h3>
        {checking && <p className="text-[12px] text-muted-foreground">{t.loading}</p>}
        {!checking && !data && <p className="text-[12px] text-muted-foreground">{t.unavailable}</p>}
        {data && (
          <>
            <Row label={t.environment}>{metadataValue(data.environment)}</Row>
            <Row label={t.commit}>{metadataValue(data.commit)}</Row>
            <Row label={t.region}>{metadataValue(data.region)}</Row>
            <Row label={t.instance}>{metadataValue(data.machineId)}</Row>
            {typeof data.imageRef === 'string' && data.imageRef && <Row label={t.release}>{shortRelease(data.imageRef)}</Row>}
            <Row label={t.serverTime}>{formatTime(data.serverTimeUtc, locale)}</Row>
          </>
        )}
      </section>
    </div>
  );
}

/**
 * Compact build label in the header. Opens a dialog
 * with fuller console build + server runtime details.
 */
export function VersionInfo() {
  const t = useMessages(shell);
  const [open, setOpen] = useState(false);

  return (
    <Dialog open={open} onOpenChange={setOpen}>
      <DialogTrigger asChild>
        <button
          type="button"
          title={t.versionDetail}
          className="inline-flex min-h-11 shrink-0 items-center gap-1 px-1 text-[11px] font-mono text-[var(--takt-muted)] hover:text-[var(--takt-ink)] hover:underline focus-visible:outline-2 focus-visible:outline-[var(--takt-focus)]"
        >
          <Info className="hidden size-3.5 max-[359px]:inline-block" aria-hidden="true" />
          <span className="max-[359px]:sr-only">{t.build}</span>{' '}{SHORT_COMMIT}
        </button>
      </DialogTrigger>
      <DialogContent className="max-h-[calc(100dvh-24px)] grid-cols-[minmax(0,1fr)] grid-rows-[auto_minmax(0,1fr)] max-sm:max-w-[calc(100%-24px)] max-sm:gap-3 max-sm:p-[16px]">
        <DialogHeader className="pr-8">
          <DialogTitle>{t.version}</DialogTitle>
          <DialogDescription className="max-sm:sr-only">{t.info}</DialogDescription>
        </DialogHeader>
        {open && <VersionDetails />}
      </DialogContent>
    </Dialog>
  );
}
