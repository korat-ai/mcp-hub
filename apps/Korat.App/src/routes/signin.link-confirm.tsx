import { createFileRoute, useNavigate, useRouter } from '@tanstack/react-router'
import { useEffect, useId, useLayoutEffect, useRef, useState, useSyncExternalStore } from 'react'
import { Button } from '@/components/ui/button'
import { usePendingLink, useConfirmPendingLink, useCancelPendingLink } from '@/hooks/usePendingLink'
import { useMessages } from '@/i18n'
import { signinMessages } from '@/i18n/signin'
import { ApiError, apiErrorCode } from '@/lib/api'
import { queryKeys } from '@/lib/queryKeys'

export const Route = createFileRoute('/signin/link-confirm')({
  component: LinkConfirmPage,
})

/** Exported for test harness — allows mounting LinkConfirmPage in a minimal router. */
export { LinkConfirmPage }

function isUnavailableLink(code: unknown): boolean {
  return code === 'expired' || code === 'no-pending-link' || code === 'replaced'
}

type PendingLink = NonNullable<ReturnType<typeof usePendingLink>['data']>

function samePrompt(shown: PendingLink, current: PendingLink): boolean {
  return (shown.promptId ?? null) === (current.promptId ?? null) &&
    (shown.returnUrl ?? null) === (current.returnUrl ?? null) &&
    shown.provider === current.provider && shown.email === current.email &&
    shown.displayName === current.displayName
}

function LinkConfirmPage() {
  const router = useRouter()
  // Subscribe to history so a fragment change invalidates the page immediately.
  // Inspect the current history fragment, which the router may canonicalize.
  const location = useSyncExternalStore(router.history.subscribe, () => router.history.location)
  const [view, setView] = useState(() => ({ location, version: 0 }))
  // Going back can restore the same entry key and href after another attempt.
  // History gives every navigation a fresh snapshot, even for a batched round trip.
  if (view.location !== location) {
    setView({ location, version: view.version + 1 })
  }
  const { hash } = location
  const attempt = /^#work=([0-9a-f]{32})$/.exec(hash)?.[1] ?? null

  if (!location.pathname.replace(/\/$/, '').endsWith('/signin/link-confirm')) return null
  if (hash && (!attempt || attempt === '00000000000000000000000000000000')) {
    return <WorkLinkUnavailable />
  }

  function isCurrentLocation() {
    return router.history.location === location
  }

  return <LinkConfirmContext key={view.version} attempt={attempt} isCurrentLocation={isCurrentLocation} />
}

