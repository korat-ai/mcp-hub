import { useLocale, useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import type { ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { api } from '@/lib/api';
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
  DialogTrigger,
} from '@/components/ui/dialog';

// Injected at build time by vite.config.ts (git short sha + ISO build time).
const COMMIT = (import.meta.env.VITE_COMMIT_SHA as string | undefined) ?? 'dev';
const BUILD_TIME = (import.meta.env.VITE_BUILD_TIME as string | undefined) ?? null;
const REPO_URL = 'https://github.com/korat-ai/mcp-hub';

function formatTime(iso: string | null, locale: string): string {
  if (!iso) return '—';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString(locale);
}

/** "registry.fly.io/korat-dev:deployment-01KT…" → "deployment-01KT…" */
function shortRelease(imageRef: string): string {
  const idx = imageRef.lastIndexOf(':');
  return idx >= 0 ? imageRef.slice(idx + 1) : imageRef;
}

function Row({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="flex items-baseline justify-between gap-4">
      <span className="text-[11px] uppercase tracking-wide text-muted-foreground shrink-0">{label}</span>
      <span className="text-[12px] font-mono text-right break-all">{children}</span>
    </div>
  );
}

/**
 * Small clickable build line at the bottom of the sidebar. Click opens a dialog
 * with fuller console build + server runtime details.
 */
export function VersionInfo() {
  const t = useMessages(shell);
  const locale = useLocale();
  const { data, isLoading, isError } = useQuery({
    queryKey: ['meta', 'version'],
    queryFn: () => api.meta.version(),
    staleTime: 5 * 60_000,
    retry: false,
  });

  return (
    <Dialog>
      <DialogTrigger asChild>
        <button
          type="button"
          title={t.versionDetail}
          className="px-[18px] py-2 text-left text-[10px] font-mono text-muted-foreground/60 hover:text-muted-foreground transition-colors border-t border-border/40"
        >
          {t.build} {COMMIT}
        </button>
      </DialogTrigger>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{t.version}</DialogTitle>
          <DialogDescription>{t.info}</DialogDescription>
        </DialogHeader>

        <div className="flex flex-col gap-4">
          {/* Maturity note — single source of truth for beta / Windows-alpha signals (#116) */}
          <p className="text-[11px] text-muted-foreground leading-relaxed">
            <span className="font-semibold text-primary">beta</span> · {t.maturity}{' '}
            <span className="font-semibold">{t.windows}</span> · {t.testing}
          </p>

          <section className="flex flex-col gap-1.5">
            <h3 className="text-[10px] font-semibold uppercase tracking-widest text-muted-foreground">
              {t.console}
            </h3>
            <Row label={t.commit}>
              {COMMIT !== 'dev' ? (
                <a href={`${REPO_URL}/commit/${COMMIT}`} target="_blank" rel="noreferrer">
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
            {isLoading && <p className="text-[12px] text-muted-foreground">{t.loading}</p>}
            {isError && <p className="text-[12px] text-muted-foreground">{t.unavailable}</p>}
            {data && (
              <>
                <Row label={t.environment}>{data.environment}</Row>
                <Row label={t.commit}>{data.commit}</Row>
                <Row label={t.region}>{data.region ?? '—'}</Row>
                <Row label={t.instance}>{data.machineId ?? '—'}</Row>
                {data.imageRef && <Row label={t.release}>{shortRelease(data.imageRef)}</Row>}
                <Row label={t.serverTime}>{formatTime(data.serverTimeUtc, locale)}</Row>
              </>
            )}
          </section>
        </div>
      </DialogContent>
    </Dialog>
  );
}
