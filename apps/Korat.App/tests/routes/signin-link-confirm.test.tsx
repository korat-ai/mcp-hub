import { beforeEach, describe, expect, it } from 'vitest'
import { render, screen, waitFor } from '@testing-library/react'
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
    expect(await screen.findByRole('alert')).toHaveTextContent(/no longer valid/i)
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
