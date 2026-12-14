import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { api } from '@/lib/api';
import { getLocale } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

interface DeleteArgs {
  serverId: string;
  displayName: string;
}

export function useDeleteServer() {
  const qc = useQueryClient();
  return useMutation({
    ...immediateWrite,
    mutationFn: ({ serverId }: DeleteArgs) => api.mcpServers.delete(serverId),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: queryKeys.space.all });
      toastReceipt('bad', serversMessages[getLocale()].deleted, vars.displayName);
    },
    onError: (error, vars) => {
      toastReceipt(
        'bad',
        serversMessages[getLocale()][error instanceof WriteOfflineError ? 'offlineNotice' : 'deleteFailed'],
        vars.displayName || serversMessages[getLocale()].server,
      );
    },
  });
}
