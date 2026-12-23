import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { useMutation, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { accessMessages } from '@/i18n/access';
import { getLocale } from '@/i18n';
import { api, getIdValue } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';
import type { MeDto, SpaceDto } from '@/types/api';

function currentRevokeReceiptOwner(client: QueryClient) {
  const profile = client.getQueryCache().find<MeDto>({ queryKey: queryKeys.auth.me(), exact: true });
  const me = profile?.state;
  const space = client.getQueryState<SpaceDto>(queryKeys.space.all);
  // The cache can retain the previous profile during a failed or pending read.
  if (!profile || me?.status !== 'success' || me.fetchStatus !== 'idle' || !me.data?.userId
    || space?.status !== 'success' || !space.data || space.fetchStatus === 'paused'
    || (space.data.viewerId !== undefined && space.data.viewerId !== me.data.userId)) return;
  return { profile, accountId: me.data.userId, spaceId: getIdValue(space.data.id) };
}

export function captureRevokeReceiptOwner(client: QueryClient) {
  const owner = currentRevokeReceiptOwner(client);
  return () => {
    const current = currentRevokeReceiptOwner(client);
    return !!owner && current?.profile === owner.profile && current.accountId === owner.accountId
      && current.spaceId === owner.spaceId;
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
      if (!vars.isReceiptOwnerCurrent()) return;
      const subject =
        vars.agentName && vars.serverName
          ? `${vars.agentName} → ${vars.serverName}`
          : accessMessages[getLocale()].unknown;
      toastReceipt('bad', accessMessages[getLocale()][error instanceof WriteOfflineError ? 'offline' : 'grantFailed'], subject);
    },
  });
}
