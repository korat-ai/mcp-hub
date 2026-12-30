import { beforeEach, describe, expect, it } from 'vitest'
import { act, render, screen, waitFor } from '@testing-library/react'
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
    ['/app/approve/r1', '/app/approve/r1'],
    ['/connect/authorize?client_id=app', '/connect/authorize?client_id=app'],
    [undefined, '/app/'],
  ])('linking legacy accounts loads the page the sign-in started at (%s)', async (returnUrl, expected) => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    let confirmed = 0
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json({ ...PENDING_PAYLOAD, returnUrl })),
      http.post('/api/auth/pending-link/confirm', ({ request }) => {
        expect(request.headers.get('X-Korat-Link-Prompt')).toBeNull()
        confirmed++
        return new HttpResponse(null, { status: 204 })
      }),
    )
    renderLinkConfirm()

    await user.click(await screen.findByRole('button', { name: /yes, link my accounts/i }))

    await waitFor(() => expect(loaded).toEqual([[expected]]))
    // Until the browser leaves, nothing can be sent twice.
    expect(screen.getByRole('button', { name: /linking/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /cancel/i })).toBeDisabled()
    expect(confirmed).toBe(1)
  })

  it.each([['/app/approve/r1'], [undefined]])('refusing goes back to sign-in and keeps the page (%s)', async returnUrl => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json({ ...PENDING_PAYLOAD, returnUrl })),
      http.post('/api/auth/pending-link/cancel', ({ request }) => {
        expect(request.headers.get('X-Korat-Link-Prompt')).toBeNull()
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const router = renderLinkConfirm()

    await user.click(await screen.findByRole('button', { name: /cancel/i }))

    await waitFor(() => expect(router.state.location.pathname).toBe('/signin'))
    expect(router.state.location.search).toEqual(returnUrl ? { returnUrl } : {})
    expect(loaded).toEqual([])
  })

  it('keeps the page when the step has expired', async () => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json({ ...PENDING_PAYLOAD, returnUrl: '/app/approve/r1' })),
      http.post('/api/auth/pending-link/confirm', () => HttpResponse.json({ error: 'expired' }, { status: 400 })),
    )
    const router = renderLinkConfirm()

    await user.click(await screen.findByRole('button', { name: /yes, link my accounts/i }))
    await user.click(await screen.findByRole('button', { name: /back to sign in/i }))

    await waitFor(() => expect(router.state.location.search).toEqual({ returnUrl: '/app/approve/r1' }))
    expect(loaded).toEqual([])
  })

  it.each(['confirm', 'cancel'] as const)('sends the displayed prompt once on successful %s', async action => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    const sent: (string | null)[] = []
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json(firstPrompt)),
      http.post(`/api/auth/pending-link/${action}`, ({ request }) => {
        sent.push(request.headers.get('X-Korat-Link-Prompt'))
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const router = renderLinkConfirm()
    const button = await screen.findByRole('button', { name: action === 'confirm' ? /yes, link my accounts/i : /cancel/i })
    await user.dblClick(button)
    if (action === 'confirm') {
      await waitFor(() => expect(loaded).toEqual([[firstPrompt.returnUrl]]))
      expect(screen.getByRole('button', { name: /linking/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /cancel/i })).toBeDisabled()
    } else {
      await waitFor(() => expect(router.state.location.pathname).toBe('/signin'))
      expect(router.state.location.search).toEqual({ returnUrl: firstPrompt.returnUrl })
      expect(loaded).toEqual([])
    }
    expect(sent).toEqual([firstPrompt.promptId])
  })

  it.each(['confirm', 'cancel'] as const)('reports a prompt replaced by another tab before %s', async action => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    let current = firstPrompt
    const sent: (string | null)[] = []
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json(current)),
      http.post(`/api/auth/pending-link/${action}`, ({ request }) => {
        const promptId = request.headers.get('X-Korat-Link-Prompt')
        sent.push(promptId)
        return promptId === current.promptId ? new HttpResponse(null, { status: 204 })
          : HttpResponse.json({ error: 'replaced' }, { status: 400 })
      }),
    )
    const router = renderLinkConfirm()
    expect(await screen.findByText(firstPrompt.email)).toBeVisible()
    current = replacement
    await user.click(screen.getByRole('button', { name: action === 'confirm' ? /yes, link my accounts/i : /cancel/i }))
    expect(await screen.findByRole('alert')).toHaveTextContent(/different request was opened/i)
    expect(screen.queryByText(firstPrompt.email)).toBeNull()
    expect(screen.queryByText(replacement.email)).toBeNull()
    expect(screen.queryByRole('button', { name: /yes, link my accounts/i })).toBeNull()
    expect(screen.queryByRole('button', { name: /cancel/i })).toBeNull()
    await user.click(screen.getByRole('button', { name: /back to sign in/i }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/signin'))
    expect(router.state.location.search).toEqual({})
    expect(loaded).toEqual([])
    expect(sent).toEqual([firstPrompt.promptId])
  })

  it('does not silently replace the displayed question after a background recheck', async () => {
    const query = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    let current = firstPrompt
    server.use(http.get('/api/auth/pending-link', () => HttpResponse.json(current)))
    render(<QueryClientProvider client={query}><RouterProvider router={makeLinkConfirmRouter()} /></QueryClientProvider>)
    expect(await screen.findByText(firstPrompt.email)).toBeVisible()

    current = replacement
    await act(async () => { await query.refetchQueries({ queryKey: ['pendingLink'] }) })
    expect(await screen.findByRole('alert')).toHaveTextContent(/different request was opened/i)
    expect(screen.queryByText(firstPrompt.email)).toBeNull()
    expect(screen.queryByText(replacement.email)).toBeNull()
    expect(screen.queryByRole('button', { name: /yes, link my accounts/i })).toBeNull()
    expect(screen.queryByRole('button', { name: /cancel/i })).toBeNull()

    current = firstPrompt
    await act(async () => { await query.refetchQueries({ queryKey: ['pendingLink'] }) })
    expect(screen.getByRole('alert')).toHaveTextContent(/different request was opened/i)
    expect(screen.queryByRole('button', { name: /yes, link my accounts/i })).toBeNull()
  })

  it.each([
    ['confirm', 400], ['cancel', 400], ['confirm', 204], ['cancel', 204],
  ] as const)('keeps an in-flight %s with status %d tied to its original question during a background recheck', async (action, status) => {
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
      expect(await screen.findByRole('alert')).toHaveTextContent(/different request was opened/i)
      expect(screen.queryByText(replacement.email)).toBeNull()
      expect(screen.queryByRole('button', { name: /yes, link my accounts/i })).toBeNull()
      expect(screen.queryByRole('button', { name: /cancel/i })).toBeNull()
      expect(screen.getByRole('button', { name: /back to sign in/i })).toBeDisabled()

      // Another successful read of the old payload cannot restore this view.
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
    const back = await screen.findByRole('button', { name: /back to sign in/i })
    await waitFor(() => expect(back).toBeEnabled())
    await user.click(back)
    await waitFor(() => expect(router.state.location.pathname).toBe('/signin'))
    expect(router.state.location.search).toEqual({})
    expect(loaded).toEqual([])
    expect(sent).toEqual([firstPrompt.promptId])
  })

  it('does not navigate a later page after confirmation finishes on an abandoned view', async () => {
    const user = userEvent.setup()
    const loaded = catchPageLoads()
    const query = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const router = makeLinkConfirmRouter()
    let finish!: () => void
    const response = new Promise<void>(resolve => { finish = resolve })
    const sent: (string | null)[] = []
    server.use(
      http.get('/api/auth/pending-link', () => HttpResponse.json(firstPrompt)),
      http.post('/api/auth/pending-link/confirm', async ({ request }) => {
        sent.push(request.headers.get('X-Korat-Link-Prompt'))
        await response
        return new HttpResponse(null, { status: 204 })
      }),
    )
    render(<QueryClientProvider client={query}><RouterProvider router={router} /></QueryClientProvider>)
    await user.click(await screen.findByRole('button', { name: /yes, link my accounts/i }))
    try {
      await waitFor(() => expect(sent).toEqual([firstPrompt.promptId]))
      await act(async () => { await router.navigate({ to: '/' }) })
      expect(await screen.findByText('home')).toBeVisible()
    } finally {
      finish()
    }
    await waitFor(() => expect(query.isMutating()).toBe(0))
    expect(router.state.location.pathname).toBe('/')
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
