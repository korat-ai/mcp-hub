import { useId } from 'react';
import { useQuery } from '@tanstack/react-query';
import { normalizeAccountId } from '@/account/organizationSharing';
import { api, ApiError } from '@/lib/api';
import { visibleName } from '@/lib/format';
import { readCodexWorkProfile } from './codexWorkProfile';
import type { CatalogDto, SharedServiceMode } from '@/types/api';

interface CatalogEntryBase {
  key: string;
  name: string;
  spaceName: string;
  mode: 'http' | 'local';
}

export type CatalogEntry = CatalogEntryBase & (
  | { kind: 'setup'; spaceId: string }
  | { kind: 'offline'; serverId: string }
  | { kind: 'listing'; id: string; sharedMode: SharedServiceMode; reference?: string }
);

export type SharedCatalogEntry = Extract<CatalogEntry, { kind: 'listing' }>;
export type ListingFailure = 'auth' | 'unavailable' | 'retryable';
export type GuideAction = 'request' | 'resume' | 'copy' | 'review';

export function isAuthFailure(error: unknown): boolean {
  return error instanceof ApiError && (error.status === 401 || error.status === 403);
}

const hasText = (value: unknown): value is string => typeof value === 'string' && value.trim().length > 0;
const isGuid = (value: unknown): value is string => typeof value === 'string'
  && value.length === 36
  && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value)
  && value !== '00000000-0000-0000-0000-000000000000';

function isUtcTimestamp(value: unknown): value is string {
  if (typeof value !== 'string' || value.trim() !== value
    || !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|\+00:00)$/.test(value)) {
    return false;
  }
  const date = new Date(value);
  return Number.isFinite(date.getTime()) && date.toISOString().startsWith(value.slice(0, 19));
}

export const sharedListingQueryKey = (accountId: string) => ['shared-service-listing', accountId] as const;

export function useSharedListing({ accountId, entry, visit, catalogRead, refreshOnFocus, expectedRevision, onFailure }: {
  accountId: string;
  entry: SharedCatalogEntry | undefined;
  visit: number;
  catalogRead: number;
  refreshOnFocus: boolean;
  expectedRevision: () => string | undefined;
  onFailure: (failure: ListingFailure, entry: SharedCatalogEntry) => void;
}) {
  const instance = useId();
  const queryKey = [...sharedListingQueryKey(accountId), entry?.id, entry?.sharedMode, instance, visit, catalogRead];
  const listing = useQuery({
    queryKey,
    enabled: Boolean(entry),
    queryFn: async ({ signal }) => {
      if (!entry) throw new Error('No service publication selected');
      try {
        if (!isGuid(entry.id)) throw new Error('Invalid service publication ID');
        const data = await api.organizationSharing.services.listing(entry.id, signal);
        const actualAccountId = typeof data?.accountId === 'string' ? normalizeAccountId(data.accountId) : undefined;
        if (!actualAccountId) throw new Error('Invalid service listing account');
        if (actualAccountId !== accountId) throw new ApiError(401, 'Account changed');
        if (Object.keys(data).some(key => !['accountId', 'id', 'revision', 'name', 'spaceName', 'organizationName', 'mode', 'approvedAt', 'requestEndpoint', 'codexWorkProfile'].includes(key))
          || data.id !== entry.id || data.mode !== entry.sharedMode
          || data.name !== entry.name || data.spaceName !== entry.spaceName || !hasText(data.organizationName)
          || !isGuid(data.revision) || !isUtcTimestamp(data.approvedAt)) {
          throw new Error('Invalid service listing');
        }
        // Opening the guide pins the revision without changing this visit's query key.
        const revision = expectedRevision();
        if (revision && data.revision !== revision) throw new ApiError(404, 'Publication changed');
        const { codexWorkProfile, ...listing } = data;
        const profile = readCodexWorkProfile(codexWorkProfile, listing);
        return profile ? { ...listing, codexWorkProfile: profile } : listing;
      } catch (error) {
        if (!signal.aborted) {
          const unavailable = error instanceof ApiError && error.status === 404;
          onFailure(isAuthFailure(error) ? 'auth' : unavailable ? 'unavailable' : 'retryable', entry);
        }
        throw error;
      }
    },
    retry: false,
    staleTime: 0,
    gcTime: 0,
    // Normally the catalog refresh verifies the row first. A retry only reopens that exact listing.
    refetchOnWindowFocus: refreshOnFocus ? 'always' : false,
    refetchOnReconnect: false,
  });
  return { listing, queryKey };
}

