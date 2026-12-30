import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { api, unfinishedTeardown } from '@/lib/api';
import { getLocale } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

interface DisableArgs {
  serverId: string;
  displayName: string;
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
      refresh();
      toastReceipt('bad', serversMessages[getLocale()].disabled, vars.displayName);
    },
    onError: (error, vars) => {
      const unfinished = unfinishedTeardown(error) !== undefined;
      if (unfinished) refresh();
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
