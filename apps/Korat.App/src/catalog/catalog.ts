import { useQuery } from '@tanstack/react-query';
import { normalizeAccountId } from '@/account/organizationSharing';
import { api, ApiError } from '@/lib/api';
import type { CatalogDto } from '@/types/api';

interface CatalogEntryBase {
  key: string;
  name: string;
  spaceName: string;
  mode: 'http' | 'local';
}

export type CatalogEntry = CatalogEntryBase & (
  | { kind: 'setup'; spaceId: string }
  | { kind: 'offline'; serverId: string }
  | { kind: 'listing' }
);

const hasText = (value: unknown): value is string => typeof value === 'string' && value.trim().length > 0;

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
    refetchOnReconnect: 'always',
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
    key: `shared:${id}`, name, spaceName, mode: mode === 'localProfile' ? 'local' : 'http', kind: 'listing',
  })));
}
