import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { routeTree } from '@/routeTree.gen';
import { server } from '../setup';

const email = 'qa+exact@example.test';
const enteredLater = 'another@example.test';
const displayName = 'Dámaris Свет 世界';
const pendingPath = '/api/auth/pending-link';
const signInPath = '/app/signin?returnUrl=%2Fapp%2Fcatalog&error=google';
const linkPath = '/app/signin/link-confirm';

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
    confirm: 'Sí, vincular mis cuentas',
    cancel: 'Cancelar',
    expired: 'Esta solicitud para vincular cuentas ya no es válida. Vuelve a iniciar sesión.',
    cancelError: 'No se pudo cancelar la solicitud. Inténtalo de nuevo.',
    back: 'Volver al inicio de sesión',
  },
] as const;

describe('Sign-in in English, Russian and Spanish', () => {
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

describe('public entry from the console', () => {
  it.each(['/app/', '/app/signin?returnUrl=%2Fapp%2F'])('offers sign-in without mounting private queries at %s', async entry => {
    setLanguage('en');
    const requests: string[] = [];
    server.use(http.get('/api/*', ({ request }) => {
      requests.push(new URL(request.url).pathname);
      return new HttpResponse(null, { status: 401 });
    }));
    const { user, history } = renderSignIn(entry);
    expect(await screen.findByRole('heading', { name: 'Sign in to Korat' })).toBeVisible();
    expect(history.location.pathname).toBe('/app/signin');
    expect(screen.queryByRole('navigation')).toBeNull();
    const field = screen.getByRole('textbox', { name: 'Email address' });
    await user.type(field, email);
    await user.click(screen.getByRole('button', { name: /Switch to .* theme/ }));
    await user.selectOptions(screen.getByRole('combobox'), 'ru');
    expect(screen.getByRole('textbox', { name: 'Адрес электронной почты' })).toHaveValue(email);
    expect(screen.getByRole('link', { name: 'Продолжить через GitHub' })).toHaveAttribute('href', '/signin/github?returnUrl=%2Fapp%2F');
    expect(screen.getByRole('link', { name: 'Продолжить через Google' })).toHaveAttribute('href', '/signin/google?returnUrl=%2Fapp%2F');
    expect(requests).toEqual(entry === '/app/' ? ['/api/space'] : []);
  });
});
