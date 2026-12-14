import { createFileRoute } from '@tanstack/react-router'
import { useState } from 'react'
import { api, ApiError } from '@/lib/api'
import { useMessages } from '@/i18n'
import { cliMessages } from '@/i18n/cli'

type CliAuthorizeSearch = { code?: string }

export const Route = createFileRoute('/cli/authorize')({
  validateSearch: (search: Record<string, unknown>): CliAuthorizeSearch => ({
    code: typeof search.code === 'string' ? search.code.trim().toUpperCase() : undefined,
  }),
  component: CliAuthorizePage,
})

/** Exported for test harness — allows mounting CliAuthorizePage in a minimal router. */
export { CliAuthorizePage }

type PageState = 'idle' | 'approving' | 'denying' | 'approved' | 'denied' | 'error'

type PageError = 'signInRequired' | 'invalidCode' | 'requestFailed'

function CliAuthorizePage() {
  const t = useMessages(cliMessages)
  const { code: codeFromUrl } = Route.useSearch()
  // codeFromUrl — from ?code= query param (pre-filled, shown statically).
  // userCode — what the user typed manually, or falls back to the URL code on error
  // so the user can correct a garbled link without having to strip the query string.
  const [userCode, setUserCode] = useState('')
  const [state, setState] = useState<PageState>('idle')
  const [error, setError] = useState<PageError | null>(null)
  // When the URL code returned 404 we fall back to the editable input so the user
  // can correct a truncated/garbled link.
  const [urlCodeFailed, setUrlCodeFailed] = useState(false)

  // Resolved code: prefer the URL param (unless it already failed), fall back to manual input.
  const effectiveCode = (codeFromUrl && !urlCodeFailed) ? codeFromUrl : userCode.trim().toUpperCase()

  async function handleDecision(action: 'approve' | 'deny') {
    if (!effectiveCode) return
    setState(action === 'approve' ? 'approving' : 'denying')
    setError(null)
    try {
      await api.cli[action](effectiveCode)
      setState(action === 'approve' ? 'approved' : 'denied')
    } catch (err: unknown) {
      if (err instanceof ApiError && err.status === 401) {
        setError('signInRequired')
      } else if (err instanceof ApiError && err.status === 404) {
        // A URL-supplied code can be corrected after a rejected attempt.
        if (codeFromUrl && !urlCodeFailed) {
          setUrlCodeFailed(true)
          setUserCode(codeFromUrl)
        }
        setError('invalidCode')
      } else {
        setError('requestFailed')
      }
      setState('error')
    }
  }

  if (state === 'approved') {
    return (
      <div className="flex min-h-screen items-center justify-center p-6">
        <div className="w-full max-w-md text-center space-y-4">
          <h1 className="text-2xl font-semibold">{t.approved}</h1>
          <p className="text-muted-foreground text-sm">
            {t.approvedDescription}
          </p>
        </div>
      </div>
    )
  }

  if (state === 'denied') {
    return (
      <div className="flex min-h-screen items-center justify-center p-6">
        <div className="w-full max-w-md text-center space-y-4">
          <h1 className="text-2xl font-semibold">{t.denied}</h1>
          <p className="text-muted-foreground text-sm">
            {t.deniedDescription}
          </p>
        </div>
      </div>
    )
  }

  const busy = state === 'approving' || state === 'denying'

  return (
    <div className="flex min-h-screen items-center justify-center p-6">
      <div className="w-full max-w-md space-y-8">
        <div className="space-y-2 text-center">
          <h1 className="text-2xl font-bold tracking-tight">{t.authorize}</h1>
          <p className="text-muted-foreground text-sm">
            {t.requestDescription}
          </p>
        </div>

        <div className="rounded-lg border border-border bg-muted/40 p-6 space-y-4">
          {codeFromUrl && !urlCodeFailed ? (
            <>
              <p className="text-sm text-muted-foreground text-center">
                {t.confirmCode}
              </p>
              <p className="text-center font-mono text-3xl font-bold tracking-widest" aria-label={t.userCode}>
                {codeFromUrl}
              </p>
            </>
          ) : (
            <div className="space-y-1.5">
              <label htmlFor="user-code" className="block text-sm font-medium">
                {urlCodeFailed ? t.correctCode : t.enterCode}
              </label>
              <input
                id="user-code"
                type="text"
                value={userCode}
                onChange={(e) => setUserCode(e.target.value.toUpperCase())}
                placeholder="XXXXXXXX"
                className="w-full rounded-md border border-input bg-background px-3 py-2 text-sm font-mono uppercase tracking-widest placeholder:normal-case placeholder:tracking-normal focus:outline-none focus:ring-2 focus:ring-ring"
              />
            </div>
          )}
        </div>

        {error && (
          <p className="text-xs text-destructive text-center" role="alert">
            {t[error]}
          </p>
        )}

        <div className="flex flex-col gap-3">
          <button
            type="button"
            disabled={busy || !effectiveCode}
            onClick={() => void handleDecision('approve')}
            className="w-full rounded-md bg-primary px-4 py-2.5 text-sm font-medium text-primary-foreground hover:bg-primary/90 disabled:opacity-50 transition-colors"
          >
            {state === 'approving' ? t.approving : t.approve}
          </button>
          <button
            type="button"
            disabled={busy || !effectiveCode}
            onClick={() => void handleDecision('deny')}
            className="w-full rounded-md border border-input bg-background px-4 py-2.5 text-sm font-medium hover:bg-muted disabled:opacity-50 transition-colors"
          >
            {state === 'denying' ? t.denying : t.deny}
          </button>
        </div>

        <p className="text-center text-xs text-muted-foreground">
          {t.authorizeWarning}
        </p>
      </div>
    </div>
  )
}
