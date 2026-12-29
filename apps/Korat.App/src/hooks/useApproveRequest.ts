import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient, type MutationKey } from '@tanstack/react-query';
import { accessMessages } from '@/i18n/access';
import { getLocale } from '@/i18n';
import { api, apiProblem } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

interface ApproveArgs {
  requestId: string;
  /** Human-readable agent label for the toast only (display name ?? short id). */
  agentLabel: string;
  /** Human-readable server label for the success toast only — not sent to the API
   *  (the approve endpoint resolves the server from requestId). */
  serverLabel: string;
  /** Digest of the server definition that was on screen. Absent against an older server. */
  definitionDigest?: string;
}

/** The server changed after the owner read the request, so nothing was approved. */
export function isDefinitionChanged(error: unknown): boolean {
  return apiProblem(error, 409)?.code === 'definition_changed';
}

export function useApproveRequest(effects?: { mutationKey: MutationKey; isCurrent: () => boolean }) {
  const qc = useQueryClient();
  return useMutation({
    ...immediateWrite,
    mutationKey: effects?.mutationKey,
    mutationFn: ({ requestId, definitionDigest }: ApproveArgs) => api.accessRequests.approve(requestId, definitionDigest),
    onSuccess: (_, vars) => {
      if (effects && !effects.isCurrent()) return;
      qc.invalidateQueries({ queryKey: queryKeys.space.all });
      qc.invalidateQueries({ queryKey: queryKeys.grants.all });
      qc.invalidateQueries({ queryKey: queryKeys.accessRequests.byId(vars.requestId) });
      toastReceipt('good', accessMessages[getLocale()].approvalSuccess, `${vars.agentLabel} → ${vars.serverLabel}`);
    },
    onError: async (error, vars) => {
      if (effects && !effects.isCurrent()) return;
      // The request itself says so and asks for a new decision. Stay pending until the current
      // definition is in, so it is what the owner is offered next.
      if (isDefinitionChanged(error)) {
        await Promise.all([
          qc.invalidateQueries({ queryKey: queryKeys.accessRequests.all }),
          qc.invalidateQueries({ queryKey: queryKeys.space.all }),
        ]);
        return;
      }
      const subject =
        vars.agentLabel && vars.serverLabel
          ? `${vars.agentLabel} → ${vars.serverLabel}`
          : accessMessages[getLocale()].unknown;
      toastReceipt('bad', accessMessages[getLocale()][error instanceof WriteOfflineError ? 'offline' : 'approvalFailed'], subject);
    },
  });
}
