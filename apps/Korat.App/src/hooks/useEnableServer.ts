import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { api } from '@/lib/api';
import { getLocale } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

interface EnableArgs {
  serverId: string;
  displayName: string;
}

export function useEnableServer() {
  const qc = useQueryClient();
  return useMutation({
    ...immediateWrite,
    mutationFn: ({ serverId }: EnableArgs) => api.mcpServers.enable(serverId),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: queryKeys.space.all });
      toastReceipt('good', serversMessages[getLocale()].enabled, vars.displayName);
    },
    onError: (error, vars) => {
      toastReceipt(
        'bad',
        serversMessages[getLocale()][error instanceof WriteOfflineError ? 'offlineNotice' : 'enableFailed'],
        vars.displayName || serversMessages[getLocale()].server,
      );
    },
  });
}
