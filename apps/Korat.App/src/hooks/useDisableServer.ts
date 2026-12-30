import { useEffect } from 'react';
import { useSpace } from '@/hooks/useSpace';
import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { skipToken, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { api, getIdValue, unfinishedTeardown } from '@/lib/api';
import { getLocale } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

interface DisableArgs {
  serverId: string;
  displayName: string;
}

interface UnfinishedDisable {
  /** The explanation of the hub, empty when it gave none. */
  problem: string;
  at: number;
}

/**
 * The explanation of the hub when the server is disabled, but not all of its sessions are confirmed as
 * closed. This is kept beside the data of the hub and not in a component. So the owner can finish it from
 * any page, also after leaving the one where it was started before the hub has answered.
 */
export function useUnfinishedDisable(serverId: string) {
  const qc = useQueryClient();
  const space = useSpace();
  const { data: saved } = useQuery<UnfinishedDisable | null>({
    queryKey: queryKeys.unfinishedDisable(serverId),
    queryFn: skipToken,
    initialData: null,
    staleTime: Infinity,
    gcTime: Infinity,
  });
  const status = space.data?.mcpServers.find((server) => getIdValue(server.id) === serverId)?.status;
  // The hub has said since that the server is not disabled any more, so there is nothing to finish.
  const outdated = saved && status !== undefined && status !== 'Disabled' && space.dataUpdatedAt > saved.at;
  useEffect(() => {
    if (outdated) qc.setQueryData(queryKeys.unfinishedDisable(serverId), null);
  }, [outdated, qc, serverId]);
  return outdated ? undefined : saved?.problem;
}

export function useDisableServer() {
  const qc = useQueryClient();
  // Disabling also closes the open sessions of the server.
  const refresh = () => {
    qc.invalidateQueries({ queryKey: queryKeys.space.all });
    qc.invalidateQueries({ queryKey: queryKeys.sessions.all });
  };
  return useMutation({
    ...immediateWrite,
    mutationFn: ({ serverId }: DisableArgs) => api.mcpServers.disable(serverId),
    onSuccess: (_, vars) => {
      qc.setQueryData(queryKeys.unfinishedDisable(vars.serverId), null);
      refresh();
      toastReceipt('bad', serversMessages[getLocale()].disabled, vars.displayName);
    },
    onError: (error, vars) => {
      const problem = unfinishedTeardown(error);
      const unfinished = problem !== undefined;
      if (unfinished) {
        const value: UnfinishedDisable = { problem, at: Date.now() };
        qc.setQueryData(queryKeys.unfinishedDisable(vars.serverId), value);
        refresh();
      }
      toastReceipt(
        'bad',
        serversMessages[getLocale()][
          error instanceof WriteOfflineError ? 'offlineNotice' : unfinished ? 'disabledUnfinished' : 'disableFailed'
        ],
        vars.displayName || serversMessages[getLocale()].server,
      );
    },
  });
}
