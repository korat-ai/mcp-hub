import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { accessMessages } from '@/i18n/access';
import { getLocale } from '@/i18n';
import { api } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

interface RevokeArgs {
  consentId: string;
  /** Label for the toast only — not sent to the API. */
  clientName: string;
}

/** Space-MCP inc-2a, Task 8: revoke an OAuth consent — kills its tokens and tears down
 *  every live MCP session for the derived (client × owner × Space) identity server-side. */
export function useRevokeOAuthConsent() {
  const qc = useQueryClient();
  return useMutation({
    ...immediateWrite,
    mutationFn: ({ consentId }: RevokeArgs) => api.oauthConsents.revoke(consentId),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: queryKeys.oauthConsents.all });
      toastReceipt('bad', accessMessages[getLocale()].appRevoked, vars.clientName);
    },
    onError: (error, vars) => {
      const subject = vars.clientName || accessMessages[getLocale()].unknown;
      toastReceipt('bad', accessMessages[getLocale()][error instanceof WriteOfflineError ? 'offline' : 'appFailed'], subject);
    },
  });
}
