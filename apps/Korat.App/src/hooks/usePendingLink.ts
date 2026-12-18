import { immediateWrite } from '@/lib/immediateWrite'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from '@/lib/api'
import { queryKeys } from '@/lib/queryKeys'

type PendingLinkView = ReturnType<typeof queryKeys.pendingLink.view>

export function usePendingLink(attempt: string | null, view: PendingLinkView) {
  return useQuery({
    queryKey: view,
    queryFn: ({ signal }) => api.auth.pendingLink.read(attempt, signal),
    retry: false,
    refetchOnMount: 'always',
    gcTime: 0,
  })
}

export function useConfirmPendingLink(
  attempt: string | null,
  view: PendingLinkView,
  onWorkConfirmed: (workReturnUrl: unknown) => void,
) {
  const qc = useQueryClient()
  return useMutation({
    ...immediateWrite,
    mutationKey: [...view, 'confirm'],
    gcTime: 0,
    mutationFn: async () => {
      const result = await api.auth.pendingLink.confirm(attempt)
      // The continuation is ephemeral UI state, never mutation-cache data.
      if (attempt) onWorkConfirmed(result?.workReturnUrl)
    },
    // The confirmation page presents a localized error inline.
    onError: () => undefined,
    onSuccess: () => {
      // After confirm the pending cookie is gone server-side: removeQueries (not
      // invalidate) so an unmounting LinkConfirmPage doesn't trigger a guaranteed
      // 404 refetch.
      qc.removeQueries({ queryKey: view, exact: true })
      // Reset (not invalidate) the space cache: if the user reached this page via
      // an unauthenticated IdP redirect, the cache holds ApiError(401). Confirm
      // issues a fresh session cookie, but AuthGate's useEffect would still see
      // the stale error and bounce back to /signin. Reset clears the error so the
      // next /api/space fetch fires fresh.
      qc.resetQueries({ queryKey: queryKeys.space.all })
    },
  })
}

export function useCancelPendingLink(attempt: string | null, view: PendingLinkView) {
  const qc = useQueryClient()
  return useMutation({
    ...immediateWrite,
    mutationKey: [...view, 'cancel'],
    gcTime: 0,
    mutationFn: () => api.auth.pendingLink.cancel(attempt),
    // The confirmation page presents a localized error inline.
    onError: () => undefined,
    onSuccess: () => {
      // Cookie deleted server-side; cache entry would 404 on refetch.
      qc.removeQueries({ queryKey: view, exact: true })
    },
  })
}
