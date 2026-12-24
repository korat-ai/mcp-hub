import { skipToken, useQuery, type QueryClient } from '@tanstack/react-query';
import type { ServiceTarget } from './sharedServiceTargets';

type Verdict = { action: 'approve' | 'reject'; id: string };

// Only identifiers and version pins survive a route change. Names, the owner
// and current authority always come from the new Services response.
export function publicationRetry(command: Verdict, target: ServiceTarget, operationId: string) {
  const { bindingId, mode, sourceRevision, profileRevision, roles } = target;
  return {
    command,
    identity: { accountId: roles.reviewer.id, operationId },
    target: {
      bindingId, publicationId: command.id, mode, sourceRevision, profileRevision,
      roles: {
        publisher: { id: roles.publisher.id },
        reviewer: { id: roles.reviewer.id },
        recipient: { id: roles.recipient.id },
      },
    },
  };
}

type Decision = {
  // A GET started before the POST settled cannot authorize a new action.
  generation: number;
  pending: boolean;
  retry?: ReturnType<typeof publicationRetry>;
};

const idle = (): Decision => ({ generation: 0, pending: false });
const key = (accountId: string) => ['publication-decision', accountId] as const;

export function usePublicationDecision(accountId: string) {
  return useQuery<Decision>({
    queryKey: key(accountId),
    queryFn: skipToken,
    initialData: idle,
    staleTime: Infinity,
    gcTime: Infinity,
  }).data ?? idle();
}

export function publicationDecision(client: QueryClient, accountId: string) {
  return client.getQueryData<Decision>(key(accountId));
}

// Compare by reference, including at completion. clear() and a new sign-in
// as the same account must invalidate every callback from the old session.
export function advancePublication(
  client: QueryClient, accountId: string, expected: Decision, next: Decision,
) {
  return client.setQueryData<Decision>(key(accountId), current => current === expected ? next : undefined);
}
