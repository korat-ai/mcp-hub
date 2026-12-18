import { createFileRoute, useNavigate, useRouter } from '@tanstack/react-router'
import { useEffect, useId, useRef, useState, useSyncExternalStore } from 'react'
import { Button } from '@/components/ui/button'
import { usePendingLink, useConfirmPendingLink, useCancelPendingLink } from '@/hooks/usePendingLink'
import { useMessages } from '@/i18n'
import { signinMessages } from '@/i18n/signin'
import { ApiError } from '@/lib/api'
import { queryKeys } from '@/lib/queryKeys'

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
    <div className="flex min-h-screen items-center justify-center p-6">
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
    <div className="flex min-h-screen items-center justify-center p-6">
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

  // A previous successful read can remain cached after a failed or paused recheck.
  // Never show the previous account details or confirmation during that interval.
  if (pending.isFetching) {
    return (
      <div className="flex min-h-screen items-center justify-center p-6">
        <p role="status" className="text-muted-foreground text-sm">{t.linkLoading}</p>
      </div>
    )
  }

  const expired = isUnavailableLink(confirm.error) || (attempt !== null && isUnavailableLink(cancel.error))
  if (!pending.isSuccess || pending.isPaused || !pending.data || expired) {
    const loadFailed = pending.isPaused || (pending.isError &&
      !(pending.error instanceof ApiError && pending.error.status === 404))
    if (attempt && (expired || !loadFailed)) return <WorkLinkUnavailable />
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
    if (!isCurrentLocation()) return
    confirm.mutate(undefined, {
      onSuccess: () => {
        if (!attempt && isCurrentLocation()) void navigate({ to: '/' })
      },
    })
  }

  function handleCancel() {
    if (!isCurrentLocation()) return
    cancel.mutate(undefined, {
      onSuccess: () => {
        if (isCurrentLocation()) void navigate({ to: '/signin' })
      },
    })
  }

  return (
    <div className="flex min-h-screen items-center justify-center p-6">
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
            <dd className={`font-medium [overflow-wrap:anywhere] sm:text-right ${provider === 'KoratSso' ? '' : 'capitalize'}`}>{provider === 'KoratSso' ? t.workAccountProvider : provider}</dd>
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
            disabled={confirm.isPending || cancel.isPending}
          >
            {confirm.isPending ? t.linking : t.confirmLink}
          </Button>
          <Button
            variant="outline"
            className="w-full min-h-11 h-auto whitespace-normal px-4 py-2"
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
