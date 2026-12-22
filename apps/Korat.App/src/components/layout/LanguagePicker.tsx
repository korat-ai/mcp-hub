import { Globe2 } from 'lucide-react';
import { locales, setLanguage, useLanguage, useLocale, useMessages } from '@/i18n';
import type { Language, Locale } from '@/i18n';
import { shell } from '@/i18n/shell';

const names: Record<Locale, string> = { en: 'English', ru: 'Русский', es: 'Español' };

export function LanguagePicker() {
  const preference = useLanguage();
  const locale = useLocale();
  const text = useMessages(shell);
  return (
    <label className="relative flex min-h-11 min-w-11 shrink-0 items-center gap-1 rounded-sm px-1.5 text-xs font-medium hover:bg-[var(--takt-lift)] focus-within:ring-2 focus-within:ring-[var(--takt-focus)]">
      <Globe2 aria-hidden="true" className="size-4" />
      <span aria-hidden="true">{locale.toUpperCase()}</span>
      <select aria-label={text.language} title={text.language}
        className="absolute inset-0 size-full cursor-pointer opacity-0"
        value={preference} onChange={event => setLanguage(event.target.value as Language)}>
        <option value="auto">{text.automatic}</option>
        {locales.map(key => <option key={key} lang={key} value={key}>{names[key]}</option>)}
      </select>
    </label>
  );
}
