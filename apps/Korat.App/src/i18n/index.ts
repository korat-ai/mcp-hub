import { useSyncExternalStore } from 'react';

export const locales = ['en', 'ru', 'es'] as const;
export type Locale = typeof locales[number];
export type Language = Locale | 'auto';
const preferenceKey = 'korat:language';
const listeners = new Set<() => void>();

function supported(value: unknown): value is Locale {
  return locales.some(locale => locale === value);
}

export function browserLocale(preferences: readonly string[]): Locale {
  for (const tag of preferences) {
    try {
      const language = new Intl.Locale(tag).language;
      if (supported(language)) return language;
    } catch {
      // Ignore malformed entries and keep trying the user's next preference.
    }
  }
  return 'en';
}

function readLanguage(): Language | undefined {
  try {
    const stored = window.localStorage.getItem(preferenceKey);
    return supported(stored) ? stored : 'auto';
  } catch {
    // Storage may be unavailable or require consent. In-memory selection still works.
  }
  return undefined;
}

// Also tell first-party HTTPS pages and request-scoped email renderers the
// manual choice. Automatic uses the browser's own Accept-Language header.
const languageCookie = '__Host-korat-language=';
function syncLanguageCookie(value: Language) {
  try {
    if (window.location.protocol !== 'https:') return;
    const current = document.cookie.split('; ').find(part => part.startsWith(languageCookie));
    const selected = value === 'auto' ? '' : value;
    if (!selected && !current) return;
    if (current === languageCookie + selected && selected) return;
    document.cookie = languageCookie + selected +
      '; Path=/; Secure; SameSite=Lax; Max-Age=' + (selected ? '31536000' : '0');
  } catch {
    // Cookie restrictions must not interrupt sign-in or a local language switch.
  }
}

let preference = readLanguage() ?? 'auto';
export function getLocale(): Locale {
  if (preference !== 'auto') return preference;
  return typeof navigator === 'undefined' ? 'en'
    : browserLocale(navigator.languages?.length ? navigator.languages : [navigator.language]);
}

function notify() {
  if (typeof document !== 'undefined') document.documentElement.lang = getLocale();
  for (const listener of listeners) listener();
}

function onStorage(event: StorageEvent) {
  if (event.key !== preferenceKey && event.key !== null) return;
  const stored = readLanguage();
  if (!stored) return;
  preference = stored;
  syncLanguageCookie(preference);
  notify();
}

function subscribe(listener: () => void) {
  if (listeners.size === 0) {
    // Migrate a preference saved by a previous console without persisting
    // an in-memory choice when storage has been denied.
    if (readLanguage() === preference) syncLanguageCookie(preference);
    window.addEventListener('languagechange', notify);
    window.addEventListener('storage', onStorage);
    document.documentElement.lang = getLocale();
  }
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
    if (listeners.size === 0) {
      window.removeEventListener('languagechange', notify);
      window.removeEventListener('storage', onStorage);
    }
  };
}

export function setLanguage(value: Language) {
  if (value !== 'auto' && !supported(value)) return;
  preference = value;
  try {
    if (value === 'auto') window.localStorage.removeItem(preferenceKey);
    else window.localStorage.setItem(preferenceKey, value);
    syncLanguageCookie(value);
  } catch {
    // Keep the selection in memory. Cookies may still be writable, so
    // discard an older server override without persisting a new one.
    syncLanguageCookie('auto');
  }
  notify();
}

export function useLanguage(): Language {
  return useSyncExternalStore(subscribe, () => preference);
}

export function useLocale(): Locale {
  return useSyncExternalStore(subscribe, getLocale);
}

type Messages = Record<string, string>;
type Localized<T extends Messages> = Record<Locale, T>;

// English defines the interface. A missing or extra key in a translation fails tsc.
export function defineMessages<K extends string>(messages: {
  en: Record<K, string>;
  ru: Record<NoInfer<K>, string>;
  es: Record<NoInfer<K>, string>;
}): Localized<Record<K, string>> {
  return messages;
}

export function useMessages<T extends Messages>(messages: Localized<T>): T {
  return messages[useLocale()];
}

export function formatMessage(template: string, values: Record<string, string | number>): string {
  return template.replace(/\{(\w+)\}/g, (placeholder, key: string) => (
    Object.hasOwn(values, key) ? String(values[key]) : placeholder
  ));
}
