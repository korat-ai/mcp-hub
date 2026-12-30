import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { catchPageLoads } from '../test-utils';
import { setLanguage } from '@/i18n';
import { routeTree } from '@/routeTree.gen';
import { server } from '../setup';

const email = 'qa+exact@example.test';
const enteredLater = 'another@example.test';
const displayName = 'Dámaris Свет 世界';
const pendingPath = '/api/auth/pending-link';
const signInPath = '/app/signin?returnUrl=%2Fapp%2Fcatalog&error=google';
const linkPath = '/app/signin/link-confirm';
const signinOptionsPath = '/api/auth/signin-options';
const workReturnUrl = '/connect/authorize?client_id=example&redirect_uri=https%3A%2F%2Fclient.test%2Fcallback%3Fx%3Da%252Bb&scope=openid+profile&state=a%2Bb%3D&scope=profile';
const workSignInPath = `/app/signin?${new URLSearchParams({ returnUrl: workReturnUrl })}`;

function renderSignIn(initialEntry: string = signInPath) {
  const defaultMutationError = vi.fn();
  const query = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { onError: defaultMutationError } },
  });
  const history = createMemoryHistory({ initialEntries: [initialEntry] });
  const router = createRouter({ routeTree, basepath: '/app', history });
  render(
    <ThemeProvider>
      <QueryClientProvider client={query}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
  return { user: userEvent.setup(), history, defaultMutationError, query };
}

