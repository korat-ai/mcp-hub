import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { server } from '../setup';
import { withQueryClient } from '../test-utils';

// Import the page component lazily after the route module is loaded.
// SignInPage is the default internal component exported for testing purposes.
import { SignInPage } from '@/routes/signin';
import { setLanguage } from '@/i18n';

// ---------------------------------------------------------------------------
// Minimal router harness — wraps SignInPage at /signin without full AppShell.
// ---------------------------------------------------------------------------

function makeSignInRouter(initialUrl = '/signin') {
  const rootRoute = createRootRoute()
  const signinRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/signin',
    component: SignInPage,
    validateSearch: (search: Record<string, unknown>) => ({
      returnUrl: typeof search.returnUrl === 'string' ? search.returnUrl : undefined,
      error: typeof search.error === 'string' ? search.error : undefined,
    }),
  })
  const homeRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/',
    component: () => <div>home</div>,
  })
  return createRouter({
    routeTree: rootRoute.addChildren([signinRoute, homeRoute]),
    history: createMemoryHistory({ initialEntries: [initialUrl] }),
  })
}

function renderSignIn(initialUrl = '/signin') {
  const router = makeSignInRouter(initialUrl)
  render(withQueryClient(<RouterProvider router={router} />))
  return router
}

// ---------------------------------------------------------------------------
// MSW handlers (added on top of setup.ts defaults, reset after each test)
// ---------------------------------------------------------------------------

beforeEach(() => {
  server.use(
    http.post('/signin/magic-link', () => new HttpResponse(null, { status: 204 })),
  )
})
afterEach(() => setLanguage('auto'))

// ---------------------------------------------------------------------------
// Tests
// ---------------------------------------------------------------------------

describe('SignIn page', () => {
  it('renders provider buttons and email form', async () => {
    renderSignIn()
    expect(await screen.findByText(/sign in to korat/i)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /continue with github/i })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: /continue with google/i })).toBeInTheDocument()
    expect(screen.getByLabelText(/email address/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /send sign-in link/i })).toBeInTheDocument()
  })

  it('shows anti-enumeration confirmation copy after magic-link submit', async () => {
    const user = userEvent.setup()
    renderSignIn()

    const emailInput = await screen.findByLabelText(/email address/i)
    await user.type(emailInput, 'test@example.com')
    await user.click(screen.getByRole('button', { name: /send sign-in link/i }))

    await waitFor(() =>
      expect(screen.getByText(/a sign-in link is on its way/i)).toBeInTheDocument(),
    )
    // New confirmation UX: shows the target address (catches typos), validity + junk hint, and a way back.
    expect(screen.getByText('test@example.com')).toBeInTheDocument()
    expect(screen.getByText(/1 hour/i)).toBeInTheDocument()
    expect(screen.getByText(/spam \/ junk/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /use a different email/i })).toBeInTheDocument()
  })

  it('propagates returnUrl into provider href', async () => {
    renderSignIn('/signin?returnUrl=%2Fgrants')

    const githubLink = await screen.findByRole('link', { name: /continue with github/i })
    expect(githubLink).toHaveAttribute('href', expect.stringContaining('returnUrl='))
    expect(githubLink).toHaveAttribute('href', expect.stringContaining('%2Fgrants'))
  })

  it.each([
    ['/app/approve/r1', '/app/approve/r1'],
    ['/app/grants?filter=active#section', '/app/grants'],
    ['/app/account/sharing?invite=fixture#fixture', '/app/account/sharing'],
    ['/app/', '/app/'],
    ['/app', undefined],
  ])('sends only the console path with the email request (%s)', async (returnUrl, expected) => {
    let body: unknown
    server.use(http.post('/signin/magic-link', async ({ request }) => {
      body = await request.json()
      return new HttpResponse(null, { status: 204 })
    }))
    const user = userEvent.setup()
    renderSignIn(`/signin?${new URLSearchParams({ returnUrl })}`)
    await user.type(await screen.findByLabelText(/email address/i), 'test@example.com')
    expect(screen.queryByText(/opens the Overview/)).toBeNull()
    await user.click(screen.getByRole('button', { name: /send sign-in link/i }))
    expect(await screen.findByText(/a sign-in link is on its way/i)).toBeInTheDocument()
    expect(screen.queryByText(/opens the Overview/)).toBeNull()
    expect(body).toEqual(expected ? { email: 'test@example.com', returnUrl: expected } : { email: 'test@example.com' })
  })

  it.each([
    ['en', /GitHub and Google bring you back.*The email link opens the Overview/, 'Email address', 'Send sign-in link', /The link opens the Overview/],
    ['ru', /GitHub или Google вы вернётесь.*Ссылка из письма откроет обзор/, 'Адрес электронной почты', 'Отправить ссылку для входа', /Ссылка откроет обзор/],
    ['es', /GitHub o Google volverás.*El enlace del correo abre el resumen/, 'Dirección de correo electrónico', 'Enviar enlace de acceso', /El enlace abre el resumen/],
  ] as const)('keeps application consent requests out of the email request (%s)', async (locale, before, email, submit, after) => {
    setLanguage(locale)
    let body: unknown
    server.use(http.post('/signin/magic-link', async ({ request }) => {
      body = await request.json()
      return new HttpResponse(null, { status: 204 })
    }))
    const user = userEvent.setup()
    const returnUrl = '/connect/authorize?client_id=fixture&state=fixture'
    renderSignIn(`/signin?${new URLSearchParams({ returnUrl })}`)

    expect(await screen.findByText(before)).toBeInTheDocument()
    await user.type(screen.getByLabelText(email), 'test@example.com')
    await user.click(screen.getByRole('button', { name: submit }))
    expect(await screen.findByText(after)).toBeInTheDocument()
    expect(body).toEqual({ email: 'test@example.com' })
  })

  it.each([
    ['en', "This sign-in method isn't set up on this Hub. Use another one."],
    ['ru', 'Этот способ входа не настроен на этом хабе. Выберите другой.'],
    ['es', 'Este método de acceso no está configurado en este Hub. Usa otro.'],
  ] as const)('explains a provider the Hub has no credentials for (%s)', async (locale, message) => {
    setLanguage(locale)
    renderSignIn('/signin?error=provider_unavailable')
    expect(await screen.findByRole('alert')).toHaveTextContent(message)
  })

  it('says nothing about returning when the sign-in started at the Overview', async () => {
    renderSignIn('/signin?returnUrl=%2Fapp%2F')
    await screen.findByRole('link', { name: /continue with github/i })
    expect(screen.queryByText(/opens the Overview/)).toBeNull()
  })
})
