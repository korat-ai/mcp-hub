import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { LanguagePicker } from '@/components/layout/LanguagePicker';
import { browserLocale, formatMessage, getLocale, setLanguage, useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import { sharingMessages } from '@/i18n/sharing';
import { formatTimestamp, relativeFromNow } from '@/lib/time';

function Header() {
  const t = useMessages(shell);
  return <><LanguagePicker /><h1>{t.catalog}</h1></>;
}

beforeEach(() => {
  // Some Node versions expose an unavailable global storage. Model each browser explicitly.
  const values = new Map<string, string>();
  vi.stubGlobal('localStorage', {
    getItem: (key: string) => values.get(key) ?? null,
    setItem: (key: string, value: string) => { values.set(key, value); },
    removeItem: (key: string) => { values.delete(key); },
  });
});

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  act(() => setLanguage('auto'));
});

describe('browser language and explicit preference', () => {
  it('respects the first supported language including regional tags and skips malformed preferences', () => {
    expect(browserLocale(['fr-FR', 'es-MX', 'en'])).toBe('es');
    expect(browserLocale(['not_a_locale!', 'ru-KZ', 'es'])).toBe('ru');
    expect(browserLocale(['en-AU', 'ru'])).toBe('en');
    expect(browserLocale(['de', 'pt-BR'])).toBe('en');
    expect(browserLocale([])).toBe('en');
  });

  it('uses native language names and changes only the browser preference', async () => {
    const user = userEvent.setup();
    const preferences = vi.spyOn(window.navigator, 'languages', 'get').mockReturnValue(['es-MX']);
    const persist = vi.spyOn(window.localStorage, 'setItem');
    render(<Header />);
    expect(screen.getByRole('heading')).toHaveTextContent('Catálogo');
    const picker = screen.getByRole('combobox', { name: 'Idioma' });
    expect(picker).toHaveValue('auto');
    for (const name of ['English', 'Русский', 'Español']) {
      expect(screen.getByRole('option', { name })).toBeInTheDocument();
    }
    await user.selectOptions(picker, 'ru');
    expect(screen.getByRole('combobox', { name: 'Язык' })).toHaveValue('ru');
    expect(document.documentElement.lang).toBe('ru');
    expect(screen.getByRole('heading')).toHaveTextContent('Каталог');
    expect(persist.mock.calls).toEqual([['korat:language', 'ru']]);
    preferences.mockReturnValue(['en-GB']);
    act(() => { window.dispatchEvent(new Event('languagechange')); });
    expect(document.documentElement.lang).toBe('ru');
    await user.selectOptions(picker, 'auto');
    expect(window.localStorage.getItem('korat:language')).toBeNull();
    expect(screen.getByRole('heading')).toHaveTextContent('Catalog');
    preferences.mockReturnValue(['es-AR']);
    act(() => { window.dispatchEvent(new Event('languagechange')); });
    expect(document.documentElement.lang).toBe('es');
    expect(screen.getByRole('heading')).toHaveTextContent('Catálogo');
  });

  it('accepts supported choices from another tab and ignores malformed stored languages', () => {
    render(<Header />);
    for (const [value, expected] of [['ru', 'ru'], ['es', 'es'], ['bogus', 'en']]) {
      window.localStorage.setItem('korat:language', value);
      act(() => { window.dispatchEvent(new StorageEvent('storage', { key: 'korat:language' })); });
      expect(getLocale()).toBe(expected);
      expect(document.documentElement.lang).toBe(expected);
    }
  });

  it('keeps working in memory when storage is blocked for both reads and writes', async () => {
    const blocked = () => { throw new DOMException('denied', 'SecurityError'); };
    vi.stubGlobal('localStorage', { setItem: blocked, getItem: blocked, removeItem: blocked });
    render(<Header />);
    act(() => { window.dispatchEvent(new StorageEvent('storage', { key: 'korat:language' })); });
    await userEvent.setup().selectOptions(screen.getByRole('combobox'), 'es');
    expect(screen.getByRole('heading')).toHaveTextContent('Catálogo');
    expect(getLocale()).toBe('es');
    act(() => setLanguage('auto'));
    expect(screen.getByRole('heading')).toHaveTextContent('Catalog');
  });

  it('mirrors the explicit choice to same-host HTTPS pages and clears it in automatic mode', () => {
    const cookie = vi.spyOn(Document.prototype, 'cookie', 'set');
    render(<Header />);
    expect(cookie).not.toHaveBeenCalled();
    for (const selected of ['es', 'ru', 'en'] as const) {
      act(() => setLanguage(selected));
      expect(cookie).toHaveBeenLastCalledWith(
        `__Host-korat-language=${selected}; Path=/; Secure; SameSite=Lax; Max-Age=31536000`,
      );
      expect(document.cookie.split('; ')).toContain(`__Host-korat-language=${selected}`);
    }
    act(() => setLanguage('auto'));
    expect(cookie).toHaveBeenLastCalledWith(
      '__Host-korat-language=; Path=/; Secure; SameSite=Lax; Max-Age=0',
    );
    expect(document.cookie).not.toContain('__Host-korat-language=');
  });

  it('upgrades an earlier language choice and drops obsolete cookies on a storage clear', () => {
    setLanguage('es');
    document.cookie = '__Host-korat-language=; Path=/; Secure; SameSite=Lax; Max-Age=0';
    expect(document.cookie).not.toContain('__Host-korat-language=');
    render(<Header />);
    expect(document.cookie.split('; ')).toContain('__Host-korat-language=es');
    window.localStorage.removeItem('korat:language');
    act(() => window.dispatchEvent(new StorageEvent('storage', { key: null })));
    expect(document.cookie).not.toContain('__Host-korat-language=');
  });

  it('clears the server preference even when storage is denied after a manual choice', () => {
    vi.spyOn(navigator, 'languages', 'get').mockReturnValue(['ru-RU']);
    render(<Header />);
    act(() => setLanguage('es'));
    expect(document.cookie.split('; ')).toContain('__Host-korat-language=es');
    const blocked = () => { throw new DOMException('denied', 'SecurityError'); };
    vi.stubGlobal('localStorage', { setItem: blocked, getItem: blocked, removeItem: blocked });
    act(() => setLanguage('auto'));
    expect(screen.getByRole('heading')).toHaveTextContent('Каталог');
    expect(document.cookie).not.toContain('__Host-korat-language=');
  });

  it('does not persist an in-memory selection in a cookie across remounts', () => {
    const blocked = () => { throw new DOMException('denied', 'SecurityError'); };
    vi.stubGlobal('localStorage', { setItem: blocked, getItem: blocked, removeItem: blocked });
    setLanguage('es');
    const first = render(<Header />);
    first.unmount();
    render(<Header />);
    expect(getLocale()).toBe('es');
    expect(document.cookie).not.toContain('__Host-korat-language=');
  });

  it('keeps the selected translation if cookie access fails', async () => {
    const blocked = () => { throw new DOMException('denied', 'SecurityError'); };
    vi.spyOn(Document.prototype, 'cookie', 'get').mockImplementation(blocked);
    vi.spyOn(Document.prototype, 'cookie', 'set').mockImplementation(blocked);
    render(<Header />);
    await userEvent.setup().selectOptions(screen.getByRole('combobox'), 'es');
    expect(screen.getByRole('heading')).toHaveTextContent('Catálogo');
    expect(window.localStorage.getItem('korat:language')).toBe('es');
  });

  it('localizes time and plurals, preserves dynamic text and never expands it twice', () => {
    const iso = '2026-05-28T12:00:00Z';
    setLanguage('ru');
    expect(relativeFromNow(iso, Date.parse(iso) + 120000)).toBe('2 минуты назад');
    setLanguage('es');
    expect(formatTimestamp(iso)).toEqual(new Date(iso).toLocaleString('es'));
    expect(relativeFromNow(iso, Date.parse(iso) + 60000)).toBe('hace 1 minuto');
    const name = 'WiKi {id} / $& <owner>';
    expect(formatMessage(sharingMessages.es.declineTitle, { name, id: 'ignore' })).toBe('¿Rechazar la invitación a «' + name + '»?');
  });
});

describe('translation coverage', () => {
  const resources = import.meta.glob(['../../src/i18n/*.ts', '!../../src/i18n/index.ts'], { eager: true });
  const placeholders = (message: string) => (message.match(/\{\w+\}/g) ?? []).sort();

  it('covers every shipped language file and preserves each set of placeholders', () => {
    expect(Object.keys(resources).length).toBeGreaterThan(0);
    for (const [path, module] of Object.entries(resources)) {
      const dictionaries = Object.values(module as Record<string, Record<string, Record<string, string>>>);
      expect(dictionaries.length, path).toBeGreaterThan(0);
      for (const dictionary of dictionaries) {
        expect(Object.keys(dictionary).sort(), path).toEqual(['en', 'es', 'ru']);
        for (const [locale, strings] of Object.entries(dictionary)) {
          expect(Object.keys(strings).sort(), path).toEqual(Object.keys(dictionary.en).sort());
          for (const [key, message] of Object.entries(strings)) {
            const location = path + ' ' + locale + ' ' + key;
            expect(message.trim(), location).not.toBe('');
            expect(placeholders(message), location).toEqual(placeholders(dictionary.en[key]));
          }
        }
      }
    }
  });
});
