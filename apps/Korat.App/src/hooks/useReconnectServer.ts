import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { api } from '@/lib/api';
import { getLocale } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

interface ReconnectArgs {
  serverId: string;
  displayName: string;
}

/**
 * Increment 2 (HTTP MCP OAuth, Task 6): mirrors useEnableServer.ts's shape. On success, if the
 * server returned an authorizeUrl, redirects the browser to it (starting the OAuth consent round
 * trip) — otherwise (a discovery/DCR failure) surfaces the connect.error as a toast.
 */
export function useReconnectServer() {
  const qc = useQueryClient();
  return useMutation({
    ...immediateWrite,
    mutationFn: ({ serverId }: ReconnectArgs) => api.mcpServers.reconnect(serverId),
    onSuccess: (connect) => {
      qc.invalidateQueries({ queryKey: queryKeys.space.all });
      if (connect.authorizeUrl) {
        window.location.href = connect.authorizeUrl;
        return;
      }
      const t = serversMessages[getLocale()];
      toastReceipt('bad', t.reconnectFailed, t.oauthRetry);
    },
    onError: (error, vars) => {
      toastReceipt(
        'bad',
        serversMessages[getLocale()][error instanceof WriteOfflineError ? 'offlineNotice' : 'reconnectFailed'],
        vars.displayName || serversMessages[getLocale()].server,
      );
    },
  });
}
