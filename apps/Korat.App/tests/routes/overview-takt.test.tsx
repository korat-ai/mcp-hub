import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { toast } from 'sonner';
import { http, HttpResponse } from 'msw';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { routeTree } from '@/routeTree.gen';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import type { AccessRequestSummaryDto, McpServerDto, SpaceDto, MeDto } from '@/types/api';
import { server } from '../setup';

const now = new Date().toISOString();
const source: McpServerDto = {
  id: { value: 'notes' },
  displayName: 'Synthetic notes',
  status: 'NeedsReauth',
  publisherNodeId: null,
  publisherNodeName: null,
  publisherNodeLastSeenAt: null,
  publisherNodeStatus: null,
  lastSeenAt: null,
  isAsserted: true,
  transport: 'http_cloud',
};

function request(id: string, client: string): AccessRequestSummaryDto {
  return {
    id: { value: id },
    consumerId: { value: client },
    consumerDisplayName: client,
    mcpServerId: source.id,
    mcpServerDisplayName: source.displayName,
    publisherNodeName: null,
    status: 'Pending',
    requestedAt: now,
  };
}

function space(pending: AccessRequestSummaryDto[], servers: McpServerDto[] = [source]): SpaceDto {
  return {
    id: { value: 'demo-space' },
    displayName: 'Test Space',
    nodes: [],
    mcpServers: servers,
    pendingAccessRequests: pending,
  };
}

function open(initialSpace: SpaceDto | (() => Response | Promise<Response>), account?: () => Response) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const router = createRouter({ routeTree, history: createMemoryHistory({ initialEntries: ['/app/'] }), basepath: '/app' });
  server.use(
    http.get('/api/auth/me', account ?? (() => HttpResponse.json({
      userId: 'test-owner', displayName: 'Test owner', email: 'owner@example.test', providers: [],
      pendingEmailChange: null,
    }))),
    http.get('/api/version', () => HttpResponse.json({})),
    http.get('/api/space', () => typeof initialSpace === 'function' ? initialSpace() : HttpResponse.json(initialSpace)),
    http.get('/downloads/v1/manifest.json', () => new HttpResponse(null, { status: 404 })),
  );
  const result = render(<ThemeProvider><QueryClientProvider client={client}>
    <RouterProvider router={router} />
  </QueryClientProvider></ThemeProvider>);
  return { ...result, user: userEvent.setup(), client };
}

afterEach(() => act(() => setLanguage('auto')));

