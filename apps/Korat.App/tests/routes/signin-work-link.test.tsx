import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router'
import { act, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ThemeProvider } from '@/components/layout/ThemeProvider'
import { setLanguage } from '@/i18n'
import { routeTree } from '@/routeTree.gen'
import { server } from '../setup'
import { catchPageLoads } from '../test-utils'

const path = '/app/signin/link-confirm'
const pendingPath = '/api/auth/pending-link'
const attemptA = '16cb1b82c870420594c0a15bd4b93216'
const attemptB = '34236db09a0846758c2c308cf86ac340'
const attemptHeader = 'X-Korat-Link-Attempt'
const csrf = 'synthetic-work-link-csrf'
const returnUrl = '/connect/authorize?client_id=fixture&redirect_uri=https%3A%2F%2Fclient.test%2Fcallback%3Fq%3Da%252Bb&scope=openid+profile&state=a%2Bb%3D&scope=extra'
const identity = {
  provider: 'KoratSso',
  email: `${'synthetic'.repeat(14)}@example.test`,
  displayName: 'Dámaris Свет 世界',
}

function workPath(attempt = attemptA) {
  return `${path}#work=${attempt}`
}

function renderPage(initialEntry = workPath()) {
  const query = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const history = createMemoryHistory({ initialEntries: [initialEntry] })
  const router = createRouter({ routeTree, history, basepath: '/app' })
  const view = render(
    <ThemeProvider>
      <QueryClientProvider client={query}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  )
  return { user: userEvent.setup(), query, history, view }
}

function deferred() {
  let finish!: () => void
  const promise = new Promise<void>(resolve => { finish = resolve })
  return { promise, finish }
}

