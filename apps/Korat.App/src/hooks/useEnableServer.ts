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
    mutationFn: ({ serverId }: EnableArgs) => api.mcpServers.enable(serverId),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: queryKeys.space.all });
      toastReceipt('good', serversMessages[getLocale()].enabled, vars.displayName);
    },
    onError: (_err, vars) => {
      toastReceipt(
        'bad',
        serversMessages[getLocale()].enableFailed,
        vars.displayName || serversMessages[getLocale()].server,
      );
    },
  });
}
