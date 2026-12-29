import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { accessMessages } from '@/i18n/access';
import { getLocale } from '@/i18n';
import { api, ApiError, apiProblem, getIdValue } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';
import type { MeDto, SpaceDto } from '@/types/api';
import type { PersonalRevokeReceiptGate } from '@/hooks/personalWorkspace';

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

export function captureRevokeReceiptOwner(client: QueryClient, gate?: PersonalRevokeReceiptGate | null): RevokeArgs['deliverReceipt'] {
  const captured = currentRevokeReceiptOwner(client);
  if (!captured) return () => {};
  const owner = captured;

  // Leaving the authenticated workspace invalidates this receipt, even if a
  // quick return remounts its observers with the still-fresh previous profile.
  let active = true;
  let deferredReceipt: (() => void) | undefined;
  function stop() {
    active = false;
    deferredReceipt = undefined;
    stopReading();
    stopAvailability?.();
  }
  function sameOwner() {
    const current = currentRevokeReceiptOwner(client);
    return active && current?.profile === owner.profile && current.space === owner.space
      && current.accountId === owner.accountId && current.spaceId === owner.spaceId;
  }
  function deliverWhenReady() {
    if (!deferredReceipt || gate?.availability !== 'ready' || !sameOwner()
      || owner.space.state.fetchStatus !== 'idle') return;
    const receipt = deferredReceipt;
    stop();
    receipt();
  }
  const stopReading = client.getQueryCache().subscribe(event => {
    if (event.query !== owner.profile && event.query !== owner.space) return;
    const me = owner.profile.state;
    const space = owner.space.state;
    const restoring = gate?.availability === 'restoring';
    // The first return on a decision page clears both reads before React
    // repaints. Their temporary absence belongs to the shell's recheck.
    if (event.type === 'removed' || (event.type === 'observerRemoved' && !event.query.isActive() && !restoring)
      || me.status === 'error' || space.status === 'error'
      || (me.data ? me.data.userId !== owner.accountId : !restoring || me.status !== 'pending')
      || (space.data ? getIdValue(space.data.id) !== owner.spaceId : !restoring || space.status !== 'pending')
      || (space.data?.viewerId !== undefined && space.data.viewerId !== owner.accountId)) {
      stop();
    } else {
      // A refresh may have been replaced by another read before the shell
      // finished restoring. Never deliver a deferred receipt from stale Space.
      deliverWhenReady();
    }
  });
  const stopAvailability = gate?.subscribe(availability => {
    if (availability === 'unavailable') stop();
    else deliverWhenReady();
  });
  return (receipt?: () => void) => {
    // A pending or failed profile at the time of the write reply continues to
    // suppress receipts. Only the shell's unfinished Space check may defer one.
    if (!receipt || !active || gate?.availability === 'unavailable') {
      stop();
      return;
    }
    if (gate?.availability === 'restoring') {
      const me = owner.profile.state;
      if (me.status !== 'success' || me.fetchStatus !== 'idle' || me.data?.userId !== owner.accountId) {
        stop();
        return;
      }
      deferredReceipt = receipt;
      return;
    }
    if (!sameOwner()) {
      stop();
      return;
    }
    stop();
    receipt();
  };
}

interface RevokeArgs {
  grantId: string;
  deliverReceipt: (receipt?: () => void) => void;
  /** Human-readable labels for the receipt only (friendly name, falling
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
      vars.deliverReceipt(() => {
        toastReceipt('bad', accessMessages[getLocale()].grantRevoked, `${vars.agentName} → ${vars.serverName}`);
      });
    },
    onError: (error, vars) => {
      if (error instanceof ApiError && error.status === 401) {
        vars.deliverReceipt();
        return;
      }
      const unfinished = unfinishedRevoke(error) !== undefined;
      if (unfinished) {
        qc.invalidateQueries({ queryKey: queryKeys.grants.all });
        qc.invalidateQueries({ queryKey: queryKeys.space.all });
      }
      vars.deliverReceipt(() => {
        const subject = vars.agentName && vars.serverName
          ? `${vars.agentName} → ${vars.serverName}`
          : accessMessages[getLocale()].unknown;
        toastReceipt('bad', accessMessages[getLocale()][
          error instanceof WriteOfflineError ? 'offline' : unfinished ? 'grantUnfinished' : 'grantFailed'
        ], subject);
      });
    },
  });
}
