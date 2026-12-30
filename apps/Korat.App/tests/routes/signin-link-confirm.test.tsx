import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router'
import { server } from '../setup'
import { catchPageLoads, withQueryClient } from '../test-utils'
import { LinkConfirmPage } from '@/routes/signin.link-confirm'
import { setLanguage } from '@/i18n'

// ---------------------------------------------------------------------------
// Minimal router harness
// ---------------------------------------------------------------------------

function makeLinkConfirmRouter(initialUrl = '/signin/link-confirm') {
  const rootRoute = createRootRoute()
  const route = createRoute({
    getParentRoute: () => rootRoute,
    path: '/signin/link-confirm',
    component: LinkConfirmPage,
  })
  const home = createRoute({
    getParentRoute: () => rootRoute,
    path: '/',
    component: () => <div>home</div>,
  })
  const signin = createRoute({
    getParentRoute: () => rootRoute,
    path: '/signin',
    validateSearch: (search: Record<string, unknown>) => ({
      returnUrl: typeof search.returnUrl === 'string' ? search.returnUrl : undefined,
    }),
    component: () => <div>signin</div>,
  })
  return createRouter({
    routeTree: rootRoute.addChildren([route, home, signin]),
    history: createMemoryHistory({ initialEntries: [initialUrl] }),
  })
}

function renderLinkConfirm(initialUrl = '/signin/link-confirm') {
  const router = makeLinkConfirmRouter(initialUrl)
  render(withQueryClient(<RouterProvider router={router} />))
  return router
}

// ---------------------------------------------------------------------------
// MSW handlers (added on top of setup.ts defaults, reset after each test)
// ---------------------------------------------------------------------------

const PENDING_PAYLOAD = {
  provider: 'google',
  email: 'alice@example.com',
  displayName: 'Alice Example',
}
const firstPrompt = { ...PENDING_PAYLOAD, promptId: '1a2b3c4d5e6f7890abcdef1234567890', returnUrl: '/app/approve/r1' }
const replacement = { ...PENDING_PAYLOAD, promptId: '2b3c4d5e6f7890abcdef12345678901a', email: 'later@example.test', returnUrl: '/app/grants' }

beforeEach(() => {
  server.use(
    http.get('/api/auth/pending-link', () => HttpResponse.json(PENDING_PAYLOAD)),
    http.post('/api/auth/pending-link/confirm', () => new HttpResponse(null, { status: 204 })),
    http.post('/api/auth/pending-link/cancel', () => new HttpResponse(null, { status: 204 })),
  )
})
afterEach(() => act(() => setLanguage('auto')))

// ---------------------------------------------------------------------------
// Tests
// ---------------------------------------------------------------------------