beforeEach(() => {
  setLanguage('en')
  document.cookie = `__Host-XSRF-TOKEN=${csrf}; path=/; Secure`
  server.use(
    http.get('/api/auth/me', () => new HttpResponse(null, { status: 401 })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get(pendingPath, () => HttpResponse.json(identity)),
    http.post(`${pendingPath}/confirm`, () => HttpResponse.json({ workReturnUrl: returnUrl })),
    http.post(`${pendingPath}/cancel`, () => new HttpResponse(null, { status: 204 })),
  )
})

afterEach(() => {
  act(() => setLanguage('auto'))
  document.cookie = '__Host-XSRF-TOKEN=; Max-Age=0; path=/; Secure'
  vi.unstubAllGlobals()
})

const labels = [
  { locale: 'en', provider: 'Work account (SSO)', confirm: 'Yes, link my accounts', cancel: 'Cancel', complete: 'Accounts linked', continue: 'Continue with your work account', hint: /Sign in with your work account again/ },
  { locale: 'ru', provider: 'Рабочая учётная запись (SSO)', confirm: 'Да, связать аккаунты', cancel: 'Отмена', complete: 'Аккаунты связаны', continue: 'Продолжить с рабочей учётной записью', hint: /Войдите с рабочей учётной записью ещё раз/ },
  { locale: 'es', provider: 'Cuenta de trabajo (SSO)', confirm: 'Sí, vincular mis cuentas', cancel: 'Cancelar', complete: 'Cuentas vinculadas', continue: 'Continuar con tu cuenta de trabajo', hint: /Vuelve a iniciar sesión con tu cuenta de trabajo/ },
] as const

describe('First work account link', () => {
  it.each(labels)('$locale waits for an explicit decision and offers the original nested URL via work sign-in', async language => {
    setLanguage(language.locale)
    const storageWrite = vi.fn()
    const storage = { getItem: vi.fn(() => null), setItem: storageWrite, removeItem: vi.fn() }
    vi.stubGlobal('localStorage', storage)
    vi.stubGlobal('sessionStorage', storage)
    const read = vi.fn<(request: Request) => void>()
    const confirm = vi.fn<(request: Request) => void>()
    const cancel = vi.fn()
    server.use(
      http.get(pendingPath, ({ request }) => { read(request); return HttpResponse.json(identity) }),
      http.post(`${pendingPath}/confirm`, ({ request }) => {
        confirm(request)
        return HttpResponse.json({ workReturnUrl: returnUrl })
      }),
      http.post(`${pendingPath}/cancel`, () => { cancel(); return new HttpResponse(null, { status: 204 }) }),
    )

    const { user, query, history } = renderPage()
    expect(await screen.findByText(language.provider)).toBeVisible()
    expect(screen.queryByText('KoratSso')).toBeNull()
    expect(screen.getByText(identity.email)).toBeVisible()
    expect(screen.getByRole('button', { name: language.cancel })).toBeEnabled()
    expect(screen.queryByRole('link', { name: language.continue })).toBeNull()
    expect(read).toHaveBeenCalledTimes(1)
    expect(read.mock.calls[0][0].headers.get(attemptHeader)).toBe(attemptA)
    expect(read.mock.calls[0][0].headers.get('X-Korat-Link-Prompt')).toBeNull()
    expect(read.mock.calls[0][0].headers.get('X-XSRF-TOKEN')).toBeNull()
    expect(confirm).not.toHaveBeenCalled()
    expect(cancel).not.toHaveBeenCalled()
    // The existing shell persists the theme when it mounts.
    storageWrite.mockClear()

    const confirmButton = screen.getByRole('button', { name: language.confirm })
    confirmButton.focus()
    await user.keyboard('{Enter}')
    const heading = await screen.findByRole('heading', { name: language.complete })
    expect(heading).toHaveFocus()
    expect(screen.getByText(language.hint)).toBeVisible()
    expect(screen.queryByText(identity.email)).toBeNull()
    expect(confirm).toHaveBeenCalledTimes(1)
    expect(confirm.mock.calls[0][0].headers.get(attemptHeader)).toBe(attemptA)
    expect(confirm.mock.calls[0][0].headers.get('X-Korat-Link-Prompt')).toBeNull()
    expect(confirm.mock.calls[0][0].headers.get('X-XSRF-TOKEN')).toBe(csrf)
    expect(history.location.href).toBe(workPath())
    expect(cancel).not.toHaveBeenCalled()

    const link = screen.getByRole('link', { name: language.continue })
    const target = new URL(link.getAttribute('href')!, window.location.origin)
    expect(target.pathname).toBe('/signin/korat')
    expect([...target.searchParams.entries()]).toEqual([['returnUrl', returnUrl]])
    expect(link).toHaveAttribute('referrerPolicy', 'no-referrer')
    await user.tab()
    expect(link).toHaveFocus()
    expect(read).toHaveBeenCalledTimes(1)
    expect(query.getQueryCache().findAll({ queryKey: ['pendingLink'] })).toHaveLength(0)
    expect(JSON.stringify(query.getQueryCache().getAll().map(q => q.state))).not.toContain(returnUrl)
    expect(JSON.stringify(query.getMutationCache().getAll().map(m => m.state))).not.toContain(returnUrl)
    expect(storageWrite).not.toHaveBeenCalled()
  })

  it.each(labels)('$locale cancels with the scoped header and returns to ordinary sign-in', async language => {
    setLanguage(language.locale)
    const cancel = vi.fn<(request: Request) => void>()
    const confirm = vi.fn()
    const options = vi.fn<(request: Request) => void>()
    server.use(
      http.post(`${pendingPath}/cancel`, ({ request }) => { cancel(request); return new HttpResponse(null, { status: 204 }) }),
      http.post(`${pendingPath}/confirm`, () => { confirm(); return HttpResponse.json({ workReturnUrl: returnUrl }) }),
      http.get('/api/auth/signin-options', ({ request }) => { options(request); return HttpResponse.json({ workSignIn: false }) }),
    )
    const { user, history } = renderPage()
    await user.click(await screen.findByRole('button', { name: language.cancel }))
    await waitFor(() => expect(history.location.pathname.replace(/\/$/, '')).toBe('/app/signin'))
    expect(history.location.hash).toBe('')
    expect(cancel).toHaveBeenCalledTimes(1)
    expect(cancel.mock.calls[0][0].headers.get(attemptHeader)).toBe(attemptA)
    expect(cancel.mock.calls[0][0].headers.get('X-Korat-Link-Prompt')).toBeNull()
    expect(cancel.mock.calls[0][0].headers.get('X-XSRF-TOKEN')).toBe(csrf)
    expect(confirm).not.toHaveBeenCalled()
    await waitFor(() => expect(options).toHaveBeenCalledTimes(1))
    expect(options.mock.calls[0][0].headers.get(attemptHeader)).toBeNull()
  })

  it.each(['work=', `work=${attemptA.toUpperCase()}`, 'work=00000000000000000000000000000000', `work=${attemptA}&other=1`, `work=%20${attemptA.slice(1)}`, 'unknown'])('recovers from invalid fragment #%s without a pending-link request', async fragment => {
    const read = vi.fn(() => HttpResponse.json(identity))
    server.use(http.get(pendingPath, read))
    renderPage(`${path}#${fragment}`)
    expect(await screen.findByRole('alert')).toHaveTextContent(/start the connection again/i)
    expect(screen.queryByText(identity.email)).toBeNull()
    expect(screen.queryByRole('button', { name: /yes, link/i })).toBeNull()
    expect(read).not.toHaveBeenCalled()
  })

  it.each([
    null, undefined, '', 42, 'https://elsewhere.test/connect/authorize?client_id=fixture',
    '//elsewhere.test/connect/authorize?client_id=fixture', '/connect/authorize', '/connect/authorize?',
    '/connect/authorize/other?x=1', '/connect/authorize?x=1#other',
  ])('asks to restart after a link with unusable continuation %s', async workReturnUrl => {
    server.use(http.post(`${pendingPath}/confirm`, () => HttpResponse.json({ workReturnUrl })))
    const { user, history } = renderPage()
    await user.click(await screen.findByRole('button', { name: 'Yes, link my accounts' }))
    expect(await screen.findByRole('heading', { name: 'Accounts linked' })).toBeVisible()
    expect(screen.getByText(/start the connection again/i)).toBeVisible()
    expect(screen.queryByRole('link', { name: /continue with your work account/i })).toBeNull()
    expect(history.location.href).toBe(workPath())
  })

  it.each([
    () => new HttpResponse(null, { status: 204 }),
    () => new HttpResponse('{', { headers: { 'Content-Type': 'application/json' } }),
  ])('asks to restart after a successful response without a readable continuation body', async response => {
    server.use(http.post(`${pendingPath}/confirm`, response))
    const { user, history } = renderPage()
    await user.click(await screen.findByRole('button', { name: 'Yes, link my accounts' }))
    expect(await screen.findByRole('heading', { name: 'Accounts linked' })).toBeVisible()
    expect(screen.getByText(/start the connection again/i)).toBeVisible()
    expect(screen.queryByRole('link', { name: /continue with your work account/i })).toBeNull()
    expect(history.location.href).toBe(workPath())
  })

  it('hides the account and shows recovery when the pending request belongs to a different tab', async () => {
    server.use(http.get(pendingPath, () => new HttpResponse(null, { status: 404 })))
    renderPage()
    expect(await screen.findByRole('alert')).toHaveTextContent(/start the connection again/i)
    expect(screen.queryByText(identity.email)).toBeNull()
    expect(screen.queryByRole('button', { name: /yes, link/i })).toBeNull()
  })

  it.each(['confirm', 'cancel'] as const)('recovers if another tab replaces the pending attempt before %s', async action => {
    server.use(http.post(`${pendingPath}/${action}`, () => HttpResponse.json({ error: 'expired' }, { status: 400 })))
    const { user, history } = renderPage()
    await user.click(await screen.findByRole('button', { name: action === 'confirm' ? 'Yes, link my accounts' : 'Cancel' }))
    expect(await screen.findByRole('alert')).toHaveTextContent(/start the connection again/i)
    expect(screen.getByRole('heading', { name: 'Nothing to confirm' })).toHaveFocus()
    expect(screen.queryByText(identity.email)).toBeNull()
    expect(screen.queryByRole('button', { name: 'Cancel' })).toBeNull()
    expect(history.location.href).toBe(workPath())
  })

  it.each(['confirm', 'cancel'] as const)('keeps both decisions usable after a transport or server error during %s', async action => {
    server.use(http.post(`${pendingPath}/${action}`, () => new HttpResponse(null, { status: 503 })))
    const { user } = renderPage()
    await user.click(await screen.findByRole('button', { name: action === 'confirm' ? 'Yes, link my accounts' : 'Cancel' }))
    expect(await screen.findByRole('alert')).toHaveTextContent(action === 'confirm' ? /couldn't link/ : /couldn't cancel/)
    expect(screen.getByRole('button', { name: 'Yes, link my accounts' })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Cancel' })).toBeEnabled()
    expect(screen.getByText(identity.email)).toBeVisible()
  })

  it.each(['confirm', 'cancel'] as const)('ignores an in-flight %s response after switching attempts', async action => {
    const firstResponse = deferred()
    const calls: (string | null)[] = []
    const secondEmail = 'other@example.test'
    server.use(
      http.get(pendingPath, ({ request }) => HttpResponse.json({
        ...identity, email: request.headers.get(attemptHeader) === attemptB ? secondEmail : identity.email,
      })),
      http.post(`${pendingPath}/${action}`, async ({ request }) => {
        calls.push(request.headers.get(attemptHeader))
        await firstResponse.promise
        return action === 'confirm' ? HttpResponse.json({ workReturnUrl: returnUrl }) : new HttpResponse(null, { status: 204 })
      }),
    )
    const { user, history, query } = renderPage()
    const confirm = await screen.findByRole('button', { name: 'Yes, link my accounts' })
    const cancel = screen.getByRole('button', { name: 'Cancel' })
    try {
      await user.click(action === 'confirm' ? confirm : cancel)
      await waitFor(() => expect(calls).toEqual([attemptA]))
      expect(confirm).toBeDisabled()
      expect(cancel).toBeDisabled()
      act(() => history.push(workPath(attemptB)))
      expect(await screen.findByText(secondEmail)).toBeVisible()
      expect(screen.queryByText(identity.email)).toBeNull()
    } finally {
      await act(async () => { firstResponse.finish() })
    }
    await waitFor(() => expect(query.isMutating()).toBe(0))
    expect(screen.getByText(secondEmail)).toBeVisible()
    expect(screen.getByRole('button', { name: 'Yes, link my accounts' })).toBeEnabled()
    expect(screen.queryByRole('link', { name: /continue with your work account/i })).toBeNull()
    expect(history.location.href).toBe(workPath(attemptB))
    expect(calls).toEqual([attemptA])
  })

  it.each(['confirm', 'cancel'] as const)('ignores a late ordinary %s after opening a work attempt', async action => {
    const loaded = catchPageLoads()
    const response = deferred()
    let ordinaryActionStarted = false
    server.use(
      http.get(pendingPath, ({ request }) => request.headers.has(attemptHeader)
        ? HttpResponse.json(identity)
        : HttpResponse.json({ provider: 'google', email: 'personal@example.test', displayName: null, returnUrl: '/app/grants' })),
      http.post(`${pendingPath}/${action}`, async () => {
        ordinaryActionStarted = true
        await response.promise
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const { user, query, history } = renderPage(path)
    try {
      await user.click(await screen.findByRole('button', { name: action === 'confirm' ? 'Yes, link my accounts' : 'Cancel' }))
      await waitFor(() => expect(ordinaryActionStarted).toBe(true))
      act(() => history.push(workPath()))
      expect(await screen.findByText(identity.email)).toBeVisible()
    } finally {
      await act(async () => { response.finish() })
    }
    await waitFor(() => expect(query.isMutating()).toBe(0))
    expect(loaded).toEqual([])
    expect(history.location.href).toBe(workPath())
    expect(screen.getByRole('button', { name: 'Yes, link my accounts' })).toBeEnabled()
  })

  it('drops the completed continuation after switching and returning to the original attempt', async () => {
    let originalAvailable = true
    server.use(http.get(pendingPath, ({ request }) => request.headers.get(attemptHeader) === attemptA && !originalAvailable
      ? new HttpResponse(null, { status: 404 })
      : HttpResponse.json(identity)))
    const { user, history } = renderPage()
    await user.click(await screen.findByRole('button', { name: 'Yes, link my accounts' }))
    expect(await screen.findByRole('link', { name: /continue with your work account/i })).toBeVisible()
    originalAvailable = false
    act(() => history.push(workPath(attemptB)))
    expect(await screen.findByRole('button', { name: 'Yes, link my accounts' })).toBeEnabled()
    expect(screen.queryByRole('link', { name: /continue with your work account/i })).toBeNull()
    act(() => history.back())
    expect(await screen.findByRole('alert')).toHaveTextContent(/start the connection again/i)
    expect(screen.queryByRole('link', { name: /continue with your work account/i })).toBeNull()
    expect(screen.queryByText(identity.email)).toBeNull()
  })

  it('drops a completed continuation even if the history round trip is batched into one render', async () => {
    let available = true
    server.use(http.get(pendingPath, () => available ? HttpResponse.json(identity) : new HttpResponse(null, { status: 404 })))
    const { user, history } = renderPage()
    await user.click(await screen.findByRole('button', { name: 'Yes, link my accounts' }))
    expect(await screen.findByRole('link', { name: /continue with your work account/i })).toBeVisible()
    available = false
    await act(async () => {
      history.push(workPath(attemptB))
      history.back()
    })
    expect(await screen.findByRole('alert')).toHaveTextContent(/start the connection again/i)
    expect(screen.queryByRole('link', { name: /continue with your work account/i })).toBeNull()
  })

  it('discards a late confirmation when leaving the route and reloads the pending state on re-entry', async () => {
    const response = deferred()
    let available = true
    let confirming = false
    server.use(
      http.get(pendingPath, () => available ? HttpResponse.json(identity) : new HttpResponse(null, { status: 404 })),
      http.post(`${pendingPath}/confirm`, async () => {
        confirming = true
        await response.promise
        return HttpResponse.json({ workReturnUrl: returnUrl })
      }),
    )
    const { user, query, history } = renderPage()
    try {
      await user.click(await screen.findByRole('button', { name: 'Yes, link my accounts' }))
      await waitFor(() => expect(confirming).toBe(true))
      act(() => history.push('/app/signin'))
      expect(await screen.findByRole('heading', { name: 'Sign in to Korat' })).toBeVisible()
      available = false
    } finally {
      await act(async () => { response.finish() })
    }
    await waitFor(() => expect(query.isMutating()).toBe(0))
    act(() => history.push(workPath()))
    expect(await screen.findByRole('alert')).toHaveTextContent(/start the connection again/i)
    expect(screen.queryByRole('link', { name: /continue with your work account/i })).toBeNull()
    expect(screen.queryByText(identity.email)).toBeNull()
  })

  it('hides an old account if a same-attempt recheck reports expiry', async () => {
    let available = true
    server.use(http.get(pendingPath, () => available ? HttpResponse.json(identity) : new HttpResponse(null, { status: 404 })))
    const { query } = renderPage()
    expect(await screen.findByText(identity.email)).toBeVisible()
    available = false
    await act(async () => { await query.refetchQueries({ queryKey: ['pendingLink'] }) })
    expect(await screen.findByRole('alert')).toHaveTextContent(/start the connection again/i)
    expect(screen.queryByText(identity.email)).toBeNull()
    expect(screen.queryByRole('button', { name: 'Yes, link my accounts' })).toBeNull()
  })

  it('drops a late read and does not display old account metadata during a new attempt', async () => {
    const slowRead = deferred()
    let readStarted = false
    server.use(http.get(pendingPath, async ({ request }) => {
      if (request.headers.get(attemptHeader) === attemptA) {
        readStarted = true
        await slowRead.promise
        return HttpResponse.json(identity)
      }
      return HttpResponse.json({ ...identity, email: 'later@example.test' })
    }))
    const { history, query } = renderPage()
    try {
      await waitFor(() => expect(readStarted).toBe(true))
      act(() => history.push(workPath(attemptB)))
      expect(await screen.findByText('later@example.test')).toBeVisible()
    } finally {
      await act(async () => { slowRead.finish() })
    }
    await waitFor(() => expect(query.isFetching()).toBe(0))
    expect(screen.queryByText(identity.email)).toBeNull()
    expect(screen.getByText('later@example.test')).toBeVisible()
  })

  it.each(['confirm', 'cancel'] as const)('uses the ordinary %s return and excludes the attempt header', async action => {
    const loaded = catchPageLoads()
    const read = vi.fn<(request: Request) => void>()
    const post = vi.fn<(request: Request) => void>()
    server.use(
      http.get(pendingPath, ({ request }) => { read(request); return HttpResponse.json(identity) }),
      http.post(`${pendingPath}/${action}`, ({ request }) => { post(request); return new HttpResponse(null, { status: 204 }) }),
    )
    const { user, history } = renderPage(path)
    await user.click(await screen.findByRole('button', { name: action === 'confirm' ? 'Yes, link my accounts' : 'Cancel' }))
    if (action === 'confirm') {
      await waitFor(() => expect(loaded).toEqual([['/app/']]))
      expect(history.location.pathname).toBe(path)
    } else {
      await waitFor(() => expect(history.location.pathname.replace(/\/$/, '')).toBe('/app/signin'))
      expect(loaded).toEqual([])
    }
    expect(read.mock.calls[0][0].headers.get(attemptHeader)).toBeNull()
    expect(post.mock.calls[0][0].headers.get(attemptHeader)).toBeNull()
    expect(post.mock.calls[0][0].headers.get('X-XSRF-TOKEN')).toBe(csrf)
  })
})
