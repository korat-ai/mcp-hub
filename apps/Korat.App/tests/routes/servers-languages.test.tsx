import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';
import { routeTree } from '@/routeTree.gen';
import type { McpServerDto, SpaceDto } from '@/types/api';
import { server } from '../setup';

vi.mock('@/lib/toast', () => ({ toastReceipt: vi.fn() }));

const serverId = 'server-exact-synthetic';
const publisherId = 'node-exact-synthetic';
const displayName = 'Órbita 北';
const runtimeName = 'Réseau กรุงเทพ';
const remoteUrl = 'https://synthetic.example.test/mcp';
const secret = 'synthetic-test-value';
const owner = '11111111-1111-4111-8111-111111111111';

function space(): SpaceDto {
  return {
    id: { value: 'synthetic-space' },
    displayName: 'Synthetic Space',
    nodes: [{
      id: { value: publisherId }, displayName: runtimeName, kind: 'publisher',
      status: 'Offline', lastSeenAt: new Date(Date.now() - 2.5 * 86400_000).toISOString(),
      os: 'macos', arch: 'ARM64', cliVersion: '1.2.3', note: null,
    }],
    mcpServers: [],
    pendingAccessRequests: [],
    serverTime: new Date().toISOString(),
    presenceStaleSeconds: 90,
  };
}

function unavailableServer(): McpServerDto {
  return {
    id: { value: serverId }, displayName, status: 'Unavailable', transport: 'http_cloud',
    publisherNodeId: null, publisherNodeName: null, publisherNodeStatus: null,
    lastSeenAt: null, isAsserted: false, publisherNodeLastSeenAt: null,
  };
}

