import { getLocale } from '@/i18n';

const DASH = '—';

// Normalize valid UTC timestamps to sortable strings at .NET's 100 ns precision.
// Date.parse alone would discard the fractional digits beyond milliseconds.
export function utcTimestamp(value: unknown): string | null {
  if (typeof value !== 'string') return null;
  const match = /^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?(?:Z|\+00:00)$/.exec(value);
  if (!match || match[0] !== value || value.startsWith('0000-')) return null;
  const [, seconds, fraction = ''] = match;
  const milliseconds = Date.parse(`${seconds}Z`);
  if (!Number.isFinite(milliseconds) || new Date(milliseconds).toISOString().slice(0, 19) !== seconds) return null;
  return `${seconds}.${fraction.padEnd(7, '0')}`;
}

export function formatTimestamp(iso: string | null | undefined): string {
  if (!iso) return DASH;
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  return d.toLocaleString(getLocale());
}

export function relativeFromNow(iso: string | null | undefined, nowMs = Date.now()): string {
  if (!iso) return DASH;
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  const deltaSec = Math.round((nowMs - d.getTime()) / 1000);
  const locale = getLocale();
  if (deltaSec < 5) return { en: 'just now', ru: 'только что', es: 'ahora mismo' }[locale];
  if (locale !== 'en') {
    const format = new Intl.RelativeTimeFormat(locale, { numeric: 'always' });
    if (deltaSec < 60) return format.format(-deltaSec, 'second');
    if (deltaSec < 3600) return format.format(-Math.floor(deltaSec / 60), 'minute');
    if (deltaSec < 86400) return format.format(-Math.floor(deltaSec / 3600), 'hour');
    return format.format(-Math.floor(deltaSec / 86400), 'day');
  }
  if (deltaSec < 60) return `${deltaSec}s ago`;
  if (deltaSec < 3600) return `${Math.floor(deltaSec / 60)}m ago`;
  if (deltaSec < 86400) return `${Math.floor(deltaSec / 3600)}h ago`;
  return `${Math.floor(deltaSec / 86400)}d ago`;
}
