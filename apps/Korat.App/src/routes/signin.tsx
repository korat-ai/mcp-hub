import { useQuery } from '@tanstack/react-query'
import { createFileRoute, Link, Outlet, useSearch } from '@tanstack/react-router'
import { BriefcaseBusinessIcon } from 'lucide-react'
import { useState } from 'react'
import { useMagicLinkRequest } from '@/hooks/useMagicLinkRequest'
import { formatMessage, useLocale } from '@/i18n'
import { signinMessages } from '@/i18n/signin'
import { api } from '@/lib/api'
import { queryKeys } from '@/lib/queryKeys'

type SigninSearch = { returnUrl?: string; error?: string }

export const Route = createFileRoute('/signin')({
  // Return type declared explicitly with optional keys so TanStack Router
  // treats search params as optional at Link/navigate call sites
  // (`<Link to="/signin">` without search must typecheck).
  validateSearch: (search: Record<string, unknown>): SigninSearch => {
    const out: SigninSearch = {}
    if (typeof search.returnUrl === 'string') out.returnUrl = search.returnUrl
    if (typeof search.error === 'string') out.error = search.error
    return out
  },
  component: SignInLayout,
})

/** Exported for test harness — allows mounting SignInPage in a minimal router. */
export { SignInPage }

function SignInLayout() {
  return <Outlet />
}

function providerHref(provider: string, returnUrl?: string) {
  const params = new URLSearchParams()
  if (returnUrl) params.set('returnUrl', returnUrl)
  const qs = params.toString()
  return `/signin/${provider}${qs ? `?${qs}` : ''}`
}

const providerLinkClass = 'flex w-full items-center justify-center gap-3 rounded-md border border-input bg-background px-4 py-2.5 text-sm font-medium shadow-sm hover:bg-muted transition-colors'

function getErrorMessage(error: string | undefined, t: typeof signinMessages.en): string | null {
  switch (error) {
    case undefined:
    case '':
      return null
    case 'unverified_email':
      return t.unverifiedEmail
    case 'github':
      return t.githubFailed
    case 'google':
      return t.googleFailed
    default:
      return t.signInFailed
  }
}