export const catalogQueryKey = (accountId: string) => ['catalog', accountId] as const;

export function useCatalog(accountId: string, refreshOnFocus: boolean) {
  return useQuery({
    queryKey: catalogQueryKey(accountId),
    queryFn: async ({ signal }) => {
      const data = await api.catalog.list(signal);
      if (typeof data?.accountId !== 'string' || normalizeAccountId(data.accountId) !== accountId) {
        throw new ApiError(401, 'Account changed');
      }

      const { owned, shared } = data;
      if (!hasText(owned?.spaceId) || !hasText(owned.spaceName) || !Array.isArray(owned.services)
        || !shared || !['disabled', 'signIn', 'ready'].includes(shared.status)
        || !Array.isArray(shared.services)) {
        throw new Error('Invalid catalog response');
      }

      if (owned.services.some((item) => !hasText(item?.id) || !hasText(item.name)
        || (item.mode !== 'http' && item.mode !== 'local')
        || (item.action !== 'setup' && !(item.action === 'offline' && item.mode === 'local')))
        || (shared.status === 'ready' && shared.services.some((item) => !hasText(item?.id)
          || !hasText(item.name) || !hasText(item.spaceName)
          || (item.mode !== 'anonymousHttp' && item.mode !== 'localProfile')))) {
        throw new Error('Invalid catalog entries');
      }

      return data;
    },
    // Identical summaries can hide a changed publication or decision. Keep each
    // response observable even if the clock didn't advance during the refresh.
    structuralSharing: false,
    retry: false,
    staleTime: 0,
    gcTime: 0,
    refetchOnMount: 'always',
    refetchOnWindowFocus: refreshOnFocus ? 'always' : false,
    refetchOnReconnect: false,
  });
}

// Ignore copied direction marks and text/emoji presentation selectors for
// comparison only. Joiners can change a word or an emoji, so keep them.
export function catalogLabelKey(text: string) {
  return visibleName(text.replace(/[\u061C\u200E\u200F]|\uFE0E|\uFE0F/gu, ''));
}

export function catalogEntries({ owned, shared }: CatalogDto): CatalogEntry[] {
  const entries: CatalogEntry[] = owned.services.map(({ id, name, mode, action }) => {
    const base = { key: `owned:${id}`, name, spaceName: owned.spaceName, mode };
    return action === 'setup'
      ? { ...base, kind: 'setup', spaceId: owned.spaceId }
      : { ...base, kind: 'offline', serverId: id };
  });

  if (shared.status !== 'ready') return entries;

  // Only show a publication reference for otherwise indistinguishable rows.
  // Use the same eight-hex or full reference as the application's review form.
  const repeated = new Set<string>();
  const seen = new Set<string>();
  const label = (name: string, space: string) => JSON.stringify([catalogLabelKey(name), catalogLabelKey(space)]);
  for (const { id, name, spaceName } of shared.services) {
    for (const key of [label(name, spaceName), id.slice(0, 8).toLowerCase()]) {
      if (seen.has(key)) repeated.add(key);
      seen.add(key);
    }
  }
  function reference(id: string, name: string, spaceName: string) {
    if (!isGuid(id) || !repeated.has(label(name, spaceName))) return;
    const compact = id.replaceAll('-', '').toLowerCase();
    const prefix = compact.slice(0, 8);
    return repeated.has(prefix) ? compact : prefix;
  }
  return entries.concat(shared.services.map(({ id, name, spaceName, mode }) => ({
    key: `shared:${id}`, id, name, spaceName, mode: mode === 'localProfile' ? 'local' : 'http',
    sharedMode: mode, kind: 'listing', reference: reference(id, name, spaceName),
  })));
}
