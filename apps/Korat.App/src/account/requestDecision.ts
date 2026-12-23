import { skipToken, useQuery, type QueryClient } from '@tanstack/react-query';
import type { ServiceRequestDirection } from '@/account/serviceRequests';

// A route-local ref disappears on navigation. Keep only the phase in the
// signed-in QueryClient, never the request, its version, or the decision.
export type DecisionPhase = 'idle' | 'pending' | 'checking' | 'writeFailed' | 'authRequired';
type Operation = { phase: DecisionPhase };
const idle: Operation = { phase: 'idle' };
// A person can own one Space and request access to another in the same session.
const key = (accountId: string | undefined, direction: ServiceRequestDirection) =>
  [direction === 'received' ? 'owner-decision' : 'employee-withdrawal', accountId] as const;

export function useRequestDecision(accountId?: string, direction: ServiceRequestDirection = 'received') {
  return useQuery<Operation>({
    queryKey: key(accountId, direction),
    queryFn: skipToken,
    initialData: idle,
    gcTime: Infinity,
    staleTime: Infinity,
  }).data ?? idle;
}

export function requestDecision(client: QueryClient, accountId: string, direction: ServiceRequestDirection = 'received') {
  return client.getQueryData<Operation>(key(accountId, direction)) ?? idle;
}

export function decisionPending({ phase }: Operation) {
  return phase === 'pending' || phase === 'checking';
}

// Sign-out clears the query cache. An earlier operation must neither recreate
// its entry nor finish another operation started after signing in again.
export function advanceDecision(
  client: QueryClient, accountId: string, direction: ServiceRequestDirection, expected: Operation, phase: DecisionPhase,
) {
  return client.setQueryData<Operation>(key(accountId, direction), current => current === expected ? { phase } : undefined);
}