function renderConsole(path: string, data: SpaceDto = space()) {
  document.cookie = '__Host-XSRF-TOKEN=synthetic-csrf; path=/; Secure';
  server.use(
    http.get('/api/space', () => HttpResponse.json(data)),
    http.get('/api/auth/me', () => HttpResponse.json({ userId: owner, displayName: 'Synthetic owner' })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get('/downloads/v1/manifest.json', () => new HttpResponse(null, { status: 404 })),
  );
  const query = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const history = createMemoryHistory({ initialEntries: [path] });
  const router = createRouter({ routeTree, basepath: '/app', history });
  render(
    <ThemeProvider>
      <QueryClientProvider client={query}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
  return { user: userEvent.setup(), history, query };
}

afterEach(() => {
  document.cookie = '__Host-XSRF-TOKEN=; Max-Age=0; path=/; Secure';
  act(() => {
    onlineManager.setOnline(true);
    setLanguage('auto');
  });
  vi.clearAllMocks();
});

describe('Server and runtime management localization', () => {
  it('opens server creation from an empty list by keyboard and keeps the selected auth mode and request on language change', async () => {
    setLanguage('ru');
    const requests: unknown[] = [];
    server.use(
      http.post('/api/mcp-servers/detect-auth', () => HttpResponse.json({ authMode: 'unknown' })),
      http.post('/api/mcp-servers', async ({ request }) => {
        expect(request.headers.get('x-xsrf-token')).toBe('synthetic-csrf');
        requests.push(await request.json());
        return HttpResponse.json({ error: 'remoteUrl: private address blocked' }, { status: 400 });
      }),
    );
    const { user, history } = renderConsole('/app/servers');
    expect(await screen.findByText('Нет серверов MCP')).toBeVisible();
    const add = screen.getByRole('link', { name: 'Добавить HTTP-сервер' });
    expect(add).toHaveAttribute('href', '/app/servers/new');
    add.focus();
    await user.keyboard('{Enter}');
    const dialog = within(await screen.findByRole('dialog', { name: 'Добавить сервер MCP через HTTP' }));
    await user.type(dialog.getByLabelText('Название'), displayName);
    await user.type(dialog.getByLabelText('URL сервера'), remoteUrl);
    await user.selectOptions(dialog.getByLabelText('Аутентификация'), dialog.getByRole('option', { name: 'Пользовательский заголовок' }));
    await user.type(dialog.getByLabelText('Имя заголовка'), 'X-Api-Key');
    await user.type(dialog.getByLabelText('Секрет'), secret);

    act(() => setLanguage('es'));
    expect(screen.getByRole('dialog', { name: 'Agregar servidor MCP por HTTP' })).toBeVisible();
    expect(dialog.getByLabelText('Nombre')).toHaveValue(displayName);
    expect(dialog.getByLabelText('URL del servidor')).toHaveValue(remoteUrl);
    expect(dialog.getByLabelText('Autenticación')).toHaveValue('header');

    const field = dialog.getByLabelText('Valor secreto');
    expect(field).toHaveAttribute('type', 'password');
    field.focus();
    await user.tab();
    expect(dialog.getByRole('button', { name: 'Mostrar valor' })).toHaveFocus();
    await user.keyboard(' ');
    expect(field).toHaveAttribute('type', 'text');
    expect(dialog.getByRole('button', { name: 'Ocultar valor' })).toHaveFocus();

    await user.click(dialog.getByRole('button', { name: 'Agregar servidor MCP por HTTP' }));
    expect(await dialog.findByRole('alert')).toHaveTextContent('La URL del servidor apunta a una dirección privada bloqueada.');
    expect(requests).toEqual([{ displayName, remoteUrl, authMode: 'header', authHeaderName: 'X-Api-Key', secret }]);
    expect(history.location.pathname).toBe('/app/servers/new');
    act(() => setLanguage('ru'));
    expect(dialog.getByRole('alert')).toHaveTextContent('URL сервера указывает на недоступный частный адрес.');
  });

  it('keeps the server identifier and pending delete confirmation while localizing the name and outcome', async () => {
    setLanguage('ru');
    const data = space();
    data.mcpServers = [unavailableServer()];
    const requests: string[] = [];
    server.use(http.delete('/api/mcp-servers/:id', ({ params }) => {
      requests.push(String(params.id));
      data.mcpServers = [];
      return new HttpResponse(null, { status: 204 });
    }));
    const { user, history } = renderConsole('/app/servers', data);
    const details = await screen.findByRole('link', { name: `Открыть сведения о сервере «${displayName}»` });
    expect(details).toHaveAttribute('href', `/app/servers/${serverId}`);
    expect(screen.getByRole('link', { name: displayName })).toHaveAttribute('href', `/app/grants?server=${serverId}`);
    details.focus();
    await user.keyboard('{Enter}');
    expect(await screen.findByRole('heading', { name: displayName })).toBeVisible();
    expect(history.location.pathname).toBe(`/app/servers/${serverId}`);
    await user.click(screen.getByRole('button', { name: 'Удалить' }));
    expect(await screen.findByRole('dialog', { name: `Удалить сервер «${displayName}»?` })).toBeVisible();
    expect(requests).toHaveLength(0);

    act(() => setLanguage('es'));
    const dialog = within(await screen.findByRole('dialog', { name: `¿Eliminar «${displayName}»?` }));
    expect(requests).toHaveLength(0);
    await user.click(dialog.getByRole('button', { name: 'Eliminar' }));
    await waitFor(() => expect(requests).toEqual([serverId]));
    expect(toastReceipt).toHaveBeenCalledWith('bad', 'Servidor eliminado', displayName);
    await waitFor(() => expect(history.location.pathname).toBe('/app/servers'));
  });

  it('copies the original setup command by keyboard and reports completion in the chosen language', async () => {
    setLanguage('es');
    const { user } = renderConsole('/app/nodes/how_to_add');
    const dialog = within(await screen.findByRole('dialog', { name: 'Agregar un nodo publicador' }));
    expect(dialog.getByText('Instala la CLI')).toBeVisible();
    expect(dialog.getByText('korat login --cloud <hub-url> --issuer <sign-in-provider-url>')).toBeVisible();

    const firstCommand = dialog.getByText('korat service install');
    const command = within(firstCommand.parentElement!);
    const copy = command.getByRole('button', { name: 'Copiar comando' });
    copy.focus();
    await user.keyboard('{Enter}');
    expect(await navigator.clipboard.readText()).toBe('korat service install');
    expect(toastReceipt).toHaveBeenCalledWith('good', 'Copiado', 'comando');

    act(() => setLanguage('ru'));
    expect(dialog.getByText('korat service install')).toBeVisible();
    expect(command.getByRole('button', { name: 'Копировать команду' })).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(await navigator.clipboard.readText()).toBe('korat service install');
    expect(toastReceipt).toHaveBeenCalledWith('good', 'Скопировано', 'команда');

    const clipboard = vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValueOnce(new Error('private detail'));
    await user.keyboard('{Enter}');
    await waitFor(() => expect(toastReceipt).toHaveBeenCalledWith('bad', 'Не удалось скопировать', 'команда'));
    clipboard.mockRestore();
  });

  it('localizes the open local server guide, copies each complete command, and returns to the server list', async () => {
    setLanguage('ru');
    const { user, history } = renderConsole('/app/servers');
    await user.click(await screen.findByRole('link', { name: 'Добавить локальный сервер' }));
    const localGuide = await screen.findByRole('dialog', { name: 'Добавление сервера MCP' });
    const dialog = within(localGuide);
    const descriptions = [
      { locale: 'ru', name: 'Добавление сервера MCP', description: 'Выполните эти шаги на компьютере, где будете запускать MCP-сервер.' },
      { locale: 'en', name: 'Add an MCP server', description: 'Follow these steps on the computer where you’ll run your MCP server.' },
      { locale: 'es', name: 'Agregar un servidor MCP', description: 'Sigue estos pasos en el equipo donde vas a ejecutar tu servidor MCP.' },
    ] as const;
    for (const { locale, name, description } of descriptions) {
      act(() => setLanguage(locale));
      expect(screen.getByRole('dialog', { name })).toBe(localGuide);
      expect(localGuide).toHaveAccessibleDescription(description);
      expect(dialog.getByText(description, { exact: true })).toBeVisible();
      expect(dialog.getAllByRole('listitem')).toHaveLength(3);
      expect(history.location.pathname).toBe('/app/servers/how_to_add');
    }
    act(() => setLanguage('ru'));
    const commands = [
      'korat service install',
      'korat mcp add <name> --command "..."',
      'korat mcp list',
    ];
    const copies = dialog.getAllByRole('button', { name: 'Копировать команду' });
    expect(copies).toHaveLength(commands.length);
    for (const [index, command] of commands.entries()) {
      const copy = copies[index];
      expect(copy.parentElement?.querySelector('code')?.textContent).toBe(command);
      copy.focus();
      await user.keyboard('{Enter}');
      expect(await navigator.clipboard.readText()).toBe(command);
    }
    expect(toastReceipt).toHaveBeenCalledTimes(commands.length);
    expect(toastReceipt).toHaveBeenLastCalledWith('good', 'Скопировано', 'команда');

    await user.click(dialog.getByRole('button', { name: 'Закрыть' }));
    await waitFor(() => expect(history.location.pathname).toBe('/app/servers'));
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('updates runtime time and labels while preserving an in-progress note and its exact PATCH payload', async () => {
    setLanguage('ru');
    const data = space();
    const requests: unknown[] = [];
    const note = 'Notas: этап №2';
    server.use(http.patch('/api/nodes/:id', async ({ params, request }) => {
      const payload = await request.json();
      requests.push({ id: params.id, payload });
      data.nodes[0].note = note;
      return new HttpResponse(null, { status: 204 });
    }));
    const { user, history, query } = renderConsole(`/app/nodes/${publisherId}`, data);
    expect(await screen.findByRole('heading', { name: runtimeName })).toBeVisible();
    expect(screen.getByText(new Intl.RelativeTimeFormat('ru', { numeric: 'always' }).format(-2, 'day'))).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Добавить заметку' }));
    await user.type(screen.getByRole('textbox', { name: 'Заметка об узле' }), note);

    act(() => setLanguage('es'));
    expect(screen.getByText(new Intl.RelativeTimeFormat('es', { numeric: 'always' }).format(-2, 'day'))).toBeVisible();
    await act(() => query.refetchQueries({ queryKey: queryKeys.space.all }));
    expect(screen.getByRole('textbox', { name: 'Nota del nodo' })).toHaveValue(note);
    expect(screen.getByText('ARM64')).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Guardar' }));
    await waitFor(() => expect(requests).toEqual([{ id: publisherId, payload: { note } }]));
    expect(await screen.findByText(note)).toBeVisible();
    expect(history.location.pathname).toBe(`/app/nodes/${publisherId}`);
  });
  it.each([
    { path: '/app/servers', name: displayName },
    { path: `/app/servers/${serverId}`, name: displayName },
    { path: '/app/nodes', name: runtimeName },
    { path: `/app/nodes/${publisherId}`, name: runtimeName },
  ])('hides stale details and controls when Space refresh is paused on $path', async ({ path, name }) => {
    setLanguage('es');
    const data = space();
    data.mcpServers = [unavailableServer()];
    const { query } = renderConsole(path, data);
    expect(await screen.findByText(name)).toBeVisible();

    act(() => onlineManager.setOnline(false));
    act(() => { void query.refetchQueries({ queryKey: queryKeys.space.all }); });
    expect(await screen.findByText('No tienes conexión. Vuelve a conectarte y actualiza la página.')).toBeVisible();
    expect(screen.queryByText(name)).toBeNull();
    expect(screen.queryByRole('button', { name: 'Eliminar' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Agregar nota' })).toBeNull();

    act(() => onlineManager.setOnline(true));
    expect(await screen.findByText(name)).toBeVisible();
  });

  it.each(['different server', 'publisher back online', 'HTTP server restored'])(
    'discards the original delete intent after a change: %s',
    async (event) => {
      setLanguage('ru');
      const data = space();
      const first = unavailableServer();
      if (event === 'publisher back online') {
        Object.assign(first, {
          status: 'Published', transport: 'Stdio', isAsserted: true,
          publisherNodeId: { value: publisherId }, publisherNodeName: runtimeName,
          publisherNodeStatus: 'Offline', publisherNodeLastSeenAt: data.nodes[0].lastSeenAt,
        });
      }
      data.mcpServers = [first, { ...unavailableServer(), id: { value: 'server-b' }, displayName: 'Station B' }];
      const deletes: string[] = [];
      server.use(http.delete('/api/mcp-servers/:id', ({ params }) => {
        deletes.push(String(params.id));
        return new HttpResponse(null, { status: 204 });
      }));
      const { query, user, history } = renderConsole(`/app/servers/${serverId}`, data);
      await user.click(await screen.findByRole('button', { name: 'Удалить' }));
      expect(screen.getByRole('dialog')).toHaveTextContent(displayName);
      if (event === 'different server') {
        act(() => history.push('/app/servers/server-b'));
        await screen.findByText('Station B', { selector: 'h1' });
      } else {
        Object.assign(first, {
          status: 'Published', isAsserted: true, publisherNodeStatus: 'Online',
          publisherNodeLastSeenAt: new Date().toISOString(),
        });
        await act(() => query.refetchQueries({ queryKey: queryKeys.space.all }));
        await screen.findByText('Отключить', { selector: 'button' });
      }
      act(() => setLanguage('es'));
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(deletes).toEqual([]);
      if (event === 'different server') {
        await user.click(screen.getByRole('button', { name: 'Eliminar' }));
        expect(screen.getByRole('dialog')).toHaveTextContent('Station B');
      }
    },
  );

  it('closes an open confirmation if the verified Space subsequently becomes unavailable', async () => {
    setLanguage('ru');
    const data = space();
    data.mcpServers = [unavailableServer()];
    const { query, user } = renderConsole(`/app/servers/${serverId}`, data);
    await user.click(await screen.findByRole('button', { name: 'Удалить' }));
    expect(await screen.findByRole('dialog')).toBeVisible();
    server.use(http.get('/api/space', () => new HttpResponse('private server context', { status: 403 })));

    await act(() => query.refetchQueries({ queryKey: queryKeys.space.all }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Не удалось загрузить сервер');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.queryByText(displayName)).toBeNull();
    expect(screen.queryByText('private server context')).toBeNull();
  });

});
