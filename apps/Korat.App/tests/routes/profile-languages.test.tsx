import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { StrictMode } from 'react';
import { afterEach, describe, expect, it } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { MeDto } from '@/types/api';
import { server } from '../setup';

const accountId = '8696956a-4d2a-47db-a512-f201a9358033';
const initialName = 'Miyuki 東京';
const accountEmail = 'primary@example.test';
const csrf = 'synthetic-account-languages';
const privateValue = 'synthetic-server-private-value';
const profile = {
  userId: accountId,
  displayName: initialName,
  providers: [{ provider: 'github', externalId: 'synthetic-provider-external-id' }],
  pendingEmailChange: null,
};

function deferred() {
  let release: () => void = () => undefined;
  const promise = new Promise<void>((resolve) => { release = resolve; });
  return { promise, release };
}

function renderAccount(entry: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const router = createRouter({
    routeTree,
    basepath: '/app',
    history: createMemoryHistory({ initialEntries: [entry] }),
  });
  document.cookie = `__Host-XSRF-TOKEN=${csrf}; path=/; Secure`;
  render(
    <StrictMode>
      <ThemeProvider>
        <QueryClientProvider client={client}>
          <RouterProvider router={router} />
        </QueryClientProvider>
      </ThemeProvider>
    </StrictMode>,
  );
  return { client, router, user: userEvent.setup() };
}

function mockAccount(email = accountEmail) {
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({ ...profile, email })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get('/api/organization-sharing', () => HttpResponse.json({
      accountId, organizations: [], ownedSpaces: [], sent: [], received: [],
    })),
  );
}

function expectAuthenticatedMutation(request: Request) {
  expect(request.credentials).toBe('same-origin');
  expect(request.headers.get('x-xsrf-token')).toBe(csrf);
}

afterEach(() => {
  act(() => setLanguage('auto'));
  document.cookie = '__Host-XSRF-TOKEN=; Max-Age=0; path=/; Secure';
  window.history.replaceState(null, '', '/');
});

