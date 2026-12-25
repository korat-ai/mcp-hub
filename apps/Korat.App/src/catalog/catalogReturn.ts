import { useCallback, useEffect, useState } from 'react';
import type { SharedServiceListing } from '@/types/api';
import { normalizeAccountId } from '@/account/organizationSharing';

const storageKey = 'korat:catalog-return';
const lifetime = 30 * 60_000;
// If deletion is blocked, do not resurrect a dismissed hint on an in-app remount.
let discardBeforeReading = false;
type ReturnHint = { accountId: string; publicationId: string; revision: string; expiresAt: number };
const isId = (value: unknown): value is string => typeof value === 'string'
  && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value)
  && value !== '00000000-0000-0000-0000-000000000000';

function removeHint() {
  discardBeforeReading = true;
  try {
    window.sessionStorage.removeItem(storageKey);
    discardBeforeReading = false;
  } catch { /* Browsing works without storage. */ }
}

function readHint(accountId: string): ReturnHint | undefined {
  if (discardBeforeReading) { removeHint(); return; }
  try {
    const raw = window.sessionStorage.getItem(storageKey);
    if (!raw) return;
    const hint: unknown = JSON.parse(raw);
    if (hint && typeof hint === 'object' && !Array.isArray(hint)
      && Object.keys(hint).length === 4
      && 'accountId' in hint && hint.accountId === accountId && isId(hint.accountId)
      && 'publicationId' in hint && isId(hint.publicationId)
      && 'revision' in hint && isId(hint.revision)
      && 'expiresAt' in hint && typeof hint.expiresAt === 'number' && Number.isSafeInteger(hint.expiresAt)
      && hint.expiresAt > Date.now() && hint.expiresAt <= Date.now() + lifetime) {
      return hint as ReturnHint;
    }
  } catch { /* Invalid or unavailable storage must not block ordinary navigation. */ }
  removeHint();
}

// This is a short-lived navigation hint, never a source of service or request data.
export function useCatalogReturn(accountId: string) {
  const [hint, setHint] = useState(() => readHint(accountId));
  const clear = useCallback(() => {
    removeHint();
    setHint(undefined);
  }, []);
  const remember = useCallback((listing: SharedServiceListing) => {
    if (normalizeAccountId(listing.accountId) !== accountId || !isId(listing.id) || !isId(listing.revision)) return;
    const next: ReturnHint = { accountId, publicationId: listing.id, revision: listing.revision, expiresAt: Date.now() + lifetime };
    try {
      window.sessionStorage.setItem(storageKey, JSON.stringify(next));
      discardBeforeReading = false;
      setHint(next);
    } catch { clear(); }
  }, [accountId, clear]);

  useEffect(() => {
    if (!hint) return;
    const timer = window.setTimeout(clear, Math.max(0, hint.expiresAt - Date.now()));
    return () => window.clearTimeout(timer);
  }, [hint, clear]);

  return { hint, remember, clear };
}
