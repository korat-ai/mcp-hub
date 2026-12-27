import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { api } from '@/lib/api';
import { POLL_INTERVAL_MS, POLL_STALE_TIME_MS } from '@/lib/polling';
import { queryKeys } from '@/lib/queryKeys';

/** What the Space overview leaves out of its pending requests: the server each one would allow.
 *  `ids` are the requests on screen; a new one is read at once instead of at the next poll. */
export function usePendingRequests(ids: string[]) {
  return useQuery({
    queryKey: queryKeys.accessRequests.pending(ids),
    queryFn: api.accessRequests.listPending,
    enabled: ids.length > 0,
    placeholderData: keepPreviousData,
    refetchInterval: POLL_INTERVAL_MS,
    refetchIntervalInBackground: false,
    staleTime: POLL_STALE_TIME_MS,
  });
}
