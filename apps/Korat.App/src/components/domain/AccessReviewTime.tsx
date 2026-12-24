import { locales, useLocale, type Locale } from '@/i18n';

const formatters = Object.fromEntries(locales.map(locale => [
  locale, new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeStyle: 'medium', timeZone: 'UTC' }),
])) as Record<Locale, Intl.DateTimeFormat>;

export function AccessReviewTime({ value }: { value: string }) {
  const locale = useLocale();
  return <time dateTime={value}>{formatters[locale].format(new Date(value))} UTC</time>;
}
