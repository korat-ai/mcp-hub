import { getLocale } from '@/i18n';

const DASH = '—';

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
