import { QueryObserver, skipToken, useQuery, useQueryClient } from '@tanstack/react-query';
import { isDefinitionChanged, useApproveRequest } from './useApproveRequest';
import { useDenyRequest } from './useDenyRequest';
import { getIdValue } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import type { MeDto, SpaceDto } from '@/types/api';

type Action = 'approve' | 'deny';
type Decision = { action: Action; status: 'pending' | 'success' | 'error'; error?: unknown };
type Labels = { agentLabel: string; serverLabel: string; definitionDigest?: string };

export function usePersonalDecision(accountId: string | undefined, spaceId: string | undefined, requestId: string) {
  const client = useQueryClient();
  const key = ['personal-request-decision', accountId, spaceId, requestId] as const;
  // Only the current decision phase survives route changes. Sign-out clears the client.
  const options = { queryKey: key, queryFn: skipToken } as const;
  const { data: decision } = useQuery<Decision>(options);
  const entry = client.getQueryCache().find({ queryKey: key });
  function isCurrent() {
    // A failed refresh can retain the old data after the sign-in screen appears.
    const space = client.getQueryState<SpaceDto>(queryKeys.space.all);
    const me = client.getQueryState<MeDto>(queryKeys.auth.me());
    return !!accountId && !!spaceId && space?.status === 'success' && !!space.data
      && getIdValue(space.data.id) === spaceId
      && (space.data.viewerId === undefined || space.data.viewerId === accountId)
      && me?.status === 'success' && me.data?.userId === accountId
      && client.getQueryCache().find({ queryKey: key }) === entry;
  }
  const effects = { mutationKey: key, isCurrent };
  const approve = useApproveRequest(effects);
  const deny = useDenyRequest(effects);

  async function decide(action: Action, labels: Labels) {
    const current = client.getQueryData<Decision>(key);
    if (!isCurrent() || client.getQueryState(queryKeys.auth.me())?.fetchStatus !== 'idle'
      || current?.status === 'pending' || current?.status === 'success') return;
    // Pin only the submitted row while its POST can outlive every mounted view.
    const release = new QueryObserver<Decision>(client, options).subscribe(() => {});
    const attempt = client.setQueryData<Decision>(key, { action, status: 'pending' });
    let status: Decision['status'];
    let error: unknown;
    try {
      await (action === 'approve' ? approve : deny).mutateAsync({ requestId, ...labels });
      status = 'success';
    } catch (cause) {
      status = 'error';
      if (action === 'approve' && isDefinitionChanged(cause)) error = cause;
    }
    // A completion after sign-out must not recreate a cleared entry.
    client.setQueryData<Decision>(key, latest => latest === attempt ? { action, status, error } : undefined);
    release();
  }

  function reset() {
    if (isCurrent() && client.getQueryData<Decision>(key)?.status === 'error') {
      void client.resetQueries({ queryKey: key, exact: true });
    }
  }

  return { decide, decision, reset, unavailable: !accountId || !spaceId };
}
