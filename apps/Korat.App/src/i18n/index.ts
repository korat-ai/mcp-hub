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

function readLanguage(): Language {
  try {
    const stored = window.localStorage.getItem(preferenceKey);
    if (supported(stored)) return stored;
  } catch {
    // Storage may be unavailable or require consent. In-memory selection still works.
  }
  return 'auto';
}

let preference = readLanguage();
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
  preference = readLanguage();
  notify();
}

function subscribe(listener: () => void) {
  if (listeners.size === 0) {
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
  } catch {
    // Keep the selection until this page closes.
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
