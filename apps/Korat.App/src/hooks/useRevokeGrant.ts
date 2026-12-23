import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { accessMessages } from '@/i18n/access';
import { getLocale } from '@/i18n';
import { api, ApiError, getIdValue } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';
import type { MeDto, SpaceDto } from '@/types/api';

function currentRevokeReceiptOwner(client: QueryClient) {
  const cache = client.getQueryCache();
  const profile = cache.find<MeDto>({ queryKey: queryKeys.auth.me(), exact: true });
  const space = cache.find<SpaceDto>({ queryKey: queryKeys.space.all, exact: true });
  const me = profile?.state;
  const workspace = space?.state;
  // An unmounted workspace can leave both successful reads in the cache.
  if (!profile?.isActive() || me?.status !== 'success' || me.fetchStatus !== 'idle' || !me.data?.userId
    || !space?.isActive() || workspace?.status !== 'success' || !workspace.data || workspace.fetchStatus === 'paused'
    || (workspace.data.viewerId !== undefined && workspace.data.viewerId !== me.data.userId)) return;
  return { profile, space, accountId: me.data.userId, spaceId: getIdValue(workspace.data.id) };
}

export function captureRevokeReceiptOwner(client: QueryClient) {
  const owner = currentRevokeReceiptOwner(client);
  if (!owner) return () => false;

  // Leaving the authenticated workspace invalidates this receipt, even if a
  // quick return remounts its observers with the still-fresh previous profile.
  let workspaceActive = true;
  const stop = client.getQueryCache().subscribe(event => {
    if (event.query !== owner.profile && event.query !== owner.space) return;
    if (event.type === 'removed' || (event.type === 'observerRemoved' && !event.query.isActive())) {
      workspaceActive = false;
      stop();
    }
  });
  return () => {
    stop();
    const current = currentRevokeReceiptOwner(client);
    return workspaceActive && current?.profile === owner.profile && current.space === owner.space
      && current.accountId === owner.accountId && current.spaceId === owner.spaceId;
  };
}

interface RevokeArgs {
  grantId: string;
  isReceiptOwnerCurrent: () => boolean;
  /** Human-readable labels for the receipt only (friendly name, falling
   *  back to a shortId — see grants.tsx targetAgentName/targetServerName) —
   *  not sent to the API (the revoke endpoint only needs grantId). */
  agentName: string;
  serverName: string;
}

export function useRevokeGrant() {
  const qc = useQueryClient();
  return useMutation({
    ...immediateWrite,
    mutationFn: ({ grantId }: RevokeArgs) => api.grants.revoke(grantId),
    onSuccess: (_, vars) => {
      qc.invalidateQueries({ queryKey: queryKeys.grants.all });
      qc.invalidateQueries({ queryKey: queryKeys.space.all });
      if (!vars.isReceiptOwnerCurrent()) return;
      toastReceipt('bad', accessMessages[getLocale()].grantRevoked, `${vars.agentName} → ${vars.serverName}`);
    },
    onError: (error, vars) => {
      if (!vars.isReceiptOwnerCurrent() || (error instanceof ApiError && error.status === 401)) return;
      const subject =
        vars.agentName && vars.serverName
          ? `${vars.agentName} → ${vars.serverName}`
          : accessMessages[getLocale()].unknown;
      toastReceipt('bad', accessMessages[getLocale()][error instanceof WriteOfflineError ? 'offline' : 'grantFailed'], subject);
    },
  });
}