describe('Takt decision overview', () => {
  it('recovers from a failed initial workspace read without starting repeated requests on mount', async () => {
    setLanguage('en');
    let reads = 0;
    let available = false;
    const workspace = space([request('r1', 'Synthetic client')]);
    const { user } = open(() => {
      reads++;
      return available ? HttpResponse.json(workspace) : new HttpResponse(null, { status: 403 });
    });
    expect(await screen.findByRole('heading', { level: 1, name: 'Could not load space' })).toBeVisible();
    expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
    expect(reads).toBe(1);
    available = true;
    await user.click(screen.getByRole('button', { name: 'Retry' }));
    expect(await screen.findByRole('link', { name: 'Synthetic client' })).toBeInTheDocument();
    expect(reads).toBe(2);
  });

  it('recovers a missing account without resubmitting or relying on the workspace poll', async () => {
    setLanguage('en');
    const workspace = space([request('r1', 'Personal client')]);
    const writes: string[] = [];
    server.use(http.post('/api/access-requests/:id/:action', ({ params }) => {
      writes.push(String(params.action));
      return HttpResponse.json({});
    }));
    let attempts = 0;
    const { user, client } = open(workspace, () => {
      attempts++;
      return new HttpResponse(null, { status: 503 });
    });
    const message = 'Could not check your account for service requests.';
    expect(await screen.findByText(message)).toBeVisible();
    expect(screen.getByRole('link', { name: /Connect MCP/ })).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(screen.queryByRole('link', { name: 'Personal client' })).toBeNull();
    await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
    expect(screen.getByText(message)).toBeVisible();

    const retry = screen.getByRole('button', { name: 'Retry' });
    const before = attempts;
    await user.click(retry);
    await waitFor(() => expect(attempts).toBe(before + 1));
    await waitFor(() => expect(retry).toHaveAttribute('aria-busy', 'false'));
    expect(retry).toHaveFocus();
    expect(screen.queryByRole('button', { name: 'Deny' })).toBeNull();

    server.use(http.get('/api/auth/me', () => HttpResponse.json({
      userId: 'owner', email: 'owner@example.test', displayName: 'Owner', providers: [],
    })));
    await user.keyboard('{Enter}');
    expect(await screen.findByRole('button', { name: 'Approve' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Deny' })).toBeEnabled();
    expect(screen.queryByText(message)).toBeNull();
    expect(writes).toEqual([]);
  });

  it('hides a cached decision after a failed account refresh and keeps the original write pending on retry', async () => {
    setLanguage('en');
    const { user, client } = open(space([request('r1', 'Personal client')]));
    const writes: string[] = [];
    let release!: () => void;
    const held = new Promise<void>(resolve => { release = resolve; });
    server.use(http.post('/api/access-requests/:id/:action', async ({ params }) => {
      writes.push(String(params.action));
      await held;
      return HttpResponse.json({});
    }));
    try {
      const deny = await screen.findByRole('button', { name: 'Deny' });
      await waitFor(() => expect(deny).toBeEnabled());
      await user.click(deny);
      await waitFor(() => expect(writes).toEqual(['deny']));
      server.use(http.get('/api/auth/me', () => new HttpResponse(null, { status: 503 }), { once: true }));
      await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
      const retry = await screen.findByRole('button', { name: 'Retry' });
      expect(screen.queryByRole('link', { name: 'Personal client' })).toBeNull();
      await user.click(retry);
      expect(await screen.findByRole('button', { name: 'Approve' })).toBeDisabled();
      expect(screen.getByRole('button', { name: 'Deny' })).toBeDisabled();
      expect(screen.getByText('Denying…')).toBeVisible();
      expect(writes).toEqual(['deny']);
    } finally {
      release();
    }
    expect(await screen.findByRole('heading', { name: 'Request denied' })).toBeVisible();
  });

  it('waits for the first workspace read before starting other queries on reconnect', async () => {
    setLanguage('en');
    const requests: string[] = [];
    const track = ({ request }: { request: Request }) => { requests.push(new URL(request.url).pathname); };
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.events.on('request:start', track);
    act(() => onlineManager.setOnline(false));
    try {
      open(async () => {
        await pending;
        return new HttpResponse(null, { status: 401 });
      });
      expect(await screen.findByText('Offline. Reconnect to check access.')).toBeVisible();
      expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
      expect(requests).toEqual([]);
      act(() => onlineManager.setOnline(true));
      await waitFor(() => expect(requests).toEqual(['/api/space']));
      expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
    } finally {
      server.events.removeListener('request:start', track);
      act(() => onlineManager.setOnline(true));
      release();
    }
    expect(await screen.findByRole('heading', { name: 'Sign in to Korat' })).toBeVisible();
  });

  it.each(['online', 'reconnecting'])('keeps Retry focused through a failed background read while %s', async mode => {
    setLanguage('en');
    let reads = 0;
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    const { user, client } = open(async () => {
      const attempt = ++reads;
      if (attempt === 2) await pending;
      if (attempt <= 2) return new HttpResponse(null, { status: 403 });
      return HttpResponse.json(space([request('r1', 'Synthetic client')]));
    });
    const retry = await screen.findByRole('button', { name: 'Retry' });
    await user.tab();
    expect(retry).toHaveFocus();

    try {
      if (mode === 'reconnecting') act(() => onlineManager.setOnline(false));
      // Exercise the same query as the five-second poll without a timer in the test.
      void client.refetchQueries({ queryKey: queryKeys.space.all });
      if (mode === 'reconnecting') {
        expect(await screen.findByText('Offline. Reconnect to check access.')).toBeVisible();
        expect(retry).toHaveFocus();
        expect(retry).toHaveAttribute('aria-disabled', 'true');
        expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
        await user.keyboard('{Enter}');
        expect(reads).toBe(1);
        act(() => onlineManager.setOnline(true));
      }
      await waitFor(() => expect(reads).toBe(2));
      await waitFor(() => expect(retry).toHaveAttribute('aria-busy', 'true'));
      expect(retry).toHaveFocus();
      expect(retry).toHaveAttribute('aria-disabled', 'true');
      await user.keyboard('{Enter}');
      expect(reads).toBe(2);
      expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
    } finally {
      release();
      act(() => onlineManager.setOnline(true));
    }
    await waitFor(() => expect(retry).not.toHaveAttribute('aria-disabled', 'true'));
    expect(retry).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(await screen.findByRole('link', { name: 'Synthetic client' })).toBeVisible();
    expect(reads).toBe(3);
  });

  it.each([
    ['en', 'Allow access?', 'Entire server', 'Approve', 'Deny', 'Open request details', 'A separate provider sign-in is required for Synthetic notes.'],
    ['ru', 'Дать доступ?', 'Весь сервер', 'Разрешить', 'Отклонить', 'Открыть заявку', 'Для Synthetic notes отдельно требуется вход у провайдера.'],
    ['es', '¿Permitir el acceso?', 'Servidor completo', 'Permitir', 'Rechazar', 'Ver detalles de la solicitud', 'Synthetic notes requiere un inicio de sesión adicional con el proveedor.'],
  ] as const)('shows the decision, data and actions in %s', async (locale, title, scope, approve, deny, detail, warning) => {
    setLanguage(locale);
    open(space([request('r1', 'Synthetic client')]));
    const decision = within(await screen.findByRole('article'));
    expect(decision.getByRole('heading', { name: title })).toBeInTheDocument();
    expect(decision.getByRole('link', { name: 'Synthetic client' })).toHaveAttribute('href', '/app/grants?agent=Synthetic+client');
    expect(decision.getByRole('link', { name: source.displayName })).toBeInTheDocument();
    expect(decision.getByText('Test Space')).toBeInTheDocument();
    expect(decision.getByText(scope)).toBeInTheDocument();
    await waitFor(() => expect(decision.getByRole('button', { name: approve })).toBeEnabled());
    expect(decision.getByRole('button', { name: deny })).toBeEnabled();
    expect(decision.getByRole('link', { name: detail })).toHaveAttribute('href', '/app/approve/r1');
    expect(decision.getByText(warning)).toBeInTheDocument();
    expect(screen.queryByTestId('pending-waiting-hint')).toBeNull();
    if (locale === 'ru') {
      expect(screen.getByRole('heading', { name: 'Сводка по пространству' })).toBeInTheDocument();
      expect(screen.getByText('Настроить клиент для этого пространства')).toBeInTheDocument();
    }
  });

  it('keeps concurrent decisions and their failures on their original rows', async () => {
    setLanguage('en');
    let finishA!: () => void;
    let finishB!: () => void;
    const waitA = new Promise<void>(resolve => { finishA = resolve; });
    const waitB = new Promise<void>(resolve => { finishB = resolve; });
    const writes: string[] = [];
    server.use(
      http.post('/api/access-requests/a/approve', async () => {
        writes.push('approve-a');
        await waitA;
        return HttpResponse.json({ id: 'grant-a', status: 'Active' });
      }),
      http.post('/api/access-requests/b/deny', async () => {
        writes.push('deny-b');
        await waitB;
        return new HttpResponse(null, { status: 409 });
      }),
    );
    const { user } = open(space([request('a', 'Client A'), request('b', 'Client B')]));
    const [rowA, rowB] = (await screen.findAllByRole('article')).map(article => within(article));
    expect(rowA.getByRole('link', { name: 'Client A' })).toBeInTheDocument();
    expect(rowB.getByRole('link', { name: 'Client B' })).toBeInTheDocument();
    expect(screen.getByTestId('pending-waiting-hint')).toBeInTheDocument();
    await user.click(rowA.getByRole('button', { name: 'Approve' }));
    await waitFor(() => expect(rowA.getByRole('button', { name: 'Deny' })).toBeDisabled());
    await user.click(rowB.getByRole('button', { name: 'Deny' }));
    await waitFor(() => expect(rowB.getByRole('button', { name: 'Approve' })).toBeDisabled());
    expect(writes).toEqual(['approve-a', 'deny-b']);
    finishB();
    expect(await rowB.findByRole('alert')).toHaveTextContent('access denial failed');
    expect(rowB.getByRole('button', { name: 'Deny' })).toBeEnabled();
    expect(rowA.getByRole('button', { name: 'Approve' })).toBeDisabled();
    expect(rowA.queryByRole('alert')).toBeNull();
    finishA();
    expect(await rowA.findByText('Access granted')).toBeInTheDocument();
    expect(rowA.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(rowB.getByRole('button', { name: 'Approve' })).toBeEnabled();
  });

  it('keeps an in-flight decision when the other request disappears after refetch', async () => {
    setLanguage('en');
    const a = request('a', 'Client A');
    const b = request('b', 'Client B');
    let pending = [a, b];
    let releaseA!: () => void;
    let releaseB!: () => void;
    const waitA = new Promise<void>(resolve => { releaseA = resolve; });
    const waitB = new Promise<void>(resolve => { releaseB = resolve; });
    const { user } = open(space(pending));
    server.use(
      http.get('/api/space', () => HttpResponse.json(space(pending))),
      http.post('/api/access-requests/a/approve', async () => {
        await waitA;
        pending = pending.filter(row => row.id.value !== 'a');
        return HttpResponse.json({ id: 'grant-a', status: 'Active' });
      }),
      http.post('/api/access-requests/b/deny', async () => {
        await waitB;
        pending = pending.filter(row => row.id.value !== 'b');
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const [rowA, rowB] = (await screen.findAllByRole('article')).map(article => within(article));
    await user.click(rowA.getByRole('button', { name: 'Approve' }));
    await user.click(rowB.getByRole('button', { name: 'Deny' }));
    await waitFor(() => expect(rowB.getByRole('button', { name: 'Approve' })).toBeDisabled());
    releaseA();
    await waitFor(() => expect(screen.getAllByRole('article')).toHaveLength(1));
    const remaining = within(screen.getByRole('article'));
    expect(remaining.getByRole('heading', { name: 'Allow access?' })).toBeInTheDocument();
    expect(remaining.getByRole('link', { name: 'Client B' })).toBeInTheDocument();
    expect(remaining.getByRole('button', { name: 'Deny' })).toBeDisabled();
    expect(remaining.getByRole('button', { name: 'Approve' })).toBeDisabled();
    releaseB();
    expect(await screen.findByRole('heading', { name: 'No pending access requests' })).toBeInTheDocument();
  });

  it('shows exact identities when names and shortened request IDs collide and approves the selected row', async () => {
    setLanguage('en');
    const a = {
      ...request('same-req-first', 'Shared client'),
      consumerId: { value: 'shared-client-id-a' },
      mcpServerId: { value: 'shared-server-id-a' },
    };
    const b = {
      ...request('same-req-second', 'Shared client'),
      consumerId: { value: 'shared-client-id-b' },
      mcpServerId: { value: 'shared-server-id-b' },
    };
    const writes: string[] = [];
    server.use(
      http.post('/api/access-requests/:requestId/approve', ({ params }) => {
        writes.push(String(params.requestId));
        return HttpResponse.json({ id: 'grant-b', status: 'Active' });
      }),
    );
    const { user, client } = open(space([a, b], [
      { ...source, id: a.mcpServerId },
      { ...source, id: b.mcpServerId },
    ]));
    const [rowA, rowB] = (await screen.findAllByRole('article')).map(article => within(article));
    expect(rowA.getByText(a.consumerId.value)).toBeVisible();
    expect(rowB.getByText(b.consumerId.value)).toBeVisible();
    expect(rowA.getByText(a.mcpServerId.value)).toBeVisible();
    expect(rowB.getByText(b.mcpServerId.value)).toBeVisible();
    expect(rowA.getByText(/same-req-first/)).toBeVisible();
    expect(rowB.getByText(/same-req-second/)).toBeVisible();
    expect(rowB.getByRole('button', { name: 'Approve' })).toHaveAccessibleDescription(/shared-client-id-b.*shared-server-id-b.*same-req-second/);
    expect(screen.getByRole('link', { name: /Check OAuth.*shared-server-id-b/ })).toHaveAttribute('href', '/app/servers/shared-server-id-b');
    await user.click(rowB.getByRole('button', { name: 'Approve' }));
    await waitFor(() => expect(writes).toEqual([b.id.value]));
    expect(client.getMutationCache().getAll()[0].state.variables).toEqual({
      requestId: b.id.value,
      agentLabel: 'Shared client (shared-client-id-b)',
      serverLabel: 'Synthetic notes (shared-server-id-b)',
    });
    expect(rowA.getByRole('button', { name: 'Approve' })).toBeEnabled();
  });

  it.each(['Shared  client', 'Shared \u200bclient'])('disambiguates visually identical clients and servers (%s)', async second => {
    setLanguage('en');
    const firstRow = { ...request('req-one', 'Shared client'), consumerId: { value: 'client-id-a' },
      mcpServerId: { value: 'server-id-a' }, mcpServerDisplayName: 'Café' };
    const secondRow = { ...request('req-two', second), consumerId: { value: 'client-id-b' },
      mcpServerId: { value: 'server-id-b' }, mcpServerDisplayName: 'Cafe\u0301' };
    open(space([firstRow, secondRow], [
      { ...source, id: firstRow.mcpServerId, displayName: firstRow.mcpServerDisplayName },
      { ...source, id: secondRow.mcpServerId, displayName: secondRow.mcpServerDisplayName },
    ]));
    const [a, b] = (await screen.findAllByRole('article')).map(row => within(row));
    expect(a.getByRole('button', { name: 'Approve' })).toHaveAccessibleDescription(/client-id-a.*server-id-a/);
    expect(b.getByRole('button', { name: 'Approve' })).toHaveAccessibleDescription(/client-id-b.*server-id-b/);
  });

  it('shows the exact server ID on the focused request when the inventory contains the same name twice', async () => {
    setLanguage('en');
    const a = request('r1', 'Client');
    open(space([a], [source, { ...source, id: { value: 'other-notes' } }]));
    const row = within(await screen.findByRole('article'));
    expect(row.getByText(source.id.value)).toBeVisible();
    expect(row.getByRole('button', { name: 'Approve' })).toHaveAccessibleDescription(/Synthetic notes.*notes/);
    expect(row.queryByText('Client', { selector: '.request-identity-id' })).toBeNull();
  });

  it('requires opening the request comparison for a changed definition', async () => {
    setLanguage('en');
    open(space([{ ...request('r3', 'Client'), hasDefinitionChange: true }]));
    const row = within(await screen.findByRole('article'));
    expect(row.getByRole('link', { name: 'Compare commands' })).toHaveAttribute('href', '/app/approve/r3');
    expect(row.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(row.queryByRole('button', { name: 'Deny' })).toBeNull();
  });

  it('offers a real catalog entry and runtime setup for a new Space', async () => {
    setLanguage('en');
    open(space([], []));
    expect(await screen.findByRole('heading', { name: 'Connect your first MCP server' })).toBeInTheDocument();
    const catalog = screen.getByRole('link', { name: 'Browse MCP catalog' });
    expect(catalog).toHaveAttribute('href', '/app/catalog');
    expect(screen.getByRole('heading', { name: 'Connect your first runtime' })).toBeInTheDocument();
  });

  it('prioritizes next tasks and preserves the links to current counters with no requests', async () => {
    setLanguage('en');
    open(space([]));
    const heading = await screen.findByRole('heading', { name: 'What to do next' });
    const empty = screen.getByRole('heading', { name: 'No pending access requests' });
    expect(heading.compareDocumentPosition(empty) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(screen.getByRole('link', { name: /Check OAuth/ })).toHaveAttribute('href', '/app/servers/notes');
    expect(screen.getByRole('link', { name: /MCP servers/ })).toHaveAttribute('href', '/app/servers');
    expect(screen.getByRole('link', { name: /Active permissions/ })).toHaveAttribute('href', '/app/grants');
    expect(screen.getByRole('link', { name: /Open sessions/ })).toHaveAttribute('href', '/app/sessions');
    expect(screen.getByRole('link', { name: /Runtimes online/ })).toHaveAttribute('href', '/app/nodes');
    expect(screen.getByRole('button', { name: /Pending requests/ })).toBeInTheDocument();
  });
});

describe('personal request decisions across views', () => {
  function holdResponse() {
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    return { pending, release };
  }

  it.each(['account', 'space'])('ignores a late request detail read after changing %s', async change => {
    setLanguage('en');
    const held = holdResponse();
    const workspace = space([request('r1', 'Original')]);
    let reads = 0;
    const details = (status: string, owner = 'Original') => HttpResponse.json({
      id: 'r1', agentClientId: 'client', agentNodeName: owner, mcpServerId: 'notes',
      mcpServerName: 'Synthetic notes', publisherNodeId: null, publisherNodeName: null,
      status, requestedAt: now,
    });
    server.use(
      http.get('/api/access-requests/r1', async () => {
        const read = ++reads;
        if (read === 1) return details('Pending');
        if (read === 2) {
          await held.pending;
          return details('Approved');
        }
        return details('Pending', 'Second owner');
      }),
      http.post('/api/access-requests/r1/approve', () => HttpResponse.json({ id: 'g', status: 'Active' })),
    );
    const { user, client } = open(workspace);
    try {
      await user.click(await screen.findByRole('link', { name: 'Open request details' }));
      const allow = await screen.findByRole('button', { name: 'Allow access' });
      await waitFor(() => expect(allow).toBeEnabled());
      await user.click(allow);
      await waitFor(() => expect(reads).toBe(2));
      if (change === 'account') {
        server.use(http.get('/api/auth/me', () => HttpResponse.json({
          userId: 'second', displayName: 'Second owner', primaryEmail: 'second@example.test', providers: [],
          pendingEmailChange: null,
        })));
        await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
        expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe('second');
      } else {
        server.use(http.get('/api/space', () => HttpResponse.json({ ...workspace, id: { value: 'second-space' } })));
        await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
        expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.id.value).toBe('second-space');
      }
      // The next viewer can load the same request ID before the previous reply arrives.
      expect(await screen.findByRole('heading', { name: /Second owner/i })).toBeVisible();
      await act(async () => held.release());
      await waitFor(() => expect(client.isFetching()).toBe(0));
      expect(screen.queryByRole('heading', { name: /Request was approved/i })).toBeNull();
      expect(await screen.findByRole('heading', { name: /Second owner/i })).toBeVisible();
    } finally {
      held.release();
    }
  });

  it('keeps a late personal approval out of the public sign-in screen after a 401', async () => {
    setLanguage('en');
    const held = holdResponse();
    let submitted = false;
    const { user, client } = open(space([request('r1', 'Original owner')]));
    const { Toaster } = await import('@/components/ui/sonner');
    render(<Toaster theme="light" position="bottom-right" />);
    const receipt = vi.spyOn(toast, 'success');
    server.use(http.post('/api/access-requests/r1/approve', async () => {
      submitted = true;
      await held.pending;
      return HttpResponse.json({ id: 'g', status: 'Active' });
    }));
    try {
      const approve = await screen.findByRole('button', { name: 'Approve' });
      await waitFor(() => expect(approve).toBeEnabled());
      await user.click(approve);
      await waitFor(() => expect(submitted).toBe(true));
      server.use(http.get('/api/space', () => new HttpResponse(null, { status: 401 })));
      await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
      const title = await screen.findByRole('heading', { name: 'Sign in to Korat' });
      expect(title).toBeVisible();
      await act(async () => held.release());
      await waitFor(() => expect(client.isMutating()).toBe(0));
      expect(title).toBeVisible();
      expect(screen.queryAllByText(/Original owner/)).toHaveLength(0);
      expect(receipt).not.toHaveBeenCalled();
    } finally {
      held.release();
      receipt.mockRestore();
    }
  });

  function heldPost() {
    let release!: () => void;
    const held = new Promise<void>(resolve => { release = resolve; });
    const writes: string[] = [];
    server.use(http.post('/api/access-requests/r1/:action', async ({ params }) => {
      writes.push(String(params.action));
      if (writes.length === 1) {
        await held;
        return new HttpResponse(null, { status: 409 });
      }
      return HttpResponse.json({});
    }));
    return { writes, release };
  }

  const button = (action: string) => screen.getByRole('button', { name: action });
  const overview = () => within(screen.getByRole('navigation')).getByRole('link', { name: /^Overview/ });

  it.each(['403', 'paused', 'Activity'])('keeps both buttons locked through %s and shows only the latest result', async interruption => {
    setLanguage('en');
    const { writes, release } = heldPost();
    const { user, client } = open(space([request('r1', 'Synthetic client')]));
    const action = interruption === 'Activity' ? 'Approve' : 'Deny';
    const other = action === 'Deny' ? 'Approve' : 'Deny';
    try {
      await waitFor(() => expect(button(action)).toBeEnabled());
      await user.click(button(action));
      await waitFor(() => expect(writes).toEqual([action.toLowerCase()]));
      if (interruption === 'Activity') {
        await user.click(screen.getByRole('link', { name: 'Activity' }));
        await waitFor(() => expect(screen.queryByRole('article')).toBeNull());
        await user.click(overview());
      } else {
        if (interruption === '403') {
          server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 }), { once: true }));
        } else {
          act(() => onlineManager.setOnline(false));
        }
        await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
        await waitFor(() => expect(screen.queryByRole('article')).toBeNull());
        if (interruption === '403') await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
        else act(() => onlineManager.setOnline(true));
      }
      expect(await screen.findByRole('button', { name: action })).toBeDisabled();
      expect(button(other)).toBeDisabled();
      await user.click(button(other));
      expect(client.isMutating()).toBe(1);
      expect(writes).toEqual([action.toLowerCase()]);
      await act(async () => release());
      const row = within(screen.getByRole('article'));
      expect(await row.findByRole('alert')).toBeVisible();
      expect(button(other)).toBeEnabled();
      await user.click(button(other));
      await waitFor(() => expect(row.queryByRole('button', { name: action })).toBeNull());
      expect(writes).toEqual([action.toLowerCase(), other.toLowerCase()]);
      expect(row.queryByRole('alert')).toBeNull();
      // The fixture deliberately still returns the same Pending row after the successful retry.
      await user.click(screen.getByRole('link', { name: 'Activity' }));
      await waitFor(() => expect(screen.queryByRole('article')).toBeNull());
      await user.click(overview());
      expect(await screen.findByRole('article')).toBeVisible();
      expect(screen.queryByRole('button', { name: action })).toBeNull();
    } finally {
      act(() => onlineManager.setOnline(true));
      await act(async () => release());
      await waitFor(() => expect(client.isMutating()).toBe(0));
    }
  });

  it.each([true, false])('shares the pending decision with the detail page (started on detail: %s)', async startOnDetail => {
    setLanguage('en');
    const { writes, release } = heldPost();
    server.use(http.get('/api/access-requests/r1', () => HttpResponse.json({
      id: 'r1', agentClientId: 'client', agentNodeName: 'Synthetic client', mcpServerId: 'notes',
      mcpServerName: 'Synthetic notes', publisherNodeId: null, publisherNodeName: null,
      status: 'Pending', requestedAt: now,
    })));
    const { user, client } = open(space([request('r1', 'Synthetic client')]));
    const detail = () => screen.getByRole('link', { name: 'Open request details' });
    try {
      await screen.findByRole('article');
      if (startOnDetail) await user.click(detail());
      const approve = startOnDetail ? 'Allow access' : 'Approve';
      await waitFor(() => expect(button(approve)).toBeEnabled());
      await user.click(button(approve));
      await waitFor(() => expect(writes).toEqual(['approve']));
      if (startOnDetail) await user.click(overview());
      else await user.click(detail());
      expect(await screen.findByRole('button', { name: startOnDetail ? 'Approve' : 'Allow access' })).toBeDisabled();
      expect(button('Deny')).toBeDisabled();
      await user.click(button('Deny'));
      expect(client.isMutating()).toBe(1);
      expect(writes).toEqual(['approve']);
      await act(async () => release());
      await waitFor(() => expect(button('Deny')).toBeEnabled());
    } finally {
      await act(async () => release());
      await waitFor(() => expect(client.isMutating()).toBe(0));
    }
  });

  it.each(['account', 'space'])('isolates the same request ID after switching %s while the first decision is pending', async change => {
    setLanguage('en');
    const { writes, release } = heldPost();
    const workspace = space([request('r1', 'Synthetic client')]);
    const { user, client } = open(workspace);
    const errorToast = vi.spyOn(toast, 'error');
    try {
      await waitFor(() => expect(button('Deny')).toBeEnabled());
      await user.click(button('Deny'));
      await waitFor(() => expect(writes).toEqual(['deny']));
      if (change === 'account') {
        server.use(http.get('/api/auth/me', () => HttpResponse.json({
          userId: 'second-owner', displayName: 'Second owner', email: 'other@example.test', providers: [],
        })));
        await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
      } else {
        server.use(http.get('/api/space', () => HttpResponse.json({ ...workspace, id: { value: 'second-space' } })));
        await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
      }
      await waitFor(() => expect(button('Approve')).toBeEnabled());
      await user.click(button('Approve'));
      expect(await screen.findByRole('heading', { name: 'Access granted' })).toBeVisible();
      await act(async () => release());
      await waitFor(() => expect(client.isMutating()).toBe(0));
      expect(writes).toEqual(['deny', 'approve']);
      expect(screen.getByRole('heading', { name: 'Access granted' })).toBeVisible();
      expect(within(screen.getByRole('article')).queryByRole('alert')).toBeNull();
      expect(errorToast).not.toHaveBeenCalled();
    } finally {
      errorToast.mockRestore();
      await act(async () => release());
      await waitFor(() => expect(client.isMutating()).toBe(0));
    }
  });

  it('keeps only the pending decision alive when unused rows are garbage-collected', async () => {
    setLanguage('en');
    const { writes, release } = heldPost();
    const { user, client } = open(space([request('r1', 'Synthetic client'), request('r2', 'Other client')]));
    const prefix = ['personal-request-decision'];
    client.setQueryDefaults(prefix, { gcTime: 0 });
    const records = () => client.getQueryCache().findAll({ queryKey: prefix });
    try {
      const [first, second] = (await screen.findAllByRole('article')).map(row => within(row));
      await waitFor(() => expect(first.getByRole('button', { name: 'Deny' })).toBeEnabled());
      expect(second.getByRole('button', { name: 'Deny' })).toBeEnabled();
      await user.click(first.getByRole('button', { name: 'Deny' }));
      await waitFor(() => expect(writes).toEqual(['deny']));
      await user.click(screen.getByRole('link', { name: 'Activity' }));
      await waitFor(() => expect(records().map(query => query.queryKey.at(-1))).toEqual(['r1']));
      await user.click(overview());
      const [restored, other] = (await screen.findAllByRole('article')).map(row => within(row));
      expect(restored.getByRole('button', { name: 'Approve' })).toBeDisabled();
      expect(other.getByRole('button', { name: 'Approve' })).toBeEnabled();
      await user.click(screen.getByRole('link', { name: 'Activity' }));
      await waitFor(() => expect(screen.queryByRole('article')).toBeNull());
      await act(async () => release());
      await waitFor(() => expect(records()).toHaveLength(0));
    } finally {
      await act(async () => release());
      await waitFor(() => expect(client.isMutating()).toBe(0));
    }
  });
});
