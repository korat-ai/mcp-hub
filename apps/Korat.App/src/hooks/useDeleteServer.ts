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
    mutationFn: ({ serverId }: DeleteArgs) => api.mcpServers.delete(serverId),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: queryKeys.space.all });
      toastReceipt('bad', serversMessages[getLocale()].deleted, vars.displayName);
    },
    onError: (_err, vars) => {
      toastReceipt(
        'bad',
        serversMessages[getLocale()].deleteFailed,
        vars.displayName || serversMessages[getLocale()].server,
      );
    },
  });
}