describe('LinkConfirmPage', () => {
  it('renders pending-link metadata when GET returns payload', async () => {
    renderLinkConfirm()

    expect(await screen.findByRole('heading', { name: /link your accounts/i })).toBeInTheDocument()
    expect(await screen.findByText('google')).toBeInTheDocument()
    expect(await screen.findByText('alice@example.com')).toBeInTheDocument()
    expect(await screen.findByText('Alice Example')).toBeInTheDocument()

    expect(screen.getByRole('button', { name: /yes, link my accounts/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /cancel/i })).toBeInTheDocument()
  })

  it.each([
    ['google', '/app/approve/r1', '/app/approve/r1'],
    ['github', '/connect/authorize?client_id=fixture', '/connect/authorize?client_id=fixture'],
    ['MagicLink', '/app/account/sharing', '/app/account/sharing'],
    ['google', undefined, '/app/'],
    ['KoratSso', undefined, '/app/'],
  ])('links %s and loads the original page (%s)', async (provider, returnUrl, expected) => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    const promptId = 'fixture-prompt-a'
    let confirmed = 0
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json({ ...PENDING_PAYLOAD, provider, returnUrl, promptId })),
      http.post('/api/auth/pending-link/confirm', ({ request }) => {
        expect(request.headers.get('X-Korat-Link-Prompt')).toBe(promptId)
        expect(request.headers.get('X-Korat-Link-Attempt')).toBeNull()
        confirmed++
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const router = renderLinkConfirm()
    await user.click(await screen.findByRole('button', { name: /yes, link my accounts/i }))
    await waitFor(() => expect(loaded).toEqual([[expected]]))
    expect(screen.getByRole('button', { name: /linking/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /cancel/i })).toBeDisabled()
    expect(confirmed).toBe(1)
    expect(router.state.location.pathname).toBe('/signin/link-confirm')
  })

  it.each(['/app/approve/r1', '/connect/authorize?client_id=fixture', undefined])('preserves the original page when declining a link (%s)', async returnUrl => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    const promptId = 'fixture-prompt-a'
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json({ ...PENDING_PAYLOAD, returnUrl, promptId })),
      http.post('/api/auth/pending-link/cancel', ({ request }) => {
        expect(request.headers.get('X-Korat-Link-Prompt')).toBe(promptId)
        expect(request.headers.get('X-Korat-Link-Attempt')).toBeNull()
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const router = renderLinkConfirm()

    await user.click(await screen.findByRole('button', { name: /cancel/i }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/signin'))
    expect(router.state.location.search.returnUrl).toBe(returnUrl)
    expect(loaded).toEqual([])
  })

  it('keeps the original page when confirmation expires', async () => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json({ ...PENDING_PAYLOAD, returnUrl: '/app/approve/r1' })),
      http.post('/api/auth/pending-link/confirm', () => HttpResponse.json({ error: 'expired' }, { status: 400 })),
    )
    const router = renderLinkConfirm()

    await user.click(await screen.findByRole('button', { name: /yes, link my accounts/i }))
    await user.click(await screen.findByRole('button', { name: /back to sign in/i }))
    await waitFor(() => expect(router.state.location.search.returnUrl).toBe('/app/approve/r1'))
    expect(loaded).toEqual([])
  })

  it.each([
    ['confirm', 'expired'],
    ['cancel', 'expired'],
    ['confirm', 'no-pending-link'],
    ['cancel', 'no-pending-link'],
  ] as const)('preserves the original page when ordinary %s returns %s for an unchanged prompt', async (action, error) => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    const promptId = '16cb1b82c870420594c0a15bd4b93216'
    const returnUrl = '/app/approve/r1'
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json({ ...PENDING_PAYLOAD, promptId, returnUrl })),
      http.post(`/api/auth/pending-link/${action}`, ({ request }) => {
        expect(request.headers.get('X-Korat-Link-Prompt')).toBe(promptId)
        return HttpResponse.json({ error }, { status: 400 })
      }),
    )
    const router = renderLinkConfirm()

    await user.click(await screen.findByRole('button', { name: action === 'confirm' ? /yes, link my accounts/i : /cancel/i }))
    expect(await screen.findByRole('alert')).toHaveTextContent(/no longer valid/i)
    expect(router.state.location.pathname).toBe('/signin/link-confirm')
    expect(loaded).toEqual([])
    expect(screen.queryByRole('button', { name: /yes, link my accounts/i })).toBeNull()
    expect(screen.queryByRole('button', { name: /cancel/i })).toBeNull()
    await user.click(screen.getByRole('button', { name: /back to sign in/i }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/signin'))
    expect(router.state.location.search.returnUrl).toBe(returnUrl)
    expect(router.history.location.href).not.toContain(promptId)
    expect(loaded).toEqual([])
  })

  it.each(['confirm', 'cancel'] as const)('rejects the displayed ordinary prompt after a second tab replaces it (%s)', async action => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    const firstPrompt = { ...PENDING_PAYLOAD, promptId: 'fixture-prompt-a', returnUrl: '/app/approve/r1' }
    const replacement = { ...PENDING_PAYLOAD, promptId: 'fixture-prompt-b', email: 'later@example.test', returnUrl: '/app/grants' }
    let currentPrompt = firstPrompt
    const sent: (string | null)[] = []
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json(currentPrompt)),
      http.post(`/api/auth/pending-link/${action}`, ({ request }) => {
        const promptId = request.headers.get('X-Korat-Link-Prompt')
        sent.push(promptId)
        return promptId === currentPrompt.promptId
          ? new HttpResponse(null, { status: 204 })
          : HttpResponse.json({ error: 'replaced' }, { status: 400 })
      }),
    )
    const router = renderLinkConfirm()
    expect(await screen.findByText(firstPrompt.email)).toBeVisible()

    currentPrompt = replacement
    await user.click(screen.getByRole('button', { name: action === 'confirm' ? /yes, link my accounts/i : /cancel/i }))
    expect(await screen.findByRole('alert')).toHaveTextContent(/different request was opened/i)
    expect(sent).toEqual([firstPrompt.promptId])
    expect(screen.queryByText(firstPrompt.email)).toBeNull()
    expect(screen.queryByText(replacement.email)).toBeNull()
    expect(screen.queryByRole('button', { name: /yes, link my accounts/i })).toBeNull()
    expect(screen.queryByRole('button', { name: /cancel/i })).toBeNull()
    expect(router.state.location.pathname).toBe('/signin/link-confirm')
    expect(loaded).toEqual([])
    await user.click(screen.getByRole('button', { name: /back to sign in/i }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/signin'))
    expect(router.state.location.search.returnUrl).toBeUndefined()
    expect(router.history.location.href).not.toContain(firstPrompt.promptId)
    expect(router.history.location.href).not.toContain(replacement.promptId)
    expect(sent).toEqual([firstPrompt.promptId])
  })

  it.each([
    ['en', 'A different request was opened. Please sign in again.'],
    ['ru', 'Был открыт другой запрос на привязку аккаунтов. Войдите снова.'],
    ['es', 'Se abrió otra solicitud para vincular cuentas. Vuelve a iniciar sesión.'],
  ] as const)('keeps a replaced ordinary question closed in %s even if the old payload reappears', async (locale, message) => {
    setLanguage(locale)
    const query = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    let current = firstPrompt
    server.use(http.get('/api/auth/pending-link', () => HttpResponse.json(current)))
    render(<QueryClientProvider client={query}><RouterProvider router={makeLinkConfirmRouter()} /></QueryClientProvider>)
    expect(await screen.findByText(firstPrompt.email)).toBeVisible()

    current = replacement
    await act(async () => { await query.refetchQueries({ queryKey: ['pendingLink'] }) })
    expect(await screen.findByRole('alert', {}, { timeout: 1000 })).toHaveTextContent(message)
    expect(screen.queryByText(firstPrompt.email)).toBeNull()
    expect(screen.queryByText(replacement.email)).toBeNull()
    expect(screen.getAllByRole('button')).toHaveLength(1)

    current = firstPrompt
    await act(async () => { await query.refetchQueries({ queryKey: ['pendingLink'] }) })
    expect(screen.getByRole('alert')).toHaveTextContent(message)
    expect(screen.queryByText(firstPrompt.email)).toBeNull()
    expect(screen.getAllByRole('button')).toHaveLength(1)
  })

  it.each([undefined, firstPrompt.promptId])('does not replace identity metadata on a recheck with the same prompt ID (%s)', async promptId => {
    const user = userEvent.setup()
    const router = makeLinkConfirmRouter()
    const query = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    let current = { ...firstPrompt, promptId }
    server.use(http.get('/api/auth/pending-link', () => HttpResponse.json(current)))
    render(<QueryClientProvider client={query}><RouterProvider router={router} /></QueryClientProvider>)
    expect(await screen.findByText(firstPrompt.email)).toBeVisible()
    current = { ...current, email: replacement.email }
    await act(async () => { await query.refetchQueries({ queryKey: ['pendingLink'] }) })
    expect(await screen.findByRole('alert')).toHaveTextContent(/different request was opened/i)
    expect(screen.queryByText(replacement.email)).toBeNull()
    expect(screen.queryByRole('button', { name: /yes, link my accounts/i })).toBeNull()
    await user.click(screen.getByRole('button', { name: /back to sign in/i }))
    await waitFor(() => expect(router.history.location.pathname).toBe('/signin'))
    expect(router.state.location.search.returnUrl).toBeUndefined()
  })

  it.each([
    ['confirm', 400], ['cancel', 400], ['confirm', 204], ['cancel', 204],
  ] as const)('keeps ordinary %s with status %d on the replaced question until the user restarts', async (action, status) => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    const query = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const router = makeLinkConfirmRouter()
    let current = firstPrompt
    let finish!: () => void
    const response = new Promise<void>(resolve => { finish = resolve })
    const sent: (string | null)[] = []
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json(current)),
      http.post(`/api/auth/pending-link/${action}`, async ({ request }) => {
        sent.push(request.headers.get('X-Korat-Link-Prompt'))
        await response
        return status === 204 ? new HttpResponse(null, { status }) : HttpResponse.json({ error: 'replaced' }, { status })
      }),
    )
    render(<QueryClientProvider client={query}><RouterProvider router={router} /></QueryClientProvider>)
    await user.click(await screen.findByRole('button', { name: action === 'confirm' ? /yes, link my accounts/i : /cancel/i }))
    try {
      await waitFor(() => expect(sent).toEqual([firstPrompt.promptId]))
      current = replacement
      await act(async () => { await query.refetchQueries({ queryKey: ['pendingLink'] }) })
      expect(await screen.findByRole('alert', {}, { timeout: 1000 })).toHaveTextContent(/different request was opened/i)
      expect(screen.queryByText(replacement.email)).toBeNull()
      expect(screen.queryByRole('button', { name: /yes, link my accounts/i })).toBeNull()
      expect(screen.queryByRole('button', { name: /cancel/i })).toBeNull()
      expect(screen.getByRole('button', { name: /back to sign in/i })).toBeDisabled()

      current = firstPrompt
      await act(async () => { await query.refetchQueries({ queryKey: ['pendingLink'] }) })
      expect(screen.getByRole('alert')).toHaveTextContent(/different request was opened/i)
    } finally {
      finish()
    }
    await waitFor(() => expect(query.isMutating()).toBe(0))
    expect(loaded).toEqual([])
    expect(router.history.location.pathname).toBe('/signin/link-confirm')
    expect(screen.getByRole('alert')).toHaveTextContent('A different request was opened. Please sign in again.')
    const back = screen.getByRole('button', { name: /back to sign in/i })
    await waitFor(() => expect(back).toBeEnabled())
    await user.click(back)
    await waitFor(() => expect(router.state.location.pathname).toBe('/signin'))
    expect(router.state.location.search.returnUrl).toBeUndefined()
    expect(loaded).toEqual([])
    expect(sent).toEqual([firstPrompt.promptId])
  })

  it.each(['confirm', 'cancel'] as const)('sends only an ordinary %s even if both decisions are activated rapidly', async action => {
    const loaded = catchPageLoads()
    const query = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    let finish!: () => void
    const response = new Promise<void>(resolve => { finish = resolve })
    const sent: [string, string | null][] = []
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json(firstPrompt)),
      http.post('/api/auth/pending-link/:decision', async ({ request, params }) => {
        sent.push([String(params.decision), request.headers.get('X-Korat-Link-Prompt')])
        await response
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const router = makeLinkConfirmRouter()
    render(<QueryClientProvider client={query}><RouterProvider router={router} /></QueryClientProvider>)
    const confirm = await screen.findByRole('button', { name: /yes, link my accounts/i })
    const cancel = screen.getByRole('button', { name: /cancel/i })
    const first = action === 'confirm' ? confirm : cancel
    const second = action === 'confirm' ? cancel : confirm
    try {
      act(() => {
        fireEvent.click(first)
        fireEvent.click(first)
        fireEvent.click(second)
      })
      await waitFor(() => expect(sent).not.toHaveLength(0))
    } finally {
      finish()
    }
    await waitFor(() => expect(query.isMutating()).toBe(0))
    if (action === 'confirm') await waitFor(() => expect(loaded).toEqual([[firstPrompt.returnUrl]]))
    else {
      await waitFor(() => expect(router.state.location.search.returnUrl).toBe(firstPrompt.returnUrl))
      expect(loaded).toEqual([])
    }
    expect(sent).toEqual([[action, firstPrompt.promptId]])
  })

  it.each(['confirm', 'cancel'] as const)('does not navigate a later page after ordinary %s finishes on an abandoned view', async action => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    const query = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const router = makeLinkConfirmRouter()
    let finish!: () => void
    const response = new Promise<void>(resolve => { finish = resolve })
    const sent: (string | null)[] = []
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json(firstPrompt)),
      http.post(`/api/auth/pending-link/${action}`, async ({ request }) => {
        sent.push(request.headers.get('X-Korat-Link-Prompt'))
        await response
        return new HttpResponse(null, { status: 204 })
      }),
    )
    render(<QueryClientProvider client={query}><RouterProvider router={router} /></QueryClientProvider>)
    await user.click(await screen.findByRole('button', { name: action === 'confirm' ? /yes, link my accounts/i : /cancel/i }))
    try {
      await waitFor(() => expect(sent).toEqual([firstPrompt.promptId]))
      await act(async () => { await router.navigate({ to: '/' }) })
      expect(await screen.findByText('home')).toBeVisible()
    } finally {
      finish()
    }
    await waitFor(() => expect(query.isMutating()).toBe(0))
    expect(router.state.location.pathname).toBe('/')
    expect(router.history.location.href).toBe('/')
    expect(screen.getByText('home')).toBeVisible()
    expect(loaded).toEqual([])
    expect(sent).toEqual([firstPrompt.promptId])
  })

  it('shows error alert when confirm POST returns 400', async () => {
    const user = userEvent.setup()
    server.use(
      http.post('/api/auth/pending-link/confirm', () => new HttpResponse(null, { status: 400 })),
    )
    renderLinkConfirm()

    const confirmBtn = await screen.findByRole('button', { name: /yes, link my accounts/i })
    await user.click(confirmBtn)

    await waitFor(() =>
      expect(screen.getByRole('alert')).toHaveTextContent(/couldn't link/i),
    )
  })

  it('shows fallback UI when GET /api/auth/pending-link returns 404', async () => {
    server.use(
      http.get('/api/auth/pending-link', () => new HttpResponse(null, { status: 404 })),
    )

    renderLinkConfirm()

    expect(await screen.findByText(/nothing to confirm/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /back to sign in/i })).toBeInTheDocument()
  })
})
