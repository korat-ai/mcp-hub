import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient, type MutationKey } from '@tanstack/react-query';
import { accessMessages } from '@/i18n/access';
import { getLocale } from '@/i18n';
import { api } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

interface DenyArgs {
  requestId: string;
  /** Human-readable agent label for the toast only (display name ?? short id). */
  agentLabel: string;
  /** Human-readable server label for the toast only — not sent to the API
   *  (the deny endpoint resolves the server from requestId). */
  serverLabel: string;
}

export function useDenyRequest(effects?: { mutationKey: MutationKey; isCurrent: () => boolean }) {
  const qc = useQueryClient();
  return useMutation({
    ...immediateWrite,
    mutationKey: effects?.mutationKey,
    mutationFn: ({ requestId }: DenyArgs) => api.accessRequests.deny(requestId),
    onSuccess: (_, vars) => {
      if (effects && !effects.isCurrent()) return;
      qc.invalidateQueries({ queryKey: queryKeys.space.all });
      qc.invalidateQueries({ queryKey: queryKeys.accessRequests.byId(vars.requestId) });
      toastReceipt('bad', accessMessages[getLocale()].denySuccess, `${vars.agentLabel} → ${vars.serverLabel}`);
    },
    onError: (error, vars) => {
      if (effects && !effects.isCurrent()) return;
      const subject =
        vars.agentLabel && vars.serverLabel
          ? `${vars.agentLabel} → ${vars.serverLabel}`
          : accessMessages[getLocale()].unknown;
      toastReceipt('bad', accessMessages[getLocale()][error instanceof WriteOfflineError ? 'offline' : 'denyFailed'], subject);
    },
  });
}
