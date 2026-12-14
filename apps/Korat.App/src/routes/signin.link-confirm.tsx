import { createFileRoute, useNavigate } from '@tanstack/react-router'
import { Button } from '@/components/ui/button'
import { usePendingLink, useConfirmPendingLink, useCancelPendingLink } from '@/hooks/usePendingLink'
import { useMessages } from '@/i18n'
import { signinMessages } from '@/i18n/signin'
import { ApiError } from '@/lib/api'

export const Route = createFileRoute('/signin/link-confirm')({
  component: LinkConfirmPage,
})

/** Exported for test harness — allows mounting LinkConfirmPage in a minimal router. */
export { LinkConfirmPage }

function isUnavailableLink(error: unknown): boolean {
  if (!(error instanceof ApiError) || error.status !== 400) return false
  try {
    const code = (JSON.parse(error.body) as { error?: unknown } | null)?.error
    return code === 'expired' || code === 'no-pending-link'
  } catch {
    return false
  }
}

function LinkConfirmPage() {
  const t = useMessages(signinMessages)
  const navigate = useNavigate()
  const pending = usePendingLink()
  const confirm = useConfirmPendingLink()
  const cancel = useCancelPendingLink()

  // A previous successful read can remain cached after a failed or paused recheck.
  // Never show the previous account details or confirmation during that interval.
  if (pending.isFetching) {
    return (
      <div className="flex min-h-screen items-center justify-center p-6">
        <p role="status" className="text-muted-foreground text-sm">{t.linkLoading}</p>
      </div>
    )
  }

  const expired = isUnavailableLink(confirm.error)
  if (!pending.isSuccess || pending.isPaused || !pending.data || expired) {
    const loadFailed = pending.isPaused || (pending.isError &&
      !(pending.error instanceof ApiError && pending.error.status === 404))
    return (
      <div className="flex min-h-screen items-center justify-center p-6">
        <div className="w-full max-w-md text-center space-y-4">
          <h1 className="text-2xl font-semibold">{loadFailed ? t.linkLoadFailed : t.nothingToConfirm}</h1>
          <p role={expired || loadFailed ? 'alert' : undefined} className="text-muted-foreground text-sm">
            {expired ? t.linkExpired : loadFailed ? t.linkLoadFailedHint : t.noPendingLink}
          </p>
          <Button variant="outline" onClick={() => void navigate({ to: '/signin' })}>{t.backToSignIn}</Button>
          {loadFailed && (
            <Button onClick={() => void pending.refetch()} disabled={pending.isFetching}>{t.retry}</Button>
          )}
        </div>
      </div>
    )
  }

  const { provider, email, displayName } = pending.data

  function handleConfirm() {
    confirm.mutate(undefined, {
      onSuccess: () => void navigate({ to: '/' }),
    })
  }

  function handleCancel() {
    cancel.mutate(undefined, {
      onSuccess: () => void navigate({ to: '/signin' }),
    })
  }

  return (
    <div className="flex min-h-screen items-center justify-center p-6">
      <div className="w-full max-w-md space-y-6">
        <div className="space-y-2 text-center">
          <h1 className="text-2xl font-bold tracking-tight">{t.linkAccounts}</h1>
          <p className="text-muted-foreground text-sm">
            {t.linkDescription}
          </p>
        </div>

        <div className="rounded-lg border border-border bg-muted/40 p-4 space-y-1 text-sm">
          <div className="flex justify-between">
            <span className="text-muted-foreground">{t.newProvider}</span>
            <span className="font-medium capitalize">{provider}</span>
          </div>
          <div className="flex justify-between">
            <span className="text-muted-foreground">{t.email}</span>
            <span className="font-medium">{email}</span>
          </div>
          {displayName && (
            <div className="flex justify-between">
              <span className="text-muted-foreground">{t.name}</span>
              <span className="font-medium">{displayName}</span>
            </div>
          )}
        </div>

        <div className="space-y-3">
          <Button
            className="w-full"
            onClick={handleConfirm}
            disabled={confirm.isPending || cancel.isPending}
          >
            {confirm.isPending ? t.linking : t.confirmLink}
          </Button>
          <Button
            variant="outline"
            className="w-full"
            onClick={handleCancel}
            disabled={confirm.isPending || cancel.isPending}
          >
            {cancel.isPending ? t.cancelling : t.cancel}
          </Button>
        </div>

        {confirm.isError && (
          <p className="text-xs text-destructive text-center" role="alert">
            {t.linkFailed}
          </p>
        )}
        {cancel.isError && (
          <p className="text-xs text-destructive text-center" role="alert">
            {t.cancelFailed}
          </p>
        )}
      </div>
    </div>
  )
}