beforeEach(() => {
  server.use(
    http.get('/api/auth/me', () => new HttpResponse(null, { status: 401 })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
  );
});
afterEach(() => act(() => setLanguage('auto')));

it.each([404, 503, 'paused'] as const)('hides a previously loaded identity after a %s link check', async status => {
  setLanguage('en');
  let available = true;
  server.use(http.get(pendingPath, () => available || status === 'paused'
    ? HttpResponse.json({ provider: 'google', email, displayName }) : new HttpResponse(null, { status })));
  const { query, user } = renderSignIn(linkPath);
  expect(await screen.findByText(email)).toBeVisible();
  try {
    available = false;
    if (status === 'paused') act(() => onlineManager.setOnline(false));
    await act(async () => { await query.refetchQueries({ queryKey: ['pendingLink'] }); });
    act(() => setLanguage('es'));
    expect(await screen.findByRole('heading', {
      name: status === 404 ? 'No hay nada que confirmar' : 'No se pudo cargar la solicitud',
    })).toBeVisible();
    expect(screen.queryByText(email)).toBeNull();
    expect(screen.queryByText(displayName)).toBeNull();
    expect(screen.queryByRole('button', { name: 'Sí, vincular mis cuentas' })).toBeNull();
    if (status === 503) {
      available = true;
      await user.click(screen.getByRole('button', { name: 'Intentar de nuevo' }));
      expect(await screen.findByText(email)).toBeVisible();
    }
  } finally {
    act(() => onlineManager.setOnline(true));
  }
});

const labels = [
  {
    locale: 'en',
    signIn: 'Sign in to Korat',
    provider: 'Continue with GitHub',
    workSignIn: 'Sign in with a work account',
    providerError: "Google sign-in didn't complete. Please try again.",
    unverified: /We couldn't find a verified email/,
    email: 'Email address',
    invalid: 'Enter a valid email address.',
    submit: 'Send sign-in link',
    sending: 'Sending...',
    checkEmail: 'Check your email',
    duration: '1 hour',
    sendError: 'Something went wrong sending your link. Please try again.',
    linkTitle: 'Link your accounts',
    emailProvider: 'Email',
    confirm: 'Yes, link my accounts',
    cancel: 'Cancel',
    expired: 'This account link request is no longer valid. Please sign in again.',
    cancelError: "We couldn't cancel the request. Please try again.",
    back: 'Back to sign in',
  },
  {
    locale: 'ru',
    signIn: 'Вход в Korat',
    provider: 'Продолжить через GitHub',
    workSignIn: 'Войти с рабочей учётной записью',
    providerError: 'Не удалось войти через Google. Попробуйте ещё раз.',
    unverified: /Не удалось получить подтверждённый адрес/,
    email: 'Адрес электронной почты',
    invalid: 'Введите адрес электронной почты в правильном формате.',
    submit: 'Отправить ссылку для входа',
    sending: 'Отправляем…',
    checkEmail: 'Проверьте почту',
    duration: '1 час',
    sendError: 'Не удалось отправить ссылку. Попробуйте ещё раз.',
    linkTitle: 'Свяжите свои аккаунты',
    emailProvider: 'Электронная почта',
    confirm: 'Да, связать аккаунты',
    cancel: 'Отмена',
    expired: 'Запрос на привязку аккаунтов больше не действует. Войдите снова.',
    cancelError: 'Не удалось отменить запрос. Попробуйте ещё раз.',
    back: 'Вернуться ко входу',
  },
  {
    locale: 'es',
    signIn: 'Inicia sesión en Korat',
    provider: 'Continuar con GitHub',
    workSignIn: 'Iniciar sesión con una cuenta de trabajo',
    providerError: 'No se completó el inicio de sesión con Google. Inténtalo de nuevo.',
    unverified: /No encontramos un correo verificado/,
    email: 'Dirección de correo electrónico',
    invalid: 'Escribe una dirección de correo electrónico válida.',
    submit: 'Enviar enlace de acceso',
    sending: 'Enviando…',
    checkEmail: 'Revisa tu correo',
    duration: '1 hora',
    sendError: 'No se pudo enviar el enlace. Inténtalo de nuevo.',
    linkTitle: 'Vincula tus cuentas',
    emailProvider: 'Correo electrónico',
    confirm: 'Sí, vincular mis cuentas',
    cancel: 'Cancelar',
    expired: 'Esta solicitud para vincular cuentas ya no es válida. Vuelve a iniciar sesión.',
    cancelError: 'No se pudo cancelar la solicitud. Inténtalo de nuevo.',
    back: 'Volver al inicio de sesión',
  },
] as const;

describe('Sign-in in English, Russian and Spanish', () => {
  it.each(labels)('$locale offers work sign-in and preserves the nested authorization URL', async ({ locale, provider, workSignIn }) => {
    setLanguage(locale);
    const optionsRequest = vi.fn<(request: Request) => void>();
    server.use(http.get(signinOptionsPath, ({ request }) => {
      optionsRequest(request);
      return HttpResponse.json({ workSignIn: true });
    }));
    const { history, user } = renderSignIn(workSignInPath);

    const link = await screen.findByRole('link', { name: workSignIn });
    const target = new URL(link.getAttribute('href')!, window.location.origin);
    expect(target.pathname).toBe('/signin/korat');
    expect([...target.searchParams.entries()]).toEqual([['returnUrl', workReturnUrl]]);
    expect(history.location.href).toBe(workSignInPath);
    expect(optionsRequest).toHaveBeenCalledTimes(1);
    const [[request]] = optionsRequest.mock.calls;
    expect(request.url).toBe(`${window.location.origin}${signinOptionsPath}`);
    expect(request.credentials).toBe('same-origin');
    expect(request.cache).toBe('no-store');
    expect(request.redirect).toBe('error');
    expect(request.referrerPolicy).toBe('no-referrer');

    screen.getByRole('link', { name: provider }).focus();
    await user.tab();
    await user.tab();
    expect(link).toHaveFocus();
    const activate = vi.fn((event: Event) => event.preventDefault());
    link.addEventListener('click', activate, { once: true });
    await user.keyboard('{Enter}');
    expect(activate).toHaveBeenCalledTimes(1);
    expect(history.location.href).toBe(workSignInPath);
  });

  it.each(labels)('$locale preserves callback and email payload and localizes validity and errors', async ({
    locale, signIn, provider, providerError, email: emailLabel, invalid, submit, sending, checkEmail, duration, sendError,
  }) => {
    setLanguage(locale);
    const emails: unknown[] = [];
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => { finish = resolve; });
    server.use(http.post('/signin/magic-link', async ({ request }) => {
      emails.push(await request.json());
      if (emails.length === 1) return new HttpResponse('private sign-in failure detail', { status: 503 });
      await pending;
      return new HttpResponse(null, { status: 204 });
    }));
    const { user, history, defaultMutationError } = renderSignIn();
    expect(await screen.findByRole('heading', { name: signIn })).toBeVisible();
    expect(screen.getByRole('link', { name: provider })).toHaveAttribute('href', '/signin/github?returnUrl=%2Fapp%2Fcatalog');
    expect(screen.getByText(providerError)).toBeVisible();

    const field = screen.getByRole('textbox', { name: emailLabel });
    await user.type(field, 'invalid');
    await user.click(screen.getByRole('button', { name: submit }));
    expect(await screen.findByText(invalid)).toBeVisible();
    expect(emails).toHaveLength(0);

    await user.clear(field);
    await user.type(field, email);
    await user.click(screen.getByRole('button', { name: submit }));
    expect(await screen.findByText(sendError)).toBeVisible();
    expect(screen.queryByText('private sign-in failure detail')).toBeNull();
    expect(defaultMutationError).not.toHaveBeenCalled();

    await user.click(screen.getByRole('button', { name: submit }));
    try {
      expect(await screen.findByRole('button', { name: sending })).toBeDisabled();
      await user.clear(field);
      await user.type(field, enteredLater);
      await waitFor(() => expect(emails).toEqual([{ email, returnUrl: '/app/catalog' }, { email, returnUrl: '/app/catalog' }]));
    } finally {
      finish();
    }
    expect(await screen.findByRole('heading', { name: checkEmail })).toBeVisible();
    expect(screen.getByText(email)).toBeVisible();
    expect(screen.queryByText(enteredLater)).toBeNull();
    expect(screen.getByText(duration)).toBeVisible();
    expect(history.location.href).toBe(signInPath);
  });

  it.each(labels)('$locale localizes account link expiry and cancel error without changing provider or identity data', async ({
    locale, linkTitle, confirm, cancel, expired, cancelError, back,
  }) => {
    setLanguage(locale);
    server.use(
      http.get(pendingPath, () => HttpResponse.json({ provider: 'google', email, displayName })),
      http.post(`${pendingPath}/cancel`, () => new HttpResponse('private cancel detail', { status: 500 })),
      http.post(`${pendingPath}/confirm`, () => HttpResponse.json({ error: 'expired', detail: 'private link detail' }, { status: 400 })),
    );
    const { user, history, defaultMutationError } = renderSignIn(linkPath);
    expect(await screen.findByRole('heading', { name: linkTitle })).toBeVisible();
    expect(screen.getByText('google')).toBeVisible();
    expect(screen.getByText(email)).toBeVisible();
    expect(screen.getByText(displayName)).toBeVisible();
    await user.click(screen.getByRole('button', { name: cancel }));
    expect(await screen.findByText(cancelError)).toBeVisible();
    await user.click(screen.getByRole('button', { name: confirm }));
    expect(await screen.findByText(expired)).toBeVisible();
    expect(screen.queryByText('private link detail')).toBeNull();
    expect(screen.queryByText('private cancel detail')).toBeNull();
    expect(screen.getByRole('button', { name: back })).toBeVisible();
    expect(screen.queryByRole('button', { name: confirm })).toBeNull();
    expect(history.location.href).toBe(linkPath);
    expect(defaultMutationError).not.toHaveBeenCalled();
  });

  it.each(labels)('$locale displays MagicLink as email and localizes a stale cancellation', async ({
    locale, emailProvider, cancel, expired, confirm,
  }) => {
    setLanguage(locale);
    const promptId = 'fixture-prompt-a';
    server.use(
      http.get(pendingPath, () => HttpResponse.json({ provider: 'MagicLink', email, displayName, promptId })),
      http.post(`${pendingPath}/cancel`, ({ request }) => {
        expect(request.headers.get('X-Korat-Link-Prompt')).toBe(promptId);
        return HttpResponse.json({ error: 'expired' }, { status: 400 });
      }),
    );
    const { user, history } = renderSignIn(linkPath);
    expect(await screen.findByText(emailProvider, { selector: 'dd' })).toBeVisible();
    expect(screen.queryByText('MagicLink')).toBeNull();
    await user.click(screen.getByRole('button', { name: cancel }));
    expect(await screen.findByRole('alert')).toHaveTextContent(expired);
    expect(screen.queryByRole('button', { name: confirm })).toBeNull();
    expect(history.location.href).toBe(linkPath);
  });

  it.each([
    ['confirm', 'expired'],
    ['cancel', 'expired'],
    ['confirm', 'replaced'],
    ['cancel', 'replaced'],
  ] as const)('keeps the submitted ordinary %s bound to its prompt during a recheck (%s)', async (action, error) => {
    setLanguage('en');
    const loaded = catchPageLoads();
    const initial = { provider: 'google', email, displayName, promptId: 'fixture-prompt-a', returnUrl: '/app/catalog' };
    const replacement = { ...initial, email: enteredLater, promptId: 'fixture-prompt-b', returnUrl: '/app/grants' };
    let current = initial;
    let finish!: () => void;
    const response = new Promise<void>(resolve => { finish = resolve; });
    const submitted: (string | null)[] = [];
    server.use(
      http.get(pendingPath, () => HttpResponse.json(current)),
      http.post(`${pendingPath}/${action}`, async ({ request }) => {
        submitted.push(request.headers.get('X-Korat-Link-Prompt'));
        await response;
        return HttpResponse.json({ error }, { status: 400 });
      }),
    );
    const { user, history, query } = renderSignIn(linkPath);
    try {
      expect(await screen.findByText(initial.email)).toBeVisible();
      await user.click(screen.getByRole('button', { name: action === 'confirm' ? labels[0].confirm : labels[0].cancel }));
      await waitFor(() => expect(submitted).toEqual([initial.promptId]));
      current = replacement;
      await act(async () => { await query.refetchQueries({ queryKey: ['pendingLink'] }); });
      await waitFor(() => expect(screen.queryByText(initial.email)).toBeNull());
      expect(screen.queryByText(replacement.email)).toBeNull();
      expect(screen.queryByRole('button', { name: labels[0].confirm })).toBeNull();
    } finally {
      await act(async () => { finish(); });
    }
    expect(await screen.findByRole('alert')).toHaveTextContent('A different request was opened. Please sign in again.');
    expect(screen.queryByText(initial.email)).toBeNull();
    expect(screen.queryByText(replacement.email)).toBeNull();
    expect(loaded).toEqual([]);
    const back = screen.getByRole('button', { name: labels[0].back });
    await waitFor(() => expect(back).toBeEnabled());
    await user.click(back);
    await waitFor(() => expect(history.location.pathname.replace(/\/$/, '')).toBe('/app/signin'));
    expect(history.location.search).toBe('');
    expect(submitted).toEqual([initial.promptId]);
  });

  it('shows expiry immediately even while another pending-link read is unfinished', async () => {
    setLanguage('en');
    let releaseRead!: () => void;
    const deferredRead = new Promise<void>(resolve => { releaseRead = resolve; });
    let releaseConfirm!: () => void;
    const deferredConfirm = new Promise<void>(resolve => { releaseConfirm = resolve; });
    let reads = 0;
    let confirmStarted = false;
    server.use(
      http.get(pendingPath, async () => {
        if (++reads > 1) await deferredRead;
        return HttpResponse.json({ provider: 'google', email, displayName, promptId: 'fixture-prompt-a', returnUrl: '/app/catalog' });
      }),
      http.post(`${pendingPath}/confirm`, async () => {
        confirmStarted = true;
        await deferredConfirm;
        return HttpResponse.json({ error: 'expired' }, { status: 400 });
      }),
    );
    const { user, query, history } = renderSignIn(linkPath);
    let recheck: Promise<void> | undefined;
    try {
      await user.click(await screen.findByRole('button', { name: labels[0].confirm }));
      await waitFor(() => expect(confirmStarted).toBe(true));
      act(() => { recheck = query.refetchQueries({ queryKey: ['pendingLink'] }); });
      await waitFor(() => expect(reads).toBe(2));
      await act(async () => { releaseConfirm(); });
      expect(await screen.findByRole('alert')).toHaveTextContent(labels[0].expired);
      expect(screen.queryByRole('button', { name: labels[0].confirm })).toBeNull();
    } finally {
      await act(async () => { releaseConfirm(); releaseRead(); await recheck; });
    }
    expect(screen.getByRole('alert')).toHaveTextContent(labels[0].expired);
    await user.click(screen.getByRole('button', { name: labels[0].back }));
    await waitFor(() => expect(history.location.pathname.replace(/\/$/, '')).toBe('/app/signin'));
    expect(new URLSearchParams(history.location.search).get('returnUrl')).toBe('/app/catalog');
  });

  it('updates an actionable provider error without remounting the email form', async () => {
    setLanguage('en');
    const path = '/app/signin?error=unverified_email';
    const { user, history } = renderSignIn(path);
    const field = await screen.findByRole('textbox', { name: 'Email address' });
    await user.type(field, email);
    expect(screen.getByText(labels[0].unverified)).toBeVisible();

    act(() => setLanguage('ru'));
    expect(screen.getByText(labels[1].unverified)).toBeVisible();
    expect(screen.getByRole('textbox', { name: labels[1].email })).toBe(field);
    expect(field).toHaveValue(email);
    act(() => setLanguage('es'));
    expect(screen.getByText(labels[2].unverified)).toBeVisible();
    expect(screen.getByRole('textbox', { name: labels[2].email })).toHaveValue(email);
    expect(history.location.href).toBe(path);
  });
});

