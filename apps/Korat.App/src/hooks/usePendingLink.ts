import { immediateWrite } from '@/lib/immediateWrite'
import { useMutation, useQuery } from '@tanstack/react-query'
import { api } from '@/lib/api'
import { queryKeys } from '@/lib/queryKeys'

type PendingLinkView = ReturnType<typeof queryKeys.pendingLink.view>

export function usePendingLink(view: PendingLinkView) {
  return useQuery({
    queryKey: view,
    queryFn: ({ signal }) => api.auth.pendingLink.read(signal),
    retry: false,
    refetchOnMount: 'always',
    gcTime: 0,
  })
}

export function useConfirmPendingLink(view: PendingLinkView) {
  return useMutation({
    ...immediateWrite,
    mutationKey: [...view, 'confirm'],
    gcTime: 0,
    mutationFn: api.auth.pendingLink.confirm,
    // The confirmation page presents a localized error inline.
    onError: () => undefined,
  })
}

export function useCancelPendingLink(view: PendingLinkView) {
  return useMutation({
    ...immediateWrite,
    mutationKey: [...view, 'cancel'],
    gcTime: 0,
    mutationFn: api.auth.pendingLink.cancel,
    // The confirmation page presents a localized error inline.
    onError: () => undefined,
  })
}
