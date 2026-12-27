import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { accessMessages } from '@/i18n/access';
import { getLocale } from '@/i18n';
import { api, apiProblem } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

interface RevokeArgs {
  grantId: string;
  /** Human-readable labels for the success toast only (friendly name, falling
   *  back to a shortId — see grants.tsx targetAgentName/targetServerName) —
   *  not sent to the API (the revoke endpoint only needs grantId). */
  agentName: string;
  serverName: string;
}

/**
 * The permission is revoked, but the server could not confirm that all of its sessions are closed.
 * Revoking again finishes it. Returns the server's explanation, empty when it gave none, and
 * undefined for every other error.
 */
export function unfinishedRevoke(error: unknown): string | undefined {
  const problem = apiProblem(error, 503);
  if (problem?.code !== 'teardown_incomplete') return undefined;
  return typeof problem.detail === 'string' ? problem.detail : '';
}

export function useRevokeGrant() {
  const qc = useQueryClient();
  return useMutation({
    ...immediateWrite,
    mutationFn: ({ grantId }: RevokeArgs) => api.grants.revoke(grantId),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: queryKeys.grants.all });
      qc.invalidateQueries({ queryKey: queryKeys.space.all });
      toastReceipt('bad', accessMessages[getLocale()].grantRevoked, `${vars.agentName} → ${vars.serverName}`);
    },
    onError: (error, vars) => {
      const subject =
        vars.agentName && vars.serverName
          ? `${vars.agentName} → ${vars.serverName}`
          : accessMessages[getLocale()].unknown;
      const unfinished = unfinishedRevoke(error) !== undefined;
      if (unfinished) {
        qc.invalidateQueries({ queryKey: queryKeys.grants.all });
        qc.invalidateQueries({ queryKey: queryKeys.space.all });
      }
      toastReceipt('bad', accessMessages[getLocale()][
        error instanceof WriteOfflineError ? 'offline' : unfinished ? 'grantUnfinished' : 'grantFailed'
      ], subject);
    },
  });
}
