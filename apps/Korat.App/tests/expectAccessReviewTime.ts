import { expect } from 'vitest';
import type { Locale } from '@/i18n';

export function expectAccessReviewTime(time: HTMLTimeElement | null | undefined, value: string, locale: Locale = 'en') {
  const expected = new Intl.DateTimeFormat(locale, {
    dateStyle: 'medium', timeStyle: 'medium', timeZone: 'UTC',
  }).format(new Date(value));
  expect(time).toBeVisible();
  expect(time).toHaveTextContent(`${expected} UTC`);
  expect(time).toHaveAttribute('datetime', value);
}