describe('Work sign-in availability', () => {
  it('leaves the email field usable and focused while work sign-in loads', async () => {
    setLanguage('en');
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => { finish = resolve; });
    server.use(http.get(signinOptionsPath, async () => {
      await pending;
      return HttpResponse.json({ workSignIn: true });
    }));
    const { user } = renderSignIn('/app/signin');

    const field = await screen.findByRole('textbox', { name: 'Email address' });
    try {
      expect(screen.queryByRole('link', { name: labels[0].workSignIn })).toBeNull();
      await user.type(field, email);
      expect(field).toHaveFocus();
    } finally {
      await act(async () => { finish(); });
    }
    expect(await screen.findByRole('link', { name: labels[0].workSignIn })).toHaveAttribute('href', '/signin/korat');
    expect(field).toHaveFocus();
    expect(field).toHaveValue(email);
  });

  it.each([
    ['disabled', () => HttpResponse.json({ workSignIn: false })],
    ['incorrect type', () => HttpResponse.json({ workSignIn: 'true' })],
    ['missing flag', () => HttpResponse.json({})],
    ['null body', () => HttpResponse.json(null)],
    ['malformed JSON', () => new HttpResponse('{', { headers: { 'Content-Type': 'application/json' } })],
    ['HTML fallback', () => HttpResponse.html('<!doctype html><title>Sign in</title>')],
    ['empty success', () => new HttpResponse(null, { status: 204 })],
    ['old server', () => new HttpResponse(null, { status: 404 })],
    ['unavailable server', () => HttpResponse.json({ workSignIn: true }, { status: 503 })],
    ['network error', () => HttpResponse.error()],
  ] as const)('keeps the other sign-in methods usable with %s', async (_scenario, respond) => {
    setLanguage('en');
    const optionsRequest = vi.fn<() => Response>(respond);
    server.use(http.get(signinOptionsPath, optionsRequest));
    const { query } = renderSignIn(workSignInPath);

    expect(await screen.findByRole('link', { name: 'Continue with GitHub' })).toBeVisible();
    await waitFor(() => {
      expect(optionsRequest).toHaveBeenCalledTimes(1);
      expect(query.isFetching()).toBe(0);
    });
    expect(screen.queryByRole('link', { name: labels[0].workSignIn })).toBeNull();
    expect(screen.getByRole('link', { name: 'Continue with Google' })).toBeVisible();
    expect(screen.getByRole('textbox', { name: 'Email address' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Send sign-in link' })).toBeEnabled();
  });
});

describe('public entry from the console', () => {
  it.each(['/app/', '/app/signin?returnUrl=%2Fapp%2F'])('offers sign-in without mounting private queries at %s', async entry => {
    setLanguage('en');
    const requests: string[] = [];
    server.use(http.get('/api/*', ({ request }) => {
      const path = new URL(request.url).pathname;
      requests.push(path);
      if (path === signinOptionsPath) return HttpResponse.json({ workSignIn: true });
      return new HttpResponse(null, { status: 401 });
    }));
    const { user, history } = renderSignIn(entry);
    expect(await screen.findByRole('heading', { name: 'Sign in to Korat' })).toBeVisible();
    expect(history.location.pathname).toBe('/app/signin');
    expect(screen.queryByRole('navigation')).toBeNull();
    expect(await screen.findByRole('link', { name: labels[0].workSignIn })).toHaveClass('signin-provider');
    const field = screen.getByRole('textbox', { name: 'Email address' });
    await user.type(field, email);
    await user.click(screen.getByRole('button', { name: /Switch to .* theme/ }));
    await user.selectOptions(screen.getByRole('combobox'), 'ru');
    expect(screen.getByRole('textbox', { name: 'Адрес электронной почты' })).toHaveValue(email);
    expect(screen.getByRole('link', { name: 'Продолжить через GitHub' })).toHaveAttribute('href', '/signin/github?returnUrl=%2Fapp%2F');
    expect(screen.getByRole('link', { name: 'Продолжить через Google' })).toHaveAttribute('href', '/signin/google?returnUrl=%2Fapp%2F');
    expect(screen.getByRole('link', { name: labels[1].workSignIn })).toHaveAttribute('href', '/signin/korat?returnUrl=%2Fapp%2F');
    expect(requests).toEqual(entry === '/app/' ? ['/api/space', signinOptionsPath] : [signinOptionsPath]);
  });
});
