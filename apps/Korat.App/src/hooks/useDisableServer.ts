import { useMutation, useQueryClient } from '@tanstack/react-query';
import { api } from '@/lib/api';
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
  return useMutation({
    mutationFn: ({ serverId }: DisableArgs) => api.mcpServers.disable(serverId),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: queryKeys.space.all });
      toastReceipt('bad', serversMessages[getLocale()].disabled, vars.displayName);
    },
    onError: (_err, vars) => {
      toastReceipt(
        'bad',
        serversMessages[getLocale()].disableFailed,
        vars.displayName || serversMessages[getLocale()].server,
      );
    },
  });
}