function workSignInHref(workReturnUrl: unknown): string | null {
  const prefix = '/connect/authorize?'
  if (typeof workReturnUrl !== 'string' || !workReturnUrl.startsWith(prefix) ||
    workReturnUrl.length === prefix.length || /[\s#]/u.test(workReturnUrl)) return null
  return `/signin/korat?${new URLSearchParams({ returnUrl: workReturnUrl })}`
}

function WorkLinkUnavailable() {
  const t = useMessages(signinMessages)
  const navigate = useNavigate()
  const heading = useRef<HTMLHeadingElement>(null)
  useEffect(() => { heading.current?.focus() }, [])
  return (
    <div className="signin-result">
      <div className="w-full max-w-md space-y-4 text-center">
        <h1 ref={heading} tabIndex={-1} className="text-2xl font-semibold">{t.nothingToConfirm}</h1>
        <p role="alert" className="text-sm text-muted-foreground">{t.workLinkExpired}</p>
        <Button variant="outline" onClick={() => void navigate({ to: '/signin' })}>{t.backToSignIn}</Button>
      </div>
    </div>
  )
}

function WorkLinkComplete({ href, isCurrentLocation }: { href: string | null; isCurrentLocation: () => boolean }) {
  const t = useMessages(signinMessages)
  const navigate = useNavigate()
  const heading = useRef<HTMLHeadingElement>(null)
  useEffect(() => { heading.current?.focus() }, [])
  return (
    <div className="signin-result">
      <div className="w-full max-w-md space-y-5 text-center">
        <h1 ref={heading} tabIndex={-1} className="text-2xl font-bold tracking-tight">{t.accountsLinked}</h1>
        <p className="text-sm text-muted-foreground">{href ? t.workLinkCompleteHint : t.workLinkRestart}</p>
        {href ? (
          <Button asChild className="w-full min-h-11 h-auto whitespace-normal px-4 py-2">
            <a href={href} referrerPolicy="no-referrer" onClick={event => {
              if (!isCurrentLocation()) event.preventDefault()
            }}>{t.continueWorkAccount}</a>
          </Button>
        ) : (
          <Button variant="outline" onClick={() => void navigate({ to: '/signin' })}>{t.backToSignIn}</Button>
        )}
      </div>
    </div>
  )
}

function LinkConfirmContext({ attempt, isCurrentLocation }: {
  attempt: string | null
  isCurrentLocation: () => boolean
}) {
  const [workCompletion, setWorkCompletion] = useState<{ href: string | null } | null>(null)
  const active = useRef(false)
  useEffect(() => {
    active.current = true
    return () => { active.current = false }
  }, [])
  function handleWorkConfirmed(workReturnUrl: unknown) {
    if (active.current && isCurrentLocation()) {
      setWorkCompletion({ href: workSignInHref(workReturnUrl) })
    }
  }

  if (workCompletion) return <WorkLinkComplete href={workCompletion.href} isCurrentLocation={isCurrentLocation} />
  return <LinkConfirmView attempt={attempt} isCurrentLocation={isCurrentLocation} onWorkConfirmed={handleWorkConfirmed} />
}

function LinkConfirmView({ attempt, isCurrentLocation, onWorkConfirmed }: {
  attempt: string | null
  isCurrentLocation: () => boolean
  onWorkConfirmed: (workReturnUrl: unknown) => void
}) {
  const t = useMessages(signinMessages)
  const navigate = useNavigate()
  const view = queryKeys.pendingLink.view(attempt, useId())
  const pending = usePendingLink(attempt, view)
  const confirm = useConfirmPendingLink(attempt, view, onWorkConfirmed)
  const cancel = useCancelPendingLink(attempt, view)
  const [ordinaryShown, setOrdinaryShown] = useState<PendingLink>()
  const [changed, setChanged] = useState(false)
  const submitting = useRef(false)
  const replacementVisible = useRef(false)

  // Pending callbacks retain the render which submitted their decision. A later
  // committed replacement must prevent them from navigating the ordinary view.
  useLayoutEffect(() => {
    if (changed) replacementVisible.current = true
  }, [changed])

  // Subsequent reads can verify the ordinary prompt, but cannot replace it.
  if (!attempt && pending.isSuccess && !pending.isFetching && !pending.isPaused && pending.data) {
    if (!ordinaryShown) setOrdinaryShown(pending.data)
    else if (!changed && !samePrompt(ordinaryShown, pending.data)) setChanged(true)
  }
  const shown = attempt ? pending.data : ordinaryShown

  const confirmCode = apiErrorCode(confirm.error, 400)
  const cancelCode = apiErrorCode(cancel.error, 400)
  const expiredConfirm = isUnavailableLink(confirmCode)
  const expiredCancel = isUnavailableLink(cancelCode) &&
    (attempt !== null || cancel.variables?.promptId != null || cancelCode === 'replaced')
  const replaced = changed || confirmCode === 'replaced' || cancelCode === 'replaced'
  const expired = replaced || expiredConfirm || expiredCancel
  const decisionPending = confirm.isPending || cancel.isPending
  const busy = decisionPending || confirm.isSuccess || cancel.isSuccess

  // During an ordinary decision, a failed or paused recheck cannot restore the form.
  if (!expired && (pending.isFetching || (!attempt && busy && (!pending.isSuccess || pending.isPaused)))) {
    return (
      <div className="signin-result">
        <p role="status" className="text-muted-foreground text-sm">{t.linkLoading}</p>
      </div>
    )
  }

  function backToSignIn(returnUrl?: string | null) {
    if (isCurrentLocation()) {
      void navigate({
        to: '/signin',
        search: { returnUrl: attempt ? undefined : returnUrl ?? undefined },
      })
    }
  }

  if (!pending.isSuccess || pending.isPaused || !pending.data || !shown || expired) {
    const loadFailed = !expired && (pending.isPaused || (pending.isError &&
      !(pending.error instanceof ApiError && pending.error.status === 404)))
    if (attempt && (expired || !loadFailed)) return <WorkLinkUnavailable />
    return (
      <div className="signin-result">
        <div className="w-full max-w-md text-center space-y-4">
          <h1 className="text-2xl font-semibold">{loadFailed ? t.linkLoadFailed : t.nothingToConfirm}</h1>
          <p role={expired || loadFailed ? 'alert' : undefined} className="text-muted-foreground text-sm">
            {replaced ? t.linkReplaced : expired ? t.linkExpired : loadFailed ? t.linkLoadFailedHint : t.noPendingLink}
          </p>
          <Button variant="outline" disabled={!attempt && decisionPending} onClick={() => backToSignIn(replaced ? undefined : shown?.returnUrl)}>{t.backToSignIn}</Button>
          {loadFailed && (
            <Button onClick={() => void pending.refetch()} disabled={pending.isFetching}>{t.retry}</Button>
          )}
        </div>
      </div>
    )
  }

  const { provider, email, displayName, returnUrl, promptId } = shown
  const providerLabel = provider === 'KoratSso' ? t.workAccountProvider : provider === 'MagicLink' ? t.email : provider

  function handleConfirm() {
    if (!isCurrentLocation() || (!attempt && (busy || submitting.current || replacementVisible.current))) return
    if (!attempt) submitting.current = true
    confirm.mutate(attempt ? undefined : { promptId, returnUrl }, {
      onSuccess: () => {
        if (!attempt && !replacementVisible.current && isCurrentLocation()) window.location.replace(returnUrl ?? '/app/')
      },
      onError: () => { submitting.current = false },
    })
  }

  function handleCancel() {
    if (!isCurrentLocation() || (!attempt && (busy || submitting.current || replacementVisible.current))) return
    if (!attempt) submitting.current = true
    cancel.mutate(attempt ? undefined : { promptId, returnUrl }, {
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
            {attempt ? t.workLinkDescription : t.linkDescription}
          </p>
        </div>

        <dl className="min-w-0 rounded-lg border border-border bg-muted/40 p-4 space-y-3 text-sm">
          <div className="grid gap-1 sm:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]">
            <dt className="text-muted-foreground">{t.newProvider}</dt>
            <dd className={`font-medium [overflow-wrap:anywhere] sm:text-right ${providerLabel === provider ? 'capitalize' : ''}`}>{providerLabel}</dd>
          </div>
          <div className="grid gap-1 sm:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]">
            <dt className="text-muted-foreground">{t.email}</dt>
            <dd className="font-medium [overflow-wrap:anywhere] sm:text-right">{email}</dd>
          </div>
          {displayName && (
            <div className="grid gap-1 sm:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]">
              <dt className="text-muted-foreground">{t.name}</dt>
              <dd className="font-medium [overflow-wrap:anywhere] sm:text-right">{displayName}</dd>
            </div>
          )}
        </dl>

        <div className="space-y-3">
          <Button
            className="w-full min-h-11 h-auto whitespace-normal px-4 py-2"
            onClick={handleConfirm}
            disabled={busy}
          >
            {confirm.isPending || confirm.isSuccess ? t.linking : t.confirmLink}
          </Button>
          <Button
            variant="outline"
            className="w-full min-h-11 h-auto whitespace-normal px-4 py-2"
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