describe('localized account routes', () => {
  it.each([
    ['profile', 'me'], ['security', 'me'], ['security', 'sessions'], ['cli', 'me'], ['cli', 'tokens'],
  ] as const)('hides cached %s and dismisses any open confirmation when %s verification pauses', async (page, source) => {
    setLanguage('ru');
    mockAccount();
    const id = '2649237a-650a-4a92-8432-b8f2130a8927';
    const name = 'Demo station / 東京';
    const createdAt = '2031-10-15T18:29:00.000Z';
    server.use(
      http.get('/api/auth/sessions', () => HttpResponse.json([
        { id, createdAt, lastUsedAt: createdAt, current: false, userAgent: name },
      ])),
      http.get('/api/cli/tokens', () => HttpResponse.json([{ id, name, createdAt, lastUsedAt: null }])),
    );
    const { client, user } = renderAccount(`/app/account/${page}`);
    const key = source === 'me' ? queryKeys.auth.me()
      : source === 'sessions' ? queryKeys.auth.sessionsFor(accountId) : queryKeys.cli.tokensFor(accountId);
    const findVerified = () => page === 'profile' ? screen.findByDisplayValue(initialName) : screen.findByText(name);
    await findVerified();
    if (page !== 'profile') {
      await user.click(screen.getByRole('button', { name: new RegExp('東京') }));
      expect(screen.getByRole('dialog')).toBeVisible();
    }
    try {
      act(() => {
        onlineManager.setOnline(false);
        void client.invalidateQueries({ queryKey: key, exact: true });
        setLanguage('es');
      });
      await waitFor(() => expect(client.getQueryState(key)?.fetchStatus).toBe('paused'));
      expect(await screen.findByText(/No hay conexión/)).toBeVisible();
      expect(page === 'profile' ? screen.queryByDisplayValue(initialName) : screen.queryByText(name)).not.toBeInTheDocument();
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    } finally {
      act(() => onlineManager.setOnline(true));
    }
    await waitFor(() => expect(client.getQueryState(key)?.fetchStatus).toBe('idle'));
    expect(await findVerified()).toBeVisible();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('starts a fresh profile draft after the verified account changes', async () => {
    setLanguage('ru');
    mockAccount();
    const bobId = '77979c04-3657-47c3-a987-a47ace08015d';
    const draft = 'Alice unsaved draft';
    let switched = false;
    server.use(http.get('/api/auth/me', () => HttpResponse.json(switched
      ? { ...profile, userId: bobId, email: 'bob@example.test', displayName: 'Bob verified' }
      : { ...profile, email: accountEmail, displayName: 'Alice verified' })));

    const { client, user } = renderAccount('/app/account/profile');
    const input = await screen.findByRole('textbox', { name: 'Отображаемое имя' });
    await user.clear(input);
    await user.type(input, draft);
    expect(input).toHaveValue(draft);

    switched = true;
    await act(async () => {
      setLanguage('es');
      await client.invalidateQueries({ queryKey: queryKeys.auth.me() });
    });

    expect(await screen.findByText('Bob verified')).toBeVisible();
    const bobInput = screen.getByRole('textbox', { name: 'Nombre para mostrar' });
    expect(bobInput).toHaveValue('Bob verified');
    expect(bobInput).not.toBe(input);
    expect(screen.queryByDisplayValue(draft)).not.toBeInTheDocument();
  });

  it.each(['security', 'cli'] as const)('closes Alice’s %s confirmation and hides her rows until Bob’s list loads', async (page) => {
    setLanguage('ru');
    mockAccount();
    const isSecurity = page === 'security';
    const bobId = '77979c04-3657-47c3-a987-a47ace08015d';
    const aliceRowId = '85517cea-8314-4d8c-bbea-104fea41ee41';
    const bobRowId = 'd52029fa-d39e-4a48-b42e-adfc99b261ba';
    const listPath = isSecurity ? '/api/auth/sessions' : '/api/cli/tokens';
    const date = '2031-10-15T18:29:00.000Z';
    const aliceRow = 'Alice station';
    const bobRow = 'Bob station';
    const pendingAccount = deferred();
    const pendingList = deferred();
    const listKey = isSecurity ? queryKeys.auth.sessionsFor : queryKeys.cli.tokensFor;
    const posts: string[] = [];
    let switched = false;

    server.use(
      http.get('/api/auth/me', async () => {
        if (switched) await pendingAccount.promise;
        return HttpResponse.json(switched
          ? { ...profile, userId: bobId, email: 'bob@example.test', displayName: 'Bob verified' }
          : { ...profile, email: accountEmail, displayName: 'Alice verified' });
      }),
      http.get(listPath, async () => {
        const bob = switched;
        const name = bob ? bobRow : aliceRow;
        if (bob) await pendingList.promise;
        return HttpResponse.json([{
          id: bob ? bobRowId : aliceRowId, createdAt: date, lastUsedAt: date, expiresAt: date,
          ...(isSecurity ? { userAgent: name, current: false } : { name }),
        }]);
      }),
      http.post(`${listPath}/:id/revoke`, ({ request }) => {
        posts.push(new URL(request.url).pathname);
        return new HttpResponse(null, { status: 204 });
      }),
      http.post('/api/auth/sessions/revoke-others', ({ request }) => {
        posts.push(new URL(request.url).pathname);
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { client, user } = renderAccount(`/app/account/${page}`);
    expect(await screen.findByText(aliceRow)).toBeVisible();
    expect(client.getQueryData(listKey(accountId))).toEqual([expect.objectContaining({ id: aliceRowId })]);
    await user.click(screen.getByRole('button', {
      name: isSecurity ? 'Завершить все остальные сеансы' : `Отозвать токен ${aliceRow}`,
    }));
    expect(screen.getByRole('dialog')).toBeVisible();

    switched = true;
    act(() => {
      setLanguage('es');
      void client.invalidateQueries({ queryKey: queryKeys.auth.me() });
    });
    try {
      await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('fetching'));
      // Hide the old modal and rows even before the new identity response arrives.
      await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
      expect(screen.queryByText(aliceRow)).not.toBeInTheDocument();
      pendingAccount.release();
      expect(await screen.findByText('Bob verified')).toBeVisible();
      await waitFor(() => expect(client.getQueryState(listKey(bobId))?.fetchStatus).toBe('fetching'));
      expect(client.getQueryData(listKey(bobId))).toBeUndefined();
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
      expect(screen.queryByText(aliceRow)).not.toBeInTheDocument();
      expect(screen.queryByText(bobRow)).not.toBeInTheDocument();
      expect(posts).toEqual([]);
    } finally {
      pendingAccount.release();
      pendingList.release();
    }

    expect(await screen.findByText(bobRow)).toBeVisible();
    expect(client.getQueryData(listKey(bobId))).toEqual([expect.objectContaining({ id: bobRowId })]);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(screen.queryByText(aliceRow)).not.toBeInTheDocument();
    expect(posts).toEqual([]);
  });

  it.each(['different@example.test', 'previous@example.test'])('reopens a server-persisted email change and never shows the previous expiry for %s', async (requestedEmail) => {
    setLanguage('ru');
    mockAccount();
    const previousEmail = 'previous@example.test';
    const previousExpiry = '2031-10-15T18:29:00.000Z';
    const updatedExpiry = '2031-10-15T22:38:00.000Z';
    const requests: unknown[] = [];
    let confirmedPending = { newEmail: previousEmail, expiresAt: previousExpiry };
    server.use(
      http.get('/api/auth/me', () => HttpResponse.json({
        ...profile, email: accountEmail,
        pendingEmailChange: confirmedPending,
      })),
      http.get('/api/auth/sessions', () => HttpResponse.json([])),
      http.post('/api/auth/email/change', async ({ request }) => {
        expectAuthenticatedMutation(request);
        requests.push(await request.json());
        return new HttpResponse(null, { status: 202 });
      }),
    );

    const { client, user } = renderAccount('/app/account/security');
    expect(await screen.findByText(/На адрес previous@example.test отправлена ссылка/)).toBeVisible();
    expect(screen.getByText(`Ссылка действует до ${new Date(previousExpiry).toLocaleTimeString('ru')}.`)).toBeVisible();

    await user.click(screen.getByRole('button', { name: 'Отправить на другой адрес' }));
    const input = await screen.findByRole('textbox', { name: 'Новый адрес электронной почты' });
    expect(input).toHaveValue('');
    await user.type(input, requestedEmail);

    act(() => setLanguage('es'));
    expect(screen.getByRole('textbox', { name: 'Nueva dirección de correo electrónico' })).toBe(input);
    expect(input).toHaveValue(requestedEmail);
    expect(screen.queryByText(/El enlace vence/)).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Enviar enlace de verificación' }));
    const pendingCopy = `Enviamos un enlace de verificación a ${requestedEmail}. Ábrelo para confirmar el cambio.`;
    expect(await screen.findByText(pendingCopy)).toBeVisible();
    expect(screen.queryByText(/El enlace vence/)).not.toBeInTheDocument();
    expect(requests).toEqual([{ newEmail: requestedEmail }]);

    const refreshAccount = () => act(async () => {
      await client.invalidateQueries({ queryKey: queryKeys.auth.me() });
    });
    await refreshAccount();
    expect(screen.getByText(pendingCopy)).toBeVisible();
    expect(screen.queryByText(/El enlace vence/)).not.toBeInTheDocument();

    confirmedPending = { newEmail: requestedEmail, expiresAt: updatedExpiry };
    await refreshAccount();
    expect(screen.getByText(`El enlace vence a las ${new Date(updatedExpiry).toLocaleTimeString('es')}.`)).toBeVisible();
  });

  it('never replays an offline revoke with the next account’s session', async () => {
    setLanguage('ru');
    mockAccount();
    const bobId = '77979c04-3657-47c3-a987-a47ace08015d';
    const date = '2031-10-15T18:29:00.000Z';
    const posts: string[] = [];
    let activeAccount = accountId;
    server.use(
      http.get('/api/auth/me', () => HttpResponse.json({
        ...profile, userId: activeAccount, email: accountEmail,
        displayName: activeAccount === accountId ? 'Alice verified' : 'Bob verified',
      })),
      http.get('/api/auth/sessions', () => HttpResponse.json([{
        id: activeAccount, createdAt: date, lastUsedAt: date, current: false, userAgent: 'Synthetic device',
      }])),
      http.post('/api/auth/sessions/revoke-others', async ({ request }) => {
        expectAuthenticatedMutation(request);
        expect(await request.text()).toBe('');
        posts.push(activeAccount);
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { client, user } = renderAccount('/app/account/security');
    await user.click(await screen.findByRole('button', { name: 'Завершить все остальные сеансы' }));
    const dialog = screen.getByRole('dialog', { name: 'Завершить все остальные сеансы?' });
    let offlineMessage: string | null | undefined;
    try {
      act(() => onlineManager.setOnline(false));
      await user.click(within(dialog).getByRole('button', { name: 'Завершить сеанс' }));
      await waitFor(() => {
        const attempt = client.getMutationCache().getAll()[0]?.state;
        expect(attempt?.isPaused || attempt?.status === 'error').toBe(true);
      });
      offlineMessage = (await within(dialog).findByRole('alert')).textContent;
      expect(posts).toEqual([]);
      activeAccount = bobId;
    } finally {
      act(() => onlineManager.setOnline(true));
    }

    await act(async () => {
      await client.resumePausedMutations();
      setLanguage('es');
      await client.invalidateQueries({ queryKey: queryKeys.auth.me() });
    });
    expect(await screen.findByText('Bob verified')).toBeVisible();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(posts).toEqual([]);
    expect(offlineMessage).toContain('Нет подключения');

    await user.click(await screen.findByRole('button', { name: 'Cerrar todas las demás sesiones' }));
    const bobDialog = within(screen.getByRole('dialog', { name: '¿Cerrar todas las demás sesiones?' }));
    await user.click(bobDialog.getByRole('button', { name: 'Cerrar sesión' }));
    await waitFor(() => expect(posts).toEqual([bobId]));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  });

  it('keeps the profile draft, provider URL, and safe validation through a header language change', async () => {
    setLanguage('ru');
    mockAccount();
    const displayName = 'Equipo / 東京';
    const requests: unknown[] = [];
    let saved = false;
    server.use(
      http.get('/api/auth/me', () => HttpResponse.json({
        ...profile, email: accountEmail, displayName: saved ? displayName : initialName,
      })),
      http.put('/api/auth/me', async ({ request }) => {
        expectAuthenticatedMutation(request);
        requests.push(await request.json());
        if (requests.length === 1) {
          return HttpResponse.json({ error: 'display-name-invalid', message: privateValue }, { status: 400 });
        }
        saved = true;
        // Older clients and fixtures can still provide the legacy field.
        return HttpResponse.json({ ...profile, primaryEmail: accountEmail, displayName });
      }),
    );

    const { client, router, user } = renderAccount('/app/account/profile?context=profile');
    const input = await screen.findByRole('textbox', { name: 'Отображаемое имя' });
    expect(input).toHaveValue(initialName);
    expect(screen.getByText('GitHub')).toBeVisible();
    const connect = screen.getByRole('link', { name: 'Подключить Google' });
    expect(connect).toHaveAttribute('href', '/signin/google?link=1&returnUrl=%2Fapp%2Faccount%2Fprofile');
    await user.clear(input);
    await user.type(input, displayName);
    await user.click(screen.getByRole('button', { name: 'Сохранить' }));
    expect(await screen.findByRole('alert')).toHaveTextContent(/без управляющих символов/);

    const picker = screen.getAllByRole('combobox', { name: 'Язык' })[0];
    await user.selectOptions(picker, within(picker).getByRole('option', { name: 'Español' }));
    expect(screen.getByRole('textbox', { name: 'Nombre para mostrar' })).toBe(input);
    expect(input).toHaveValue(displayName);
    expect(screen.getByRole('link', { name: 'Conectar Google' })).toBe(connect);
    expect(screen.getByRole('alert')).toHaveTextContent(/no puede incluir caracteres de control/);
    expect(screen.queryByText(privateValue)).not.toBeInTheDocument();
    expect(screen.queryByText('synthetic-provider-external-id')).not.toBeInTheDocument();
    expect(router.history.location.href).toBe('/app/account/profile?context=profile');

    await user.click(screen.getByRole('button', { name: 'Guardar' }));
    expect(await screen.findByText('Se actualizó el nombre para mostrar.')).toBeVisible();
    await waitFor(() => expect(client.getQueryData<MeDto>(queryKeys.auth.me())).toMatchObject({
      userId: accountId, primaryEmail: accountEmail, displayName,
    }));
    expect(requests).toEqual([{ displayName }, { displayName }]);
  });

  it('keeps same-email validation and pending verification attached to the same address', async () => {
    setLanguage('es');
    mockAccount();
    const requestedEmail = 'New.Address@example.test';
    const requestPending = deferred();
    const requests: unknown[] = [];
    server.use(
      http.get('/api/auth/sessions', () => HttpResponse.json([])),
      http.post('/api/auth/email/change', async ({ request }) => {
        expectAuthenticatedMutation(request);
        requests.push(await request.json());
        await requestPending.promise;
        return new HttpResponse(null, { status: 202 });
      }),
    );
    const { client, user } = renderAccount('/app/account/security');
    const input = await screen.findByRole('textbox', { name: 'Nueva dirección de correo electrónico' });
    expect(screen.getByText(accountEmail)).toBeVisible();
    await user.type(input, accountEmail.toUpperCase());
    await user.click(screen.getByRole('button', { name: 'Enviar enlace de verificación' }));
    expect(screen.getByRole('alert')).toHaveTextContent('Esa ya es tu dirección de correo electrónico principal.');
    expect(requests).toEqual([]);

    act(() => setLanguage('ru'));
    expect(screen.getByRole('textbox', { name: 'Новый адрес электронной почты' })).toBe(input);
    expect(input).toHaveValue(accountEmail.toUpperCase());
    expect(screen.getByRole('alert')).toHaveTextContent('Это уже ваш основной адрес электронной почты.');
    await user.clear(input);
    await user.type(input, requestedEmail);
    await user.click(screen.getByRole('button', { name: 'Отправить ссылку для подтверждения' }));
    expect(input).toBeDisabled();

    act(() => setLanguage('es'));
    expect(input).toHaveValue(requestedEmail);
    expect(screen.getByRole('button', { name: 'Enviar enlace de verificación' })).toBeDisabled();
    requestPending.release();
    expect(await screen.findByText('Revisa tu bandeja de entrada')).toBeVisible();
    expect(screen.getByText(`Enviamos un enlace de verificación a ${requestedEmail}. Ábrelo para confirmar el cambio.`)).toBeVisible();
    expect(requests).toEqual([{ newEmail: requestedEmail }]);
    expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.primaryEmail).toBe(accountEmail);
  });

  it('retains a single-session decision through language changes and isolates it from revoke-all', async () => {
    setLanguage('es');
    mockAccount();
    const currentId = 'a578aa64-9187-40ae-bb2d-2705e948bffc';
    const targetId = 'b2ef9678-e896-43f1-b3e3-863b6955e142';
    const otherId = 'c261c383-3013-4546-a5ab-2ae705654aca';
    const currentAgent = 'Synthetic browser / 1';
    const targetAgent = 'Synthetic browser / {device}';
    const targetIp = '192.0.2.154';
    const lastUsedAt = '2031-10-15T18:29:00.000Z';
    const timestamps = { createdAt: lastUsedAt, lastUsedAt, expiresAt: lastUsedAt };
    let sessions = [
      { ...timestamps, id: currentId, userAgent: currentAgent, createdFromIp: null, current: true },
      { ...timestamps, id: targetId, userAgent: targetAgent, createdFromIp: targetIp, current: false },
      { ...timestamps, id: otherId, userAgent: null, createdFromIp: null, current: false },
    ];
    const requestPending = deferred();
    const endpoints: string[] = [];
    server.use(
      http.get('/api/auth/sessions', () => HttpResponse.json(sessions)),
      http.post('/api/auth/sessions/:id/revoke', async ({ params, request }) => {
        expectAuthenticatedMutation(request);
        expect(await request.text()).toBe('');
        endpoints.push(new URL(request.url).pathname);
        if (endpoints.length === 1) {
          await requestPending.promise;
          return new HttpResponse(privateValue, { status: 403 });
        }
        sessions = sessions.filter((session) => session.id !== params.id);
        return new HttpResponse(null, { status: 204 });
      }),
      http.post('/api/auth/sessions/revoke-others', async ({ request }) => {
        expectAuthenticatedMutation(request);
        expect(await request.text()).toBe('');
        endpoints.push(new URL(request.url).pathname);
        sessions = sessions.filter((session) => session.current);
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { user } = renderAccount('/app/account/security');
    expect(await screen.findByText('Este dispositivo')).toBeVisible();
    expect(screen.queryByRole('button', { name: `Cerrar sesión en ${currentAgent}` })).not.toBeInTheDocument();
    expect(screen.getByText(`Última actividad: ${new Date(lastUsedAt).toLocaleString('es')} · ${targetIp}`)).toBeVisible();
    await user.click(screen.getByRole('button', { name: `Cerrar sesión en ${targetAgent}` }));
    const firstDialog = screen.getByRole('dialog', { name: '¿Cerrar esta sesión?' });
    expect(endpoints).toEqual([]);
    await user.click(within(firstDialog).getByRole('button', { name: 'Cerrar sesión' }));

    act(() => setLanguage('ru'));
    const dialog = screen.getByRole('dialog', { name: 'Завершить сеанс?' });
    expect(dialog).toBe(firstDialog);
    expect(within(dialog).getByRole('button', { name: 'Завершить сеанс' })).toBeDisabled();
    expect(within(dialog).getByRole('button', { name: 'Отмена' })).toBeEnabled();
    requestPending.release();
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Что-то пошло не так.');
    act(() => setLanguage('es'));
    expect(within(dialog).getByRole('alert')).toHaveTextContent('Ocurrió un error. Inténtalo de nuevo.');
    expect(screen.queryByText(privateValue)).not.toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: 'Cerrar sesión' }));
    await waitFor(() => expect(screen.queryByText(targetAgent)).not.toBeInTheDocument());
    expect(screen.getByText('Dispositivo desconocido')).toBeVisible();

    await user.click(screen.getByRole('button', { name: 'Cerrar todas las demás sesiones' }));
    act(() => setLanguage('ru'));
    const bulk = within(screen.getByRole('dialog', { name: 'Завершить все остальные сеансы?' }));
    expect(bulk.getByText(/на всех остальных устройствах/)).toBeVisible();
    await user.click(bulk.getByRole('button', { name: 'Завершить сеанс' }));
    await waitFor(() => expect(screen.queryByText('Неизвестное устройство')).not.toBeInTheDocument());
    expect(screen.getByText(currentAgent)).toBeVisible();
    expect(screen.getByText('Это устройство')).toBeVisible();
    expect(endpoints).toEqual([
      `/api/auth/sessions/${targetId}/revoke`,
      `/api/auth/sessions/${targetId}/revoke`,
      '/api/auth/sessions/revoke-others',
    ]);
  });

  it('preserves the CLI token name and revocation target through failure and retry in both languages', async () => {
    setLanguage('ru');
    mockAccount();
    const id = '96247179-3e53-4754-a008-dee5922397b7';
    const name = 'Terminal {name} / 東京';
    const createdAt = '2031-10-15T18:29:00.000Z';
    const endpoints: string[] = [];
    server.use(
      http.get('/api/cli/tokens', () => HttpResponse.json(
        endpoints.length < 2 ? [{ id, name, createdAt, lastUsedAt: null, expiresAt: null }] : [],
      )),
      http.post('/api/cli/tokens/:id/revoke', async ({ request }) => {
        expectAuthenticatedMutation(request);
        expect(await request.text()).toBe('');
        endpoints.push(new URL(request.url).pathname);
        return endpoints.length === 1
          ? new HttpResponse(privateValue, { status: 500 })
          : new HttpResponse(null, { status: 204 });
      }),
    );

    const { user } = renderAccount('/app/account/cli');
    const target = await screen.findByRole('button', { name: `Отозвать токен ${name}` });
    expect(screen.getByText(`Создан: ${new Date(createdAt).toLocaleString('ru')} · Последнее использование: Никогда`)).toBeVisible();
    await user.click(target);
    const dialog = screen.getByRole('dialog', { name: 'Отозвать токен CLI?' });
    expect(within(dialog).getByText(`Токен «${name}» будет отозван сразу. Все сеансы CLI с этим токеном потеряют доступ.`)).toBeVisible();
    await user.click(within(dialog).getByRole('button', { name: 'Отозвать токен' }));
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('Что-то пошло не так.');

    act(() => setLanguage('es'));
    expect(screen.getByRole('dialog', { name: '¿Revocar el token de CLI?' })).toBe(dialog);
    expect(within(dialog).getByText(`El token «${name}» se revocará de inmediato. Las sesiones de CLI que lo usen perderán el acceso.`)).toBeVisible();
    expect(within(dialog).getByRole('alert')).toHaveTextContent('Ocurrió un error. Inténtalo de nuevo.');
    expect(screen.queryByText(privateValue)).not.toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: 'Revocar token' }));
    expect(await screen.findByText('Aún no se han emitido tokens de CLI.')).toBeVisible();
    expect(endpoints).toEqual(Array(2).fill(`/api/cli/tokens/${id}/revoke`));
  });

  it.each([200, 410])('sends the exact verification token once and hides it through a locale change (HTTP %i)', async (status) => {
    setLanguage('ru');
    const token = 'synthetic-confirmation-token_A-1';
    const targetEmail = 'verified@example.test';
    const url = `/app/account/verify-email?token=${token}`;
    const historyState = { syntheticEntry: true };
    window.history.replaceState(historyState, '', url);
    let verified = false;
    mockAccount();
    const response = deferred();
    const requests: unknown[] = [];
    server.use(
      http.get('/api/auth/me', () => HttpResponse.json({ ...profile, email: verified ? targetEmail : accountEmail })),
      http.post('/api/auth/email/change/confirm', async ({ request }) => {
        expectAuthenticatedMutation(request);
        expect(new URL(request.url).search).toBe('');
        expect(window.location.search).toBe('');
        requests.push(await request.json());
        await response.promise;
        if (status === 410) return new HttpResponse(privateValue, { status });
        verified = true;
        return HttpResponse.json({ email: targetEmail });
      }),
    );
    const { client, router } = renderAccount(url);
    expect(await screen.findByText('Подтверждаем адрес электронной почты…')).toBeVisible();
    expect(window.location.href).not.toContain(token);
    expect(window.history.state).toEqual(historyState);
    expect(document.querySelector('meta[name="referrer"]')).toHaveAttribute('content', 'no-referrer');

    act(() => setLanguage('es'));
    expect(screen.getByText('Verificando tu correo electrónico…')).toBeVisible();
    response.release();
    if (status === 410) {
      expect(await screen.findByRole('heading', { name: 'El enlace venció o ya se usó' })).toBeVisible();
      expect(screen.getByRole('link', { name: 'Volver a solicitar el cambio de correo' })).toHaveAttribute('href', '/app/account/security');
      expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.primaryEmail).toBe(accountEmail);
    } else {
      expect(await screen.findByRole('textbox', { name: 'Nombre para mostrar' })).toHaveValue(initialName);
      expect(router.history.location.href).toBe('/app/account/profile');
      expect(client.getQueryData<MeDto>(queryKeys.auth.me())).toMatchObject({ userId: accountId, primaryEmail: targetEmail });
      expect(client.getMutationCache().getAll()[0].state.data).toEqual({ primaryEmail: targetEmail });
    }
    expect(requests).toEqual([{ token }]);
    expect(screen.queryByText(privateValue)).not.toBeInTheDocument();
    expect(screen.queryByText(token)).not.toBeInTheDocument();
  });

  it.each(['stay', 'leave'])('never queues an offline email confirmation on reconnect (%s)', async action => {
    setLanguage('es');
    mockAccount();
    const token = 'synthetic-offline-link';
    const entry = '/app/account/verify-email?token=' + token;
    const historyState = { position: 4 };
    window.history.replaceState(historyState, '', entry);
    let posts = 0;
    server.use(http.post('/api/auth/email/change/confirm', () => {
      posts++;
      return HttpResponse.json({ email: 'updated@example.test' });
    }));
    act(() => onlineManager.setOnline(false));
    try {
      const { client, router } = renderAccount(entry);
      const instruction = 'Cuando vuelvas a tener conexión, abre de nuevo el enlace del correo original.';
      expect(await screen.findByText(instruction)).toBeVisible();
      expect(window.location.search).toBe('');
      expect(window.history.state).toEqual(historyState);
      expect(document.body.textContent).not.toContain(token);
      expect(document.querySelector('meta[name="referrer"]')).toHaveAttribute('content', 'no-referrer');
      expect(client.getMutationCache().getAll()).toHaveLength(0);
      if (action === 'leave') await act(async () => { await router.navigate({ to: '/account/profile' }); });
      await act(async () => {
        onlineManager.setOnline(true);
        await client.resumePausedMutations();
      });
      if (action === 'leave') {
        expect(await screen.findByRole('textbox', { name: 'Nombre para mostrar' })).toHaveValue(initialName);
      } else {
        expect(screen.getByText(instruction)).toBeVisible();
        expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
      }
      expect(client.getMutationCache().getAll()).toHaveLength(0);
      expect(posts).toBe(0);
    } finally {
      act(() => onlineManager.setOnline(true));
    }
  });

  it('keeps a pending CLI denial blocked, then preserves the corrected code and rejects the request', async () => {
    setLanguage('ru');
    mockAccount();
    const initialCode = 'EXPIRED1';
    const correctedCode = 'RIGHT234';
    const initialRequest = deferred();
    const decisions: Array<{ path: string; body: unknown }> = [];
    server.use(
      http.post('/api/auth/cli/:action', async ({ params, request }) => {
        expectAuthenticatedMutation(request);
        decisions.push({ path: new URL(request.url).pathname, body: await request.json() });
        if (decisions.length === 1) {
          await initialRequest.promise;
          return new HttpResponse(privateValue, { status: 404 });
        }
        if (params.action !== 'deny') return new HttpResponse(null, { status: 400 });
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { user } = renderAccount(`/app/cli/authorize?code=${initialCode}&issuer=https://untrusted.invalid`);
    expect(await screen.findByLabelText('Код пользователя')).toHaveTextContent(initialCode);
    await user.click(screen.getByRole('button', { name: 'Отклонить' }));
    act(() => setLanguage('es'));
    expect(screen.getByRole('button', { name: 'Rechazando…' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Aprobar' })).toBeDisabled();
    expect(screen.getByLabelText('Código de usuario')).toHaveTextContent(initialCode);
    initialRequest.release();

    const code = await screen.findByRole('textbox', { name: 'Corrige el código según lo que aparece en tu terminal' });
    expect(code).toHaveValue(initialCode);
    expect(screen.getByRole('alert')).toHaveTextContent('El código ya no es válido.');
    expect(screen.queryByText(/untrusted\.invalid|synthetic-server-private-value/)).not.toBeInTheDocument();
    await user.clear(code);
    await user.type(code, correctedCode.toLowerCase());
    await user.click(screen.getByRole('button', { name: 'Rechazar' }));
    expect(await screen.findByRole('heading', { name: 'Acceso de CLI denegado' })).toBeVisible();
    expect(decisions).toEqual([
      { path: '/api/auth/cli/deny', body: { user_code: initialCode } },
      { path: '/api/auth/cli/deny', body: { user_code: correctedCode } },
    ]);
  });
});
