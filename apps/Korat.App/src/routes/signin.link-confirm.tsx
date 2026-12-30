import { createFileRoute, useNavigate, useRouter } from '@tanstack/react-router'
import { useId, useLayoutEffect, useRef, useState, useSyncExternalStore } from 'react'
import { Button } from '@/components/ui/button'
import { usePendingLink, useConfirmPendingLink, useCancelPendingLink } from '@/hooks/usePendingLink'
import { useMessages } from '@/i18n'
import { signinMessages } from '@/i18n/signin'
import { ApiError, apiErrorCode, type PendingLink } from '@/lib/api'
import { queryKeys } from '@/lib/queryKeys'

export const Route = createFileRoute('/signin/link-confirm')({
  component: LinkConfirmPage,
})

/** Exported for test harness — allows mounting LinkConfirmPage in a minimal router. */
export { LinkConfirmPage }

function isUnavailableLink(code: unknown): boolean {
  return code === 'expired' || code === 'no-pending-link' || code === 'replaced'
}

function samePrompt(shown: PendingLink, current: PendingLink): boolean {
  return (shown.promptId ?? null) === (current.promptId ?? null) &&
    (shown.returnUrl ?? null) === (current.returnUrl ?? null) &&
    shown.provider === current.provider && shown.email === current.email &&
    shown.displayName === current.displayName
}

function LinkConfirmPage() {
  const router = useRouter()
  const location = useSyncExternalStore(router.history.subscribe, () => router.history.location)
  const [visit, setVisit] = useState(() => ({ location, version: 0 }))
  if (visit.location !== location) {
    setVisit({ location, version: visit.version + 1 })
  }
  if (!location.pathname.replace(/\/$/, '').endsWith('/signin/link-confirm')) return null

  // A new history entry needs a fresh read, even when it opens the same route.
  return <LinkConfirmView key={visit.version} isCurrentLocation={() => router.history.location === location} />
}

function LinkConfirmView({ isCurrentLocation }: { isCurrentLocation: () => boolean }) {
  const t = useMessages(signinMessages)
  const navigate = useNavigate()
  const view = queryKeys.pendingLink.view(useId())
  const pending = usePendingLink(view)
  const confirm = useConfirmPendingLink(view)
  const cancel = useCancelPendingLink(view)
  const [shown, setShown] = useState<PendingLink>()
  const [changed, setChanged] = useState(false)
  const submitting = useRef(false)
  const replacementVisible = useRef(false)

  // Mutation callbacks outlive the render that submitted them. Once this view
  // shows a replacement, its pending decision must not navigate on completion.
  useLayoutEffect(() => {
    if (changed) replacementVisible.current = true
  }, [changed])

  // Later successful reads may verify the displayed question, but must not replace it.
  if (pending.isSuccess && !pending.isFetching && !pending.isPaused && pending.data) {
    if (!shown) setShown(pending.data)
    else if (!changed && !samePrompt(shown, pending.data)) setChanged(true)
  }

  const confirmCode = apiErrorCode(confirm.error, 400)
  const cancelCode = apiErrorCode(cancel.error, 400)
  const replaced = changed || confirmCode === 'replaced' || cancelCode === 'replaced'
  const expired = replaced || isUnavailableLink(confirmCode) || isUnavailableLink(cancelCode)
  const decisionPending = confirm.isPending || cancel.isPending
  const busy = decisionPending || confirm.isSuccess || cancel.isSuccess

  // A previous successful read can remain cached after a failed or paused recheck.
  // Never show the previous account details or confirmation during that interval.
  if (!expired && (pending.isFetching || (busy && (!pending.isSuccess || pending.isPaused)))) {
    return (
      <div className="signin-result">
        <p role="status" className="text-muted-foreground text-sm">{t.linkLoading}</p>
      </div>
    )
  }

  function backToSignIn(returnUrl?: string | null) {
    if (isCurrentLocation()) {
      void navigate({ to: '/signin', search: { returnUrl: returnUrl ?? undefined } })
    }
  }

  if (!pending.isSuccess || pending.isPaused || !pending.data || !shown || expired) {
    const loadFailed = !expired && (pending.isPaused || (pending.isError &&
      !(pending.error instanceof ApiError && pending.error.status === 404)))
    return (
      <div className="signin-result">
        <div className="w-full max-w-md text-center space-y-4">
          <h1 className="text-2xl font-semibold">{loadFailed ? t.linkLoadFailed : t.nothingToConfirm}</h1>
          <p role={expired || loadFailed ? 'alert' : undefined} className="text-muted-foreground text-sm">
            {replaced ? t.linkReplaced : expired ? t.linkExpired : loadFailed ? t.linkLoadFailedHint : t.noPendingLink}
          </p>
          <Button variant="outline" disabled={decisionPending} onClick={() => backToSignIn(replaced ? undefined : shown?.returnUrl)}>{t.backToSignIn}</Button>
          {loadFailed && (
            <Button onClick={() => void pending.refetch()} disabled={pending.isFetching}>{t.retry}</Button>
          )}
        </div>
      </div>
    )
  }

  const { provider, email, displayName, returnUrl, promptId } = shown

  function handleConfirm() {
    if (busy || submitting.current || !isCurrentLocation()) return
    submitting.current = true
    confirm.mutate(promptId, {
      // A full load: the page may be outside the console (/connect/authorize), and everything read
      // before the sign-in is forgotten. This step cannot be repeated.
      onSuccess: () => {
        if (!replacementVisible.current && isCurrentLocation()) window.location.replace(returnUrl ?? '/app/')
      },
      onError: () => { submitting.current = false },
    })
  }

  function handleCancel() {
    if (busy || submitting.current || !isCurrentLocation()) return
    submitting.current = true
    cancel.mutate(promptId, {
      onSuccess: () => {
        if (!replacementVisible.current) backToSignIn(returnUrl)
      },
      onError: () => { submitting.current = false },
    })
  }

  return (
    <div className="signin-result">
      <div className="w-full max-w-md space-y-6">
        <div className="space-y-2 text-center">
          <h1 className="text-2xl font-bold tracking-tight">{t.linkAccounts}</h1>
          <p className="text-muted-foreground text-sm">
            {t.linkDescription}
          </p>
        </div>

        <div className="rounded-lg border border-border bg-muted/40 p-4 space-y-1 text-sm">
          <div className="flex justify-between gap-3 text-right">
            <span className="text-muted-foreground">{t.newProvider}</span>
            <span className="font-medium capitalize">{provider === 'MagicLink' ? t.email : provider}</span>
          </div>
          <div className="flex justify-between gap-3 text-right">
            <span className="text-muted-foreground">{t.email}</span>
            <span className="font-medium">{email}</span>
          </div>
          {displayName && (
            <div className="flex justify-between gap-3 text-right">
              <span className="text-muted-foreground">{t.name}</span>
              <span className="font-medium">{displayName}</span>
            </div>
          )}
        </div>

        <div className="space-y-3">
          <Button
            className="w-full"
            onClick={handleConfirm}
            disabled={busy}
          >
            {confirm.isPending || confirm.isSuccess ? t.linking : t.confirmLink}
          </Button>
          <Button
            variant="outline"
            className="w-full"
            onClick={handleCancel}
            disabled={busy}
          >
            {cancel.isPending ? t.cancelling : t.cancel}
          </Button>
        </div>

        {confirm.isError && (
          <p className="text-sm text-destructive" role="alert">
            {t.linkFailed}
          </p>
        )}
        {cancel.isError && (
          <p className="text-sm text-destructive" role="alert">
            {t.cancelFailed}
          </p>
        )}
      </div>
    </div>
  )
}