function SignInPage() {
  const { returnUrl, error } = useSearch({ from: '/signin' })
  const locale = useLocale()
  const t = signinMessages[locale]
  const [email, setEmail] = useState('')
  const [emailError, setEmailError] = useState<'emailRequired' | 'emailInvalid'>()
  const [submittedEmail, setSubmittedEmail] = useState<string>()

  const errorMessage = getErrorMessage(error, t)

  const magicLink = useMagicLinkRequest()
  const signinOptions = useQuery({
    queryKey: queryKeys.auth.signinOptions(),
    queryFn: ({ signal }) => api.auth.signinOptions(signal),
    retry: false,
    gcTime: 0,
    refetchOnMount: 'always',
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  })
  const showWorkSignIn = signinOptions.isSuccess && signinOptions.fetchStatus === 'idle' && signinOptions.data

  function handleMagicLink(e: React.FormEvent) {
    e.preventDefault()
    // onSuccess (not onSettled): the anti-enumeration story applies to the
    // server's 2xx-for-unknown-email response, NOT to transport/server
    // failures. Show the generic copy only when the request actually reached
    // the server; surface a retry hint on transport failure instead.
    magicLink.mutate(
      { email },
      { onSuccess: () => setSubmittedEmail(email) },
    )
  }

  if (submittedEmail !== undefined) {
    return (
      <div className="flex min-h-screen items-center justify-center p-6">
        <div className="w-full max-w-md space-y-5 text-center">
          <h1 className="text-2xl font-semibold">{t.checkEmail}</h1>
          <p className="text-muted-foreground">
            {t.emailSentTo}{' '}
            <span className="font-medium text-foreground break-all">{submittedEmail}</span>.
          </p>
          <ul className="list-disc space-y-1.5 rounded-md border border-border/60 bg-muted/40 py-3 pr-4 pl-8 text-left text-sm text-muted-foreground">
            <li>
              {t.validityBefore}{' '}
              <span className="font-medium text-foreground">
                {formatMessage(t.validityDuration, { count: new Intl.NumberFormat(locale).format(1) })}
              </span>{' '}{t.validityAfter}
            </li>
            <li>{t.spamBefore}{' '}<span className="font-medium text-foreground">{t.spamAction}</span>{t.spamAfter}</li>
            <li>{t.wrongAddress}</li>
          </ul>
          <button
            type="button"
            onClick={() => setSubmittedEmail(undefined)}
            className="text-sm underline underline-offset-2 text-muted-foreground hover:text-foreground"
          >
            <span aria-hidden="true">←</span> {t.differentEmail}
          </button>
        </div>
      </div>
    )
  }


  return (
    <div className="flex min-h-screen items-center justify-center p-6">
      <div className="w-full max-w-md space-y-8">
        <div className="space-y-2 text-center">
          <h1 className="text-3xl font-bold tracking-tight">{t.signInTitle}</h1>
          <p className="text-muted-foreground text-sm">
            {t.intro}
          </p>
        </div>

        {errorMessage && (
          <div
            role="alert"
            className="rounded-md border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm text-destructive"
          >
            {errorMessage}
          </div>
        )}

        {/* Provider buttons */}
        <div className="space-y-3">
          <a
            href={providerHref('github', returnUrl)}
            className={providerLinkClass}
          >
            <svg viewBox="0 0 16 16" className="size-4 fill-current" aria-hidden="true">
              <path d="M8 0C3.58 0 0 3.58 0 8c0 3.54 2.29 6.53 5.47 7.59.4.07.55-.17.55-.38 0-.19-.01-.82-.01-1.49-2.01.37-2.53-.49-2.69-.94-.09-.23-.48-.94-.82-1.13-.28-.15-.68-.52-.01-.53.63-.01 1.08.58 1.23.82.72 1.21 1.87.87 2.33.66.07-.52.28-.87.51-1.07-1.78-.2-3.64-.89-3.64-3.95 0-.87.31-1.59.82-2.15-.08-.2-.36-1.02.08-2.12 0 0 .67-.21 2.2.82a7.69 7.69 0 0 1 2-.27c.68 0 1.36.09 2 .27 1.53-1.04 2.2-.82 2.2-.82.44 1.1.16 1.92.08 2.12.51.56.82 1.27.82 2.15 0 3.07-1.87 3.75-3.65 3.95.29.25.54.73.54 1.48 0 1.07-.01 1.93-.01 2.2 0 .21.15.46.55.38A8.013 8.013 0 0 0 16 8c0-4.42-3.58-8-8-8z" />
            </svg>
            {t.github}
          </a>

          <a
            href={providerHref('google', returnUrl)}
            className={providerLinkClass}
          >
            <svg viewBox="0 0 24 24" className="size-4" aria-hidden="true">
              <path
                fill="#4285F4"
                d="M22.56 12.25c0-.78-.07-1.53-.2-2.25H12v4.26h5.92c-.26 1.37-1.04 2.53-2.21 3.31v2.77h3.57c2.08-1.92 3.28-4.74 3.28-8.09z"
              />
              <path
                fill="#34A853"
                d="M12 23c2.97 0 5.46-.98 7.28-2.66l-3.57-2.77c-.98.66-2.23 1.06-3.71 1.06-2.86 0-5.29-1.93-6.16-4.53H2.18v2.84C3.99 20.53 7.7 23 12 23z"
              />
              <path
                fill="#FBBC05"
                d="M5.84 14.09c-.22-.66-.35-1.36-.35-2.09s.13-1.43.35-2.09V7.07H2.18C1.43 8.55 1 10.22 1 12s.43 3.45 1.18 4.93l3.66-2.84z"
              />
              <path
                fill="#EA4335"
                d="M12 5.38c1.62 0 3.06.56 4.21 1.64l3.15-3.15C17.45 2.09 14.97 1 12 1 7.7 1 3.99 3.47 2.18 7.07l3.66 2.84c.87-2.6 3.3-4.53 6.16-4.53z"
              />
            </svg>
            {t.google}
          </a>

          {showWorkSignIn && (
            <a href={providerHref('korat', returnUrl)} className={`${providerLinkClass} text-center`}>
              <BriefcaseBusinessIcon className="size-4 shrink-0" aria-hidden="true" />
              {t.workSignIn}
            </a>
          )}
        </div>

        <div className="relative">
          <div className="absolute inset-0 flex items-center">
            <span className="w-full border-t border-border" />
          </div>
          <div className="relative flex justify-center text-xs uppercase">
            <span className="bg-background px-2 text-muted-foreground">{t.orEmail}</span>
          </div>
        </div>

        {/* Magic link form */}
        <form onSubmit={handleMagicLink} className="space-y-3">
          <div className="space-y-1.5">
            <label htmlFor="email" className="block text-sm font-medium">
              {t.emailAddress}
            </label>
            <input
              id="email"
              type="email"
              required
              value={email}
              onChange={(e) => {
                setEmail(e.target.value)
                setEmailError(undefined)
              }}
              onInvalid={(event) => {
                event.preventDefault()
                setEmailError(event.currentTarget.validity.valueMissing ? 'emailRequired' : 'emailInvalid')
                event.currentTarget.focus()
              }}
              aria-invalid={emailError !== undefined}
              aria-describedby={emailError ? 'signin-email-error' : undefined}
              placeholder="you@example.com"
              className="w-full rounded-md border border-input bg-background px-3 py-2 text-sm focus:outline-none focus:ring-2 focus:ring-ring"
            />
            {emailError && <p id="signin-email-error" role="alert" className="text-xs text-destructive">{t[emailError]}</p>}
          </div>
          <button
            type="submit"
            disabled={magicLink.isPending}
            className="w-full rounded-md bg-primary px-4 py-2.5 text-sm font-medium text-primary-foreground hover:bg-primary/90 disabled:opacity-50 transition-colors"
          >
            {magicLink.isPending ? t.sending : t.sendLink}
          </button>
          {magicLink.isError && !emailError && (
            <p className="text-xs text-destructive" role="alert">
              {t.sendFailed}
            </p>
          )}
        </form>

        {returnUrl && (
          <p className="text-center text-xs text-muted-foreground">
            {t.returnAfter}{' '}
            <Link to="/" className="underline underline-offset-2 hover:text-foreground">
              {t.home}
            </Link>
          </p>
        )}
      </div>
    </div>
  )
}
