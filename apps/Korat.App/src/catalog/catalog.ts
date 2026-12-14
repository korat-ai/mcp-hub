import { useId } from 'react';
import { useQuery } from '@tanstack/react-query';
import { normalizeAccountId } from '@/account/organizationSharing';
import { api, ApiError } from '@/lib/api';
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
  | { kind: 'listing'; id: string; sharedMode: SharedServiceMode }
);

export type SharedCatalogEntry = Extract<CatalogEntry, { kind: 'listing' }>;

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

export function useSharedListing(accountId: string, entry: SharedCatalogEntry | undefined, visit: number, catalogUpdatedAt: number) {
  const instance = useId();
  return useQuery({
    queryKey: ['shared-service-listing', accountId, entry?.id, entry?.sharedMode, instance, visit, catalogUpdatedAt],
    enabled: Boolean(entry),
    queryFn: async ({ signal }) => {
      if (!entry || !isGuid(entry.id)) throw new Error('Invalid service publication ID');
      const data = await api.organizationSharing.services.listing(entry.id, signal);
      if (typeof data?.accountId !== 'string' || normalizeAccountId(data.accountId) !== accountId) {
        throw new ApiError(401, 'Account changed');
      }
      if (Object.keys(data).length !== 8 || data.id !== entry.id || data.mode !== entry.sharedMode
        || !hasText(data.name) || !hasText(data.spaceName) || !hasText(data.organizationName)
        || !isGuid(data.revision) || !isUtcTimestamp(data.approvedAt)) {
        throw new Error('Invalid service listing');
      }
      return data;
    },
    retry: false,
    staleTime: 0,
    gcTime: 0,
    // The catalog refresh hides the inspector and verifies that the same row still exists first.
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
}

export function useCatalog(accountId: string) {
  return useQuery({
    queryKey: ['catalog', accountId],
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
    retry: false,
    staleTime: 0,
    gcTime: 0,
    refetchOnMount: 'always',
    refetchOnWindowFocus: 'always',
    refetchOnReconnect: false,
  });
}

export function catalogEntries({ owned, shared }: CatalogDto): CatalogEntry[] {
  const entries: CatalogEntry[] = owned.services.map(({ id, name, mode, action }) => {
    const base = { key: `owned:${id}`, name, spaceName: owned.spaceName, mode };
    return action === 'setup'
      ? { ...base, kind: 'setup', spaceId: owned.spaceId }
      : { ...base, kind: 'offline', serverId: id };
  });

  if (shared.status !== 'ready') return entries;

  return entries.concat(shared.services.map(({ id, name, spaceName, mode }) => ({
    key: `shared:${id}`, id, name, spaceName, mode: mode === 'localProfile' ? 'local' : 'http',
    sharedMode: mode, kind: 'listing',
  })));
}
