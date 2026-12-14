import { formatMessage, useLocale, type Locale } from '@/i18n';
import { shell } from '@/i18n/shell';
import { useEffect, useState } from 'react';
import { useLastSynced } from '@/hooks/useLastSynced';
import { POLL_FRESH_THRESHOLD_MS } from '@/lib/polling';

function formatSecondsAgo(updatedAtMs: number | null, nowMs: number, locale: Locale): string {
  const t = shell[locale];
  if (!updatedAtMs) return t.syncing;
  const sec = Math.max(0, Math.floor((nowMs - updatedAtMs) / 1000));
  if (sec < 5) return t.synced;
  return formatMessage(t.seconds, { number: sec.toLocaleString(locale) });
}

export function SyncIndicator() {
  const locale = useLocale();
  const t = shell[locale];
  const sync = useLastSynced();
  const [now, setNow] = useState(() => Date.now());

  useEffect(() => {
    const id = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(id);
  }, []);

  // Poll is failing — red "offline" pill instead of the dimming "synced Ns
  // ago" text (design ref shell.jsx:143-163, mode:'error').
  if (sync.status === 'error') {
    return (
      <span
        role="status"
        className="inline-flex items-center gap-1.5 h-[26px] rounded-full border border-destructive/30 px-2.5 text-xs font-mono text-destructive"
      >
        <span aria-hidden="true" className="inline-block size-1.5 rounded-full bg-destructive" />
        {t.offline}
      </span>
    );
  }

  // "Fresh" = within POLL_FRESH_THRESHOLD_MS of last update (5s polling tick + 1s render slack)
  const fresh = sync.status === 'live' && now - sync.updatedAt < POLL_FRESH_THRESHOLD_MS;

  return (
    <div className="flex items-center gap-2 text-xs font-mono text-muted-foreground">
      <span
        aria-hidden="true"
        className={
          'inline-block size-2 rounded-full transition-opacity ' +
          (fresh ? 'bg-primary animate-pulse' : 'bg-muted-foreground/40')
        }
      />
      <span className="max-[980px]:sr-only">{formatSecondsAgo(sync.updatedAt, now, locale)}</span>
    </div>
  );
}

/**
 * Compact status dot for the mobile top bar — just the coloured pulse dot,
 * no text, with an accessible label so screen readers know the sync state.
 */
export function SyncDot() {
  const locale = useLocale();
  const t = shell[locale];
  const sync = useLastSynced();
  const [now, setNow] = useState(() => Date.now());

  useEffect(() => {
    const id = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(id);
  }, []);

  if (sync.status === 'error') {
    return (
      <span
        role="status"
        aria-label={t.offline}
        title={t.offline}
        className="inline-block size-2 rounded-full bg-destructive"
      />
    );
  }

  const fresh = sync.status === 'live' && now - sync.updatedAt < POLL_FRESH_THRESHOLD_MS;
  const label = formatSecondsAgo(sync.updatedAt, now, locale);

  return (
    <span
      role="status"
      aria-label={label}
      title={label}
      className={
        'inline-block size-2 rounded-full transition-opacity ' +
        (fresh ? 'bg-primary animate-pulse' : 'bg-muted-foreground/40')
      }
    />
  );
}
