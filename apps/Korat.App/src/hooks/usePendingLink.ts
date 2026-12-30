import { immediateWrite } from '@/lib/immediateWrite'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from '@/lib/api'
import { queryKeys } from '@/lib/queryKeys'

export function usePendingLink() {
  return useQuery({
    queryKey: queryKeys.pendingLink.all,
    queryFn: api.auth.pendingLink.read,
    retry: false,
    refetchOnMount: 'always',
    gcTime: 0,
  })
}

export function useConfirmPendingLink() {
  // Nothing is cleared after success: the page then loads the console anew.
  return useMutation({
    ...immediateWrite,
    mutationFn: api.auth.pendingLink.confirm,
    // The confirmation page presents a localized error inline.
    onError: () => undefined,
  })
}

export function useCancelPendingLink() {
  const qc = useQueryClient()
  return useMutation({
    ...immediateWrite,
    mutationFn: api.auth.pendingLink.cancel,
    // The confirmation page presents a localized error inline.
    onError: () => undefined,
    onSuccess: () => {
      // Cookie deleted server-side; cache entry would 404 on refetch.
      qc.removeQueries({ queryKey: queryKeys.pendingLink.all })
    },
  })
}
