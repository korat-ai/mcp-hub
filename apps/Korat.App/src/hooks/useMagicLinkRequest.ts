import { immediateWrite } from '@/lib/immediateWrite'
import { useMutation } from '@tanstack/react-query'
import { api } from '@/lib/api'

export function useMagicLinkRequest() {
  return useMutation({
    ...immediateWrite,
    mutationFn: ({ email, returnUrl }: { email: string; returnUrl?: string }) =>
      api.auth.requestMagicLink(email, returnUrl),
    // The sign-in page displays a localized alert instead of a raw default toast.
    onError: () => undefined,
  })
}
