import { immediateWrite } from '@/lib/immediateWrite'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from '@/lib/api'
import { queryKeys } from '@/lib/queryKeys'

type PendingLinkView = ReturnType<typeof queryKeys.pendingLink.view>
type PendingLinkDecision = { promptId?: string | null; returnUrl?: string | null }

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
    mutationFn: async (decision?: PendingLinkDecision) => {
      const result = await api.auth.pendingLink.confirm(attempt, decision?.promptId)
      // The continuation is ephemeral UI state, never mutation-cache data.
      if (attempt) onWorkConfirmed(result?.workReturnUrl)
    },
    // The confirmation page presents a localized error inline.
    onError: () => undefined,
    onSuccess: () => {
      // An ordinary confirmation loads a new document, discarding the old cache.
      // A work confirmation stays on the page to offer another sign-in.
      if (attempt) {
        qc.removeQueries({ queryKey: view, exact: true })
        qc.resetQueries({ queryKey: queryKeys.space.all })
      }
    },
  })
}

export function useCancelPendingLink(attempt: string | null, view: PendingLinkView) {
  const qc = useQueryClient()
  return useMutation({
    ...immediateWrite,
    mutationKey: [...view, 'cancel'],
    gcTime: 0,
    mutationFn: (decision?: PendingLinkDecision) => api.auth.pendingLink.cancel(attempt, decision?.promptId),
    // The confirmation page presents a localized error inline.
    onError: () => undefined,
    onSuccess: () => {
      // Cookie deleted server-side; cache entry would 404 on refetch.
      qc.removeQueries({ queryKey: view, exact: true })
    },
  })
}
