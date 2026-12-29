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

function open(
  initialSpace: SpaceDto | (() => Response | Promise<Response>),
  account?: () => Response | Promise<Response>,
  autoRetry = false,
  strict = false,
) {
  const queries = strict ? { staleTime: 4000, retry: 1, refetchOnWindowFocus: true }
    : { staleTime: 4000, ...(autoRetry ? { retry: 1, retryDelay: 0 } : { retry: false }) };
  const client = new QueryClient({ defaultOptions: { queries } });
  const router = createRouter({ routeTree, history: createMemoryHistory({ initialEntries: ['/app/'] }), basepath: '/app' });
  server.use(
    http.get('/api/auth/me', account ?? (() => HttpResponse.json({
      userId: 'test-owner', displayName: 'Test owner', email: 'owner@example.test', providers: [],
      pendingEmailChange: null,
    }))),
    http.get('/api/version', () => HttpResponse.json({})),
    http.get('/api/space', () => typeof initialSpace === 'function' ? initialSpace() : HttpResponse.json(initialSpace)),
    // Legacy definitions are absent, but each visible pending request still has a detail row.
    http.get('/api/access-requests', () => HttpResponse.json(
      (client.getQueryData<SpaceDto>(queryKeys.space.all)?.pendingAccessRequests ?? []).map(({ id }) => ({ id })),
    )),
    http.get('/downloads/v1/manifest.json', () => new HttpResponse(null, { status: 404 })),
  );
  const result = render(<ThemeProvider><QueryClientProvider client={client}>
    <RouterProvider router={router} />
  </QueryClientProvider></ThemeProvider>, { reactStrictMode: strict });
  return { ...result, user: userEvent.setup(), client, router };
}

const viewerA = '1100000011114111a111111111111111';
const viewerB = '2200000011114111a111111111111111';

function profile(userId: string) {
  return HttpResponse.json<MeDto>({
    userId, displayName: userId === viewerA ? 'First owner' : 'Second owner',
    primaryEmail: 'owner@example.test', providers: [], pendingEmailChange: null,
  });
}

function viewerSpace(viewerId: string, pending: AccessRequestSummaryDto[], id?: string): SpaceDto & { viewerId: string } {
  return {
    ...space(pending), viewerId,
    id: { value: id ?? (viewerId === viewerA ? 'first-space' : 'second-space') },
    displayName: viewerId === viewerA ? 'First workspace' : 'Second workspace',
  };
}

function expectHiddenWorkspace(count: number) {
  expect(screen.queryByTitle('First workspace')).toBeNull();
  expect(screen.queryByTitle('Second workspace')).toBeNull();
  expect(screen.queryAllByRole('article')).toHaveLength(0);
  expect(screen.queryAllByRole('button', { name: 'Approve' })).toHaveLength(0);
  expect(screen.queryAllByRole('button', { name: 'Deny' })).toHaveLength(0);
  expect(screen.queryByTitle(`${count} pending access requests`)).toBeNull();
  expect(screen.queryByRole('button', { name: new RegExp(`Pending requests.*\\b${count}\\b`) })).toBeNull();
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
    await waitFor(() => expect(screen.getByRole('button', { name: 'Approve' })).toBeEnabled());
    expect(screen.getByRole('button', { name: 'Deny' })).toBeEnabled();
    expect(screen.queryByText(message)).toBeNull();
    expect(writes).toEqual([]);
  });

  it.each(['viewer', 'legacy'])('hides a cached decision after a failed account refresh and keeps the original write pending on retry (%s)', async mode => {
    setLanguage('en');
    const compact = mode === 'viewer';
    vi.stubGlobal('matchMedia', (media: string) => ({
      matches: compact && media === '(max-width: 719px)', addEventListener: vi.fn(), removeEventListener: vi.fn(),
    }));
    const workspace = viewerSpace(viewerA, [request('r1', 'Personal client')]);
    const mock = mode === 'legacy' ? { ...workspace, viewerId: undefined } : workspace;
    const { user, client } = open(mock, () => profile(viewerA));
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
      const nav = screen.getByRole('navigation', { name: compact ? 'Mobile navigation' : 'Main' });
      expect(within(nav).getByTitle('1 pending access requests')).toBeVisible();
      expect(screen.getByRole('button', { name: /Pending requests.*1/ })).toBeVisible();
      await user.click(deny);
      await waitFor(() => expect(writes).toEqual(['deny']));
      server.use(http.get('/api/auth/me', () => new HttpResponse(null, { status: 503 }), { once: true }));
      await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
      await screen.findByText('Could not check your account for service requests.');
      const retry = screen.getByRole('button', { name: 'Retry' });
      expect(screen.queryByRole('link', { name: 'Personal client' })).toBeNull();
      expectHiddenWorkspace(1);
      await user.click(retry);
      expect(await screen.findByRole('button', { name: 'Approve' })).toBeDisabled();
      expect(screen.getByRole('button', { name: 'Deny' })).toBeDisabled();
      expect(screen.getByText('Denying…')).toBeVisible();
      expect(writes).toEqual(['deny']);
    } finally {
      release();
      vi.unstubAllGlobals();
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
    expect(await screen.findByRole('button', { name: /Pending requests/ })).toBeInTheDocument();
  });
});

describe('personal request decisions across views', () => {
  function holdResponse() {
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    return { pending, release };
  }

  it('reads the new server definition before approving a reused request ID in a replacement space', async () => {
    setLanguage('en');
    const previous = viewerSpace(viewerA, [request('r1', 'Earlier client')]);
    const replacement = viewerSpace(viewerA, [request('r1', 'New client')], 'replacement-space');
    const { client, user } = open(previous, () => profile(viewerA));
    const oldUrl = 'https://earlier.example.test/mcp';
    const newUrl = 'https://replacement.example.test/mcp';
    const second = holdResponse();
    const approvals: unknown[] = [];
    const definitionRow = (digest: string, remoteUrl: string) => ({
      id: { value: 'r1' },
      definition: { digest, remoteUrl, transport: 'http_cloud' },
    });
    server.use(http.get('/api/access-requests', () => HttpResponse.json([definitionRow('earlier', oldUrl)])));
    try {
      expect(await screen.findByText(oldUrl)).toBeVisible();
      expect(screen.getByRole('button', { name: 'Approve' })).toBeEnabled();
      server.use(
        http.get('/api/space', () => HttpResponse.json(replacement)),
        http.get('/api/access-requests', async () => {
          await second.pending;
          return HttpResponse.json([definitionRow('replacement', newUrl)]);
        }),
        http.post('/api/access-requests/r1/approve', async ({ request }) => {
          approvals.push(await request.json());
          return HttpResponse.json({ id: 'g', status: 'Active' });
        }),
      );
      await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
      expect(await screen.findByRole('link', { name: 'New client' })).toBeVisible();
      expect(screen.queryByText(oldUrl)).toBeNull();
      const approve = screen.getByRole('button', { name: 'Approve' });
      expect(approve).toBeDisabled();
      await user.click(approve);
      expect(approvals).toEqual([]);
      await act(async () => second.release());
      expect(await screen.findByText(newUrl)).toBeVisible();
      expect(approve).toBeEnabled();
      await user.click(approve);
      await waitFor(() => expect(approvals).toEqual([{ definitionDigest: 'replacement' }]));
    } finally {
      second.release();
    }
  });

  function restoreTab(event: 'pageshow' | 'visibilitychange' = 'pageshow') {
    if (event === 'pageshow') {
      act(() => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true })));
      return;
    }
    const visibility = vi.spyOn(document, 'visibilityState', 'get');
    try {
      visibility.mockReturnValue('hidden');
      act(() => document.dispatchEvent(new Event('visibilitychange')));
      visibility.mockReturnValue('visible');
      act(() => document.dispatchEvent(new Event('visibilitychange')));
    } finally {
      visibility.mockRestore();
    }
  }

  it.each(['replacement owner', 'replacement Space', 'same Space with updated requests'].flatMap(scope =>
    ['space first', 'profile first'].flatMap(order =>
      (['pageshow', 'visibilitychange'] as const).map(event => ({ scope, order, event })),
    ),
  ))('never reinstates old request links on Servers after $event ($order, $scope)', async ({ scope, order, event }) => {
    setLanguage('en');
    const previous = viewerSpace(viewerA, [request('r1', 'Earlier client')]);
    const nextOwner = scope === 'replacement owner' ? viewerB : viewerA;
    const next = viewerSpace(nextOwner, [request('r2', 'Updated client'), request('r3', 'Third client')],
      scope === 'same Space with updated requests' ? previous.id.value : 'replacement-space');
    const { user, client } = open(previous, () => profile(viewerA), true, true);
    const freshProfile = holdResponse();
    const freshSpace = holdResponse();
    const writes: string[] = [];
    const oldLink = 'a[href="/app/approve/r1"]';
    const oldBadge = '[title="1 pending access requests"]';
    const staleNodes: string[] = [];
    const isStale = () => !!document.querySelector(`${oldLink}, ${oldBadge}`)
      || document.body.textContent?.includes('Earlier client');
    const observeRequests = new MutationObserver(records => {
      if (isStale()) staleNodes.push('old request or badge in document');
      for (const record of records) {
        for (const node of record.addedNodes) {
          if (node.textContent?.includes('Earlier client')) staleNodes.push('old client label added');
          if (node instanceof Element && (node.matches(`${oldLink}, ${oldBadge}`)
            || node.querySelector(`${oldLink}, ${oldBadge}`))) staleNodes.push('old request link or badge added');
        }
      }
    });
    try {
      await waitFor(() => expect(button('Approve')).toBeEnabled());
      await user.click(within(screen.getByRole('navigation')).getByRole('link', { name: 'Servers' }));
      await waitFor(() => expect(client.isFetching()).toBe(0));
      expect(document.querySelector(oldLink)).toBeInTheDocument();
      server.use(
        http.get('/api/space', async () => { await freshSpace.pending; return HttpResponse.json(next); }),
        http.get('/api/auth/me', async () => { await freshProfile.pending; return profile(nextOwner); }),
        http.post('/api/access-requests/:id/:action', ({ params }) => {
          writes.push(String(params.action));
          return HttpResponse.json({});
        }),
      );
      restoreTab(event);
      await waitFor(() => {
        expect(client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('fetching');
        expect(client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('fetching');
        expect(isStale()).toBe(false);
      });
      observeRequests.observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['title', 'href'] });
      const profileFirst = order === 'profile first';
      const [first, second] = profileFirst ? [freshProfile, freshSpace] : [freshSpace, freshProfile];
      const firstKey = profileFirst ? queryKeys.auth.me() : queryKeys.space.all;
      first.release();
      await waitFor(() => expect(client.getQueryState(firstKey)?.fetchStatus).toBe('idle'));
      expect(isStale()).toBe(false);

      second.release();
      await waitFor(() => {
        expect(client.isFetching()).toBe(0);
        expect(document.body.textContent).toContain('Updated client');
        expect(document.querySelector('a[href="/app/approve/r2"]')).toBeInTheDocument();
        expect(screen.getByTitle('2 pending access requests')).toBeVisible();
      });
      expect(isStale()).toBe(false);
      expect(staleNodes).toEqual([]);
      expect(writes).toEqual([]);
    } finally {
      observeRequests.disconnect();
      freshProfile.release();
      freshSpace.release();
    }
  });

  it('removes an already displayed personal receipt when another viewer opens the workspace', async () => {
    setLanguage('en');
    const a = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const b = viewerSpace(viewerB, [request('r1', 'Second owner client')]);
    const heldProfile = holdResponse();
    const { user, client } = open(a, () => profile(viewerA));
    server.use(http.post('/api/access-requests/r1/approve', () => HttpResponse.json({ id: 'g', status: 'Active' })));
    const receipt = /access approved · First owner client → Synthetic notes · /;
    try {
      const approve = await screen.findByRole('button', { name: 'Approve' });
      await waitFor(() => expect(approve).toBeEnabled());
      await user.click(approve);
      expect(await screen.findByText(receipt)).toBeVisible();
      await waitFor(() => expect(client.isFetching()).toBe(0));
      server.use(
        http.get('/api/space', () => HttpResponse.json(b)),
        http.get('/api/auth/me', async () => {
          await heldProfile.pending;
          return profile(viewerB);
        }),
      );
      await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
      await waitFor(() => expectHiddenWorkspace(1));
      expect(screen.queryByText(receipt)).toBeNull();

      await act(async () => heldProfile.release());
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      // A newly mounted toaster must not bring the previous account's receipt back.
      expect(screen.queryByText(receipt)).toBeNull();
      await waitFor(() => expect(button('Approve')).toBeEnabled());
    } finally {
      heldProfile.release();
    }
  });

  it.each(['manual', 'automatic'])('re-reads a cold legacy workspace on %s profile retry', async mode => {
    setLanguage('en');
    const a = { ...viewerSpace(viewerA, [request('r1', 'First owner client'), request('r2', 'First owner other client')]), viewerId: undefined };
    const b = { ...viewerSpace(viewerB, [request('r1', 'Second owner client')]), viewerId: undefined };
    const heldSpace = holdResponse();
    let profileReads = 0;
    let replacementRead = false;
    const { user, client } = open(async () => {
      if (profileReads === 0) return HttpResponse.json(a);
      replacementRead = true;
      await heldSpace.pending;
      return HttpResponse.json(b);
    }, () => ++profileReads === 1 ? new HttpResponse(null, { status: 503 }) : profile(viewerB), mode === 'automatic');
    try {
      if (mode === 'manual') {
        const retry = await screen.findByRole('button', { name: 'Retry' });
        expectHiddenWorkspace(2);
        await user.click(retry);
      }
      await waitFor(() => expect(replacementRead).toBe(true));
      expect(profileReads).toBe(2);
      expectHiddenWorkspace(2);
      await act(async () => heldSpace.release());
      // A new Space remounts the shell. Inspect the settled link, not a node
      // captured just before that remount.
      await waitFor(() => {
        expect(client.isFetching()).toBe(0);
        expect(screen.getByRole('link', { name: 'Second owner client' })).toBeVisible();
      });
      expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(viewerB);
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();
      expect(screen.getByTitle('Second workspace')).toBeVisible();
      await waitFor(() => expect(button('Approve')).toBeEnabled());
    } finally {
      heldSpace.release();
    }
  });

  it.each(['viewer', 'legacy'])('reconciles a cold profile when the workspace changes during its first read (%s)', async mode => {
    setLanguage('en');
    const a = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const b = viewerSpace(viewerB, [request('r2', 'Second owner client')]);
    const workspaceA = mode === 'legacy' ? { ...a, viewerId: undefined } : a;
    const workspaceB = mode === 'legacy' ? { ...b, viewerId: undefined } : b;
    const first = holdResponse();
    const second = holdResponse();
    let profileReads = 0;
    const { client } = open(workspaceA, async () => {
      if (++profileReads === 1) {
        await first.pending;
        return profile(viewerA);
      }
      await second.pending;
      return profile(viewerB);
    });
    try {
      await waitFor(() => expect(profileReads).toBe(1));
      expect(client.getQueryData(queryKeys.auth.me())).toBeUndefined();
      server.use(http.get('/api/space', () => HttpResponse.json(workspaceB)));
      await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
      expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.id).toEqual(workspaceB.id);
      expect(screen.queryByRole('link', { name: 'Second owner client' })).toBeNull();
      await act(async () => first.release());
      await waitFor(() => expect(profileReads).toBe(2));
      expectHiddenWorkspace(1);
      await act(async () => second.release());
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(viewerB);
      expect(screen.getByTitle('Second workspace')).toBeVisible();
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();
      await waitFor(() => expect(button('Approve')).toBeEnabled());
    } finally {
      first.release();
      second.release();
    }
  });

  it.each(['overview', 'detail'])('disables both actions during a same-viewer profile refresh in %s', async view => {
    setLanguage('en');
    const workspace = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const heldProfile = holdResponse();
    const { user, client } = open(workspace, () => profile(viewerA));
    const writes: string[] = [];
    let profileRead = false;
    try {
      await waitFor(() => expect(button('Approve')).toBeEnabled());
      await waitFor(() => expect(client.isFetching()).toBe(0));
      server.use(
        http.get('/api/auth/me', async () => {
          profileRead = true;
          await heldProfile.pending;
          return profile(viewerA);
        }),
        http.get('/api/access-requests/r1', () => HttpResponse.json({
          id: 'r1', agentClientId: 'client', agentNodeName: 'First owner client', mcpServerId: 'notes',
          mcpServerName: 'Synthetic notes', publisherNodeId: null, publisherNodeName: null,
          consumerId: 'client', status: 'Pending', requestedAt: now,
        })),
        http.post('/api/access-requests/r1/:action', ({ params }) => {
          writes.push(String(params.action));
          return HttpResponse.json({ id: 'g', status: 'Active' });
        }),
      );
      if (view === 'detail') {
        // Mark the profile stale without fetching until a new detail consumer mounts.
        await act(() => client.invalidateQueries({ queryKey: queryKeys.auth.me(), refetchType: 'none' }));
        await user.click(screen.getByRole('link', { name: 'Open request details' }));
      } else {
        await act(async () => { void client.refetchQueries({ queryKey: queryKeys.auth.me() }); });
      }
      const allow = await screen.findByRole('button', { name: view === 'detail' ? 'Allow access' : 'Approve' });
      await waitFor(() => expect(profileRead).toBe(true));
      expect(client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('fetching');
      expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(viewerA);
      await waitFor(() => expect(allow).toBeDisabled());
      expect(button('Deny')).toBeDisabled();
      await user.click(allow);
      await user.click(button('Deny'));
      expect(writes).toEqual([]);
      expect(client.getMutationCache().getAll()).toHaveLength(0);

      await act(async () => heldProfile.release());
      await waitFor(() => expect(allow).toBeEnabled());
      expect(button('Deny')).toBeEnabled();
      await user.click(allow);
      await waitFor(() => expect(writes).toEqual(['approve']));
      await waitFor(() => expect(client.isMutating()).toBe(0));
      expect(writes).toEqual(['approve']);
    } finally {
      heldProfile.release();
    }
  });

  it('rechecks the viewer on a click before the new workspace has rendered', async () => {
    setLanguage('en');
    const writes: string[] = [];
    server.use(http.post('/api/access-requests/:id/:action', ({ params }) => {
      writes.push(String(params.action));
      return HttpResponse.json({});
    }));
    const workspace = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const { client } = open(workspace, () => profile(viewerA));
    const approve = await screen.findByRole('button', { name: 'Approve' });
    await waitFor(() => expect(approve).toBeEnabled());
    // Even with the same Space and request IDs the viewer must still match.
    await act(async () => {
      client.setQueryData(queryKeys.space.all, { ...workspace, viewerId: viewerB });
      approve.click();
    });
    await waitFor(() => expectHiddenWorkspace(1));
    expect(client.getMutationCache().getAll()).toHaveLength(0);
    expect(writes).toEqual([]);
  });

  it('keeps the shell closed if the replacement workspace fails and supports keyboard retry', async () => {
    setLanguage('en');
    const a = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const b = viewerSpace(viewerB, [request('r1', 'Second owner client')]);
    const { client, user } = open(a, () => profile(viewerA));
    expect(await screen.findByRole('link', { name: 'First owner client' })).toBeVisible();
    let attempts = 0;
    server.use(
      http.get('/api/auth/me', () => profile(viewerB)),
      http.get('/api/space', () => ++attempts < 3
        ? new HttpResponse(null, { status: 403 }) : HttpResponse.json(b)),
    );
    await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
    await screen.findByRole('heading', { name: 'Could not load space', level: 1 });
    const retry = screen.getByRole('button', { name: 'Retry' });
    expectHiddenWorkspace(1);
    await user.click(retry);
    await waitFor(() => expect(attempts).toBe(2));
    await waitFor(() => expect(retry).toHaveAttribute('aria-busy', 'false'));
    expectHiddenWorkspace(1);
    expect(retry).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
    expect(attempts).toBe(3);
  });

  it('hides the old workspace through a manual account Retry and unlocks a fresh request of the same ID', async () => {
    setLanguage('en');
    const workspaceA = viewerSpace(viewerA, [request('r1', 'First owner client'), request('r2', 'First owner other client')]);
    const workspaceB = viewerSpace(viewerB, [request('r1', 'Second owner client')]);
    const heldSpace = holdResponse();
    const { writes, release } = heldPost();
    const { user, client } = open(workspaceA, () => profile(viewerA));
    let replacementRead = false;
    try {
      const first = await screen.findByRole('link', { name: 'First owner client' });
      const row = within(first.closest('article')!);
      await waitFor(() => expect(row.getByRole('button', { name: 'Deny' })).toBeEnabled());
      expect(screen.getByTitle('First workspace')).toBeVisible();
      expect(screen.getByTitle('2 pending access requests')).toBeVisible();
      await user.click(row.getByRole('button', { name: 'Deny' }));
      await waitFor(() => expect(writes).toEqual(['deny']));
      expect(row.getByRole('button', { name: 'Approve' })).toBeDisabled();

      server.use(http.get('/api/auth/me', () => new HttpResponse(null, { status: 503 }), { once: true }));
      await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
      await screen.findByText('Could not check your account for service requests.');
      const retry = screen.getByRole('button', { name: 'Retry' });
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();

      server.use(
        http.get('/api/auth/me', () => profile(viewerB)),
        http.get('/api/space', async () => {
          replacementRead = true;
          await heldSpace.pending;
          return HttpResponse.json(workspaceB);
        }),
      );
      await user.click(retry);
      await waitFor(() => expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(viewerB));
      await waitFor(() => expectHiddenWorkspace(2));
      expect(writes).toEqual(['deny']);
      // The ordinary Retry must recover without waiting for the periodic space poll.
      await waitFor(() => expect(replacementRead).toBe(true));
      expectHiddenWorkspace(2);

      await act(async () => heldSpace.release());
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      expect(screen.getByTitle('Second workspace')).toBeVisible();
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();
      await waitFor(() => expect(button('Approve')).toBeEnabled());
      await user.click(button('Approve'));
      expect(await screen.findByRole('heading', { name: 'Access granted' })).toBeVisible();
      await act(async () => release());
      await waitFor(() => expect(client.isMutating()).toBe(0));
      expect(writes).toEqual(['deny', 'approve']);
      expect(screen.getByRole('heading', { name: 'Access granted' })).toBeVisible();
      expect(screen.queryByRole('alert')).toBeNull();
    } finally {
      heldSpace.release();
      release();
      await waitFor(() => expect(client.isMutating()).toBe(0));
    }
  });

  it.each(['viewer', 'legacy'])('waits for a fresh workspace when profile changes first (%s)', async mode => {
    setLanguage('en');
    const a = viewerSpace(viewerA, [request('r1', 'First owner client'), request('r2', 'First owner other client')]);
    const b = viewerSpace(viewerB, [request('r1', 'Second owner client')]);
    // Older servers omit viewerId. Their previous data still cannot be reused
    // once a different account has been observed.
    const workspaceA = mode === 'legacy' ? { ...a, viewerId: undefined } : a;
    const workspaceB = mode === 'legacy' ? { ...b, viewerId: undefined } : b;
    const heldSpace = holdResponse();
    const { client } = open(workspaceA, () => profile(viewerA));
    let replacementRead = false;
    try {
      expect(await screen.findByRole('link', { name: 'First owner client' })).toBeVisible();
      expect(screen.getByTitle('2 pending access requests')).toBeVisible();
      expect(screen.getByRole('button', { name: /Pending requests.*2/ })).toBeVisible();
      server.use(
        http.get('/api/auth/me', () => profile(viewerB)),
        http.get('/api/space', async () => {
          replacementRead = true;
          await heldSpace.pending;
          return HttpResponse.json(workspaceB);
        }),
      );
      await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
      await waitFor(() => expectHiddenWorkspace(2));
      await waitFor(() => expect(replacementRead).toBe(true));
      expectHiddenWorkspace(2);
      await act(async () => heldSpace.release());
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      expect(screen.getByTitle('Second workspace')).toBeVisible();
      await waitFor(() => expect(button('Approve')).toBeEnabled());
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();
      expect(screen.getByTitle('1 pending access requests')).toBeVisible();
    } finally {
      heldSpace.release();
    }
  });

  it('does not accept an earlier workspace response that finishes after the new profile is known', async () => {
    setLanguage('en');
    const workspaceA = viewerSpace(viewerA, [request('r1', 'First owner client'), request('r2', 'First owner other client')]);
    const workspaceB = viewerSpace(viewerB, [request('r1', 'Second owner client')]);
    const heldOldSpace = holdResponse();
    const heldNewSpace = holdResponse();
    const { client } = open(workspaceA, () => profile(viewerA));
    let oldRead = false;
    let newRead = false;
    try {
      expect(await screen.findByRole('link', { name: 'First owner client' })).toBeVisible();
      server.use(http.get('/api/space', async () => {
        newRead = true;
        await heldNewSpace.pending;
        return HttpResponse.json(workspaceB);
      }));
      server.use(http.get('/api/space', async () => {
        oldRead = true;
        await heldOldSpace.pending;
        return HttpResponse.json(workspaceA);
      }, { once: true }));
      let previousRead!: Promise<void>;
      await act(async () => {
        previousRead = client.refetchQueries({ queryKey: queryKeys.space.all });
      });
      await waitFor(() => expect(oldRead).toBe(true));

      server.use(http.get('/api/auth/me', () => profile(viewerB)));
      await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
      await waitFor(() => expectHiddenWorkspace(2));
      await act(async () => heldOldSpace.release());
      await waitFor(() => expect(newRead).toBe(true));
      expectHiddenWorkspace(2);
      await act(async () => { heldNewSpace.release(); await previousRead; });
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      expect(screen.getByTitle('Second workspace')).toBeVisible();
      await waitFor(() => expect(button('Approve')).toBeEnabled());
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();
    } finally {
      heldOldSpace.release();
      heldNewSpace.release();
    }
  });

  it.each(['viewer', 'legacy'])('waits for a matching profile when the new workspace arrives first (%s)', async mode => {
    setLanguage('en');
    const a = viewerSpace(viewerA, [request('r1', 'First owner client'), request('r2', 'First owner other client')]);
    const b = viewerSpace(viewerB, [request('r1', 'Second owner client')]);
    const workspaceA = mode === 'legacy' ? { ...a, viewerId: undefined } : a;
    const workspaceB = mode === 'legacy' ? { ...b, viewerId: undefined } : b;
    const heldProfile = holdResponse();
    const { client } = open(workspaceA, () => profile(viewerA));
    let profileRead = false;
    try {
      expect(await screen.findByRole('link', { name: 'First owner client' })).toBeVisible();
      expect(screen.getByTitle('2 pending access requests')).toBeVisible();
      server.use(
        http.get('/api/space', () => HttpResponse.json(workspaceB)),
        http.get('/api/auth/me', async () => {
          profileRead = true;
          await heldProfile.pending;
          return profile(viewerB);
        }),
      );
      await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
      expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.id).toEqual(workspaceB.id);
      expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).not.toBe(viewerB);
      await waitFor(() => expect(profileRead).toBe(true));
      await waitFor(() => expectHiddenWorkspace(2));
      expect(screen.queryByTitle('1 pending access requests')).toBeNull();
      expect(screen.queryByRole('button', { name: /Pending requests.*1/ })).toBeNull();
      await act(async () => heldProfile.release());
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      expect(screen.getByTitle('Second workspace')).toBeVisible();
      await waitFor(() => expect(button('Approve')).toBeEnabled());
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();
    } finally {
      heldProfile.release();
    }
  });

  it.each([
    ['visibilitychange', 'legacy', false],
    ['pageshow', 'viewer', false],
    ['pageshow', 'legacy', true],
    ['visibilitychange', 'viewer', true],
  ] as const)('restarts a pending Space read on %s (%s, retry=%s)', async (event, mode, retry) => {
    setLanguage('en');
    const a = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const b = viewerSpace(viewerB, [request('r2', 'Second owner client')]);
    const format = (data: SpaceDto) => mode === 'legacy' ? { ...data, viewerId: undefined } : data;
    const before = holdResponse();
    const after = holdResponse();
    const initialRead = retry ? 2 : 1;
    let reads = 0;
    const { user, client } = open(async () => {
      const attempt = ++reads;
      if (attempt < initialRead) return new HttpResponse(null, { status: 403 });
      if (attempt === initialRead) {
        await before.pending;
        return HttpResponse.json(format(a));
      }
      await after.pending;
      return HttpResponse.json(format(b));
    }, () => profile(viewerB));
    try {
      const retryButton = retry ? await screen.findByRole('button', { name: 'Retry' }) : null;
      if (retryButton) await user.click(retryButton);
      await waitFor(() => expect(reads).toBe(initialRead));
      expect(client.getQueryData(queryKeys.space.all)).toBeUndefined();
      restoreTab(event);

      await act(async () => before.release());
      await waitFor(() => expect(reads).toBe(initialRead + 1));
      expect(client.getQueryData(queryKeys.space.all)).toBeUndefined();
      expectHiddenWorkspace(1);
      if (retryButton) expect(retryButton).toHaveFocus();
      await act(async () => after.release());
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(viewerB);
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();
      await waitFor(() => expect(button('Approve')).toBeEnabled());
    } finally {
      before.release();
      after.release();
    }
  });

  it.each(['visibilitychange', 'pageshow'])('rechecks both reads on return to the overview (%s)', async event => {
    setLanguage('en');
    const a = viewerSpace(viewerA, [request('r1', 'First owner client'), request('r2', 'First owner other client')]);
    const b = viewerSpace(viewerB, [request('r1', 'Second owner client')]);
    const heldProfile = holdResponse();
    const heldSpace = holdResponse();
    const visibility = vi.spyOn(document, 'visibilityState', 'get');
    const { user, client } = open(a, () => profile(viewerA));
    const writes: string[] = [];
    let profileRead = false;
    let spaceRead = false;
    try {
      const first = await screen.findByRole('link', { name: 'First owner client' });
      const firstRow = within(first.closest('article')!);
      const staleApprove = firstRow.getByRole('button', { name: 'Approve' });
      await waitFor(() => expect(staleApprove).toBeEnabled());
      await waitFor(() => expect(client.isFetching()).toBe(0));
      server.use(
        http.get('/api/auth/me', async () => {
          profileRead = true;
          await heldProfile.pending;
          return profile(viewerB);
        }),
        http.get('/api/space', async () => {
          spaceRead = true;
          await heldSpace.pending;
          return HttpResponse.json(b);
        }),
        http.post('/api/access-requests/r1/:action', ({ params }) => {
          writes.push(String(params.action));
          return HttpResponse.json({});
        }),
      );
      if (event === 'visibilitychange') {
        visibility.mockReturnValue('hidden');
        act(() => document.dispatchEvent(new Event('visibilitychange')));
        visibility.mockReturnValue('visible');
        act(() => {
          document.dispatchEvent(new Event('visibilitychange'));
          staleApprove.click();
        });
      } else {
        act(() => {
          window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }));
          staleApprove.click();
        });
      }
      await waitFor(() => expect(profileRead && spaceRead).toBe(true));
      expectHiddenWorkspace(2);
      expect(client.getMutationCache().getAll()).toHaveLength(0);
      expect(writes).toEqual([]);
      // Exercise both possible response orders after the browser returns.
      if (event === 'visibilitychange') {
        await act(async () => heldProfile.release());
        await waitFor(() => expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(viewerB));
        expectHiddenWorkspace(2);
        await act(async () => heldSpace.release());
      } else {
        await act(async () => heldSpace.release());
        await waitFor(() => expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.id).toEqual(b.id));
        expectHiddenWorkspace(2);
        expect(screen.queryByTitle('1 pending access requests')).toBeNull();
        await act(async () => heldProfile.release());
      }
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();
      expect(button('Deny')).toBeEnabled();
      await user.click(button('Deny'));
      await waitFor(() => expect(writes).toEqual(['deny']));
      expect(await screen.findByRole('heading', { name: 'Request denied' })).toBeVisible();
    } finally {
      visibility.mockRestore();
      heldProfile.release();
      heldSpace.release();
      await waitFor(() => expect(client.isMutating()).toBe(0));
    }
  });

  it.each(['pageshow', 'visibilitychange'] as const)('rechecks a fresh workspace when returning from Activity to Overview (%s)', async event => {
    setLanguage('en');
    const a = viewerSpace(viewerA, [request('r1', 'First owner client'), request('r2', 'First owner other client')]);
    const b = viewerSpace(viewerB, [request('r1', 'Second owner client')]);
    const heldProfile = holdResponse();
    const heldSpace = holdResponse();
    const { user, client, router } = open(a, () => profile(viewerA));
    let profileRead = false;
    let spaceRead = false;
    try {
      await waitFor(() => expect(screen.getByTitle('2 pending access requests')).toBeVisible());
      await user.click(screen.getByRole('link', { name: 'Activity' }));
      await waitFor(() => expect(screen.queryByRole('article')).toBeNull());
      await waitFor(() => expect(client.isFetching()).toBe(0));
      expect(screen.getByTitle('2 pending access requests')).toBeVisible();
      expect(client.getQueryCache().find({ queryKey: queryKeys.auth.me() })?.isStale()).toBe(false);
      server.use(
        http.get('/api/auth/me', async () => { profileRead = true; await heldProfile.pending; return profile(viewerB); }),
        http.get('/api/space', async () => { spaceRead = true; await heldSpace.pending; return HttpResponse.json(b); }),
      );
      restoreTab(event);
      await waitFor(() => expect(screen.queryByTitle('2 pending access requests')).toBeNull());
      await waitFor(() => expect(profileRead && spaceRead).toBe(true));
      // Browser Back remains available even while the shell is checking the account.
      act(() => router.history.back());
      await waitFor(() => expect(router.history.location.pathname).toBe('/app/'));
      expectHiddenWorkspace(2);
      await act(async () => heldSpace.release());
      await waitFor(() => expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.id).toEqual(b.id));
      expectHiddenWorkspace(2);
      expect(screen.queryByTitle('1 pending access requests')).toBeNull();
      await act(async () => heldProfile.release());
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();
      expect(screen.queryByRole('link', { name: 'First owner other client' })).toBeNull();
      expect(screen.getByTitle('1 pending access requests')).toBeVisible();
      expect(screen.queryByTitle('2 pending access requests')).toBeNull();
      await waitFor(() => expect(button('Approve')).toBeEnabled());
    } finally {
      heldProfile.release();
      heldSpace.release();
    }
  });

  it.each(['profile failure', 'restored tab', 'reconnect', 'legacy reconnect', 'paused poll'])('hides personal request summaries on Servers during %s', async mode => {
    setLanguage('en');
    const format = (data: SpaceDto) => mode === 'legacy reconnect' ? { ...data, viewerId: undefined } : data;
    const a = format(viewerSpace(viewerA, [request('r1', 'First owner client')]));
    const b = format(viewerSpace(viewerB, [request('r2', 'Second owner client')]));
    const heldProfile = holdResponse();
    const heldSpace = holdResponse();
    const { user, client } = open(a, () => profile(viewerA));
    const expectNoRequest = () => {
      expect(screen.queryByText('Access request from First owner client')).toBeNull();
      expect(screen.queryByText('Access request from Second owner client')).toBeNull();
      expect(screen.queryByRole('link', { name: 'Review request' })).toBeNull();
      expect(screen.queryByTitle('1 pending access requests')).toBeNull();
    };
    try {
      await waitFor(() => expect(button('Approve')).toBeEnabled());
      await user.click(within(screen.getByRole('navigation')).getByRole('link', { name: 'Servers' }));
      expect(await screen.findByText('Access request from First owner client')).toBeVisible();
      expect(screen.getByRole('link', { name: 'Review request' })).toHaveAttribute('href', '/app/approve/r1');
      expect(screen.getByTitle('1 pending access requests')).toBeVisible();
      await waitFor(() => expect(client.isFetching()).toBe(0));
      if (mode === 'profile failure') {
        server.use(http.get('/api/auth/me', () => new HttpResponse(null, { status: 403 }), { once: true }));
        await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
        await waitFor(expectNoRequest);
      }
      server.use(
        http.get('/api/auth/me', async () => { await heldProfile.pending; return profile(viewerB); }),
        http.get('/api/space', async () => { await heldSpace.pending; return HttpResponse.json(b); }),
      );
      if (mode === 'profile failure') {
        await act(async () => { void client.refetchQueries({ queryKey: queryKeys.auth.me() }); });
      } else if (mode === 'restored tab') {
        restoreTab();
      } else {
        act(() => onlineManager.setOnline(false));
        if (mode === 'paused poll') {
          await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
          expect(client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('paused');
        } else {
          restoreTab('visibilitychange');
          await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('paused'));
        }
        await waitFor(expectNoRequest);
        act(() => onlineManager.setOnline(true));
        // The server list has returned, but neither fresh response has arrived.
        await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('fetching'));
        await screen.findByRole('table');
        expectNoRequest();
      }
      await waitFor(expectNoRequest);
      await act(async () => heldProfile.release());
      await waitFor(() => expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(viewerB));
      expectNoRequest();
      await act(async () => heldSpace.release());
      expect(await screen.findByText('Access request from Second owner client')).toBeVisible();
      expect(screen.queryByText('Access request from First owner client')).toBeNull();
      expect(screen.getByRole('link', { name: 'Review request' })).toHaveAttribute('href', '/app/approve/r2');
      expect(screen.getByTitle('1 pending access requests')).toBeVisible();
    } finally {
      heldProfile.release();
      heldSpace.release();
      act(() => onlineManager.setOnline(true));
    }
  });

  it.each(['403', 'offline'])('hides pending badges while the workspace is unavailable (%s)', async mode => {
    setLanguage('en');
    const a = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const { client } = open(a, () => profile(viewerA));
    try {
      await waitFor(() => expect(button('Approve')).toBeEnabled());
      expect(screen.getByTitle('1 pending access requests')).toBeVisible();
      if (mode === '403') server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 }), { once: true }));
      else act(() => onlineManager.setOnline(false));
      await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
      await waitFor(() => expect(screen.queryByRole('article')).toBeNull());
      expect(screen.queryByTitle('1 pending access requests')).toBeNull();
      expect(screen.queryByRole('button', { name: /Pending requests.*1/ })).toBeNull();
      if (mode === '403') await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
      else act(() => onlineManager.setOnline(true));
      expect(await screen.findByRole('link', { name: 'First owner client' })).toBeVisible();
      expect(screen.getByTitle('1 pending access requests')).toBeVisible();
    } finally {
      act(() => onlineManager.setOnline(true));
    }
  });

  it.each(['initial', 'cached', 'legacy cached', 'offline', 'legacy initial offline'])('preserves keyboard Retry through a restored %s profile failure', async mode => {
    setLanguage('en');
    const workspace = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const a = mode.includes('legacy') ? { ...workspace, viewerId: undefined } : workspace;
    const firstFailure = mode.includes('initial') ? 1 : 2;
    const offline = mode.includes('offline');
    const held = holdResponse();
    let profileReads = 0;
    const { user, client } = open(a, async () => {
      if (++profileReads < firstFailure) return profile(viewerA);
      if (profileReads > firstFailure) await held.pending;
      return new HttpResponse(null, { status: 403 });
    });
    try {
      if (firstFailure > 1) {
        await waitFor(() => expect(button('Approve')).toBeEnabled());
        await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
      }
      const retry = await screen.findByRole('button', { name: 'Retry' });
      if (mode === 'initial') await user.tab();
      else act(() => retry.focus());
      expect(retry).toHaveFocus();
      await user.keyboard('{Enter}');
      await waitFor(() => expect(profileReads).toBe(firstFailure + 1));
      await waitFor(() => expect(retry).toHaveAttribute('aria-busy', 'true'));
      if (offline) act(() => onlineManager.setOnline(false));
      restoreTab();
      if (offline) {
        await waitFor(() => expect(retry).toHaveAttribute('aria-busy', 'false'));
        expect(retry).toHaveAttribute('aria-disabled', 'true');
        expect(retry).toHaveFocus();
        expectHiddenWorkspace(1);
        expect(screen.queryByRole('link', { name: /Runtimes online/ })).toBeNull();
        act(() => onlineManager.setOnline(true));
      }
      await waitFor(() => expect(profileReads).toBeGreaterThan(firstFailure + 1));
      await waitFor(() => expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.id).toEqual(a.id));
      expect(screen.getByRole('button', { name: 'Retry' })).toBe(retry);
      expect(retry).toHaveFocus();
      expect(retry).toHaveAttribute('aria-busy', 'true');
      await act(async () => held.release());
      await waitFor(() => expect(retry).toHaveAttribute('aria-busy', 'false'));
      expect(screen.getByRole('button', { name: 'Retry' })).toBe(retry);
      expect(retry).toHaveFocus();
      server.use(http.get('/api/auth/me', () => profile(viewerA)));
      await user.keyboard('{Enter}');
      await waitFor(() => expect(button('Approve')).toBeEnabled());
    } finally {
      act(() => onlineManager.setOnline(true));
      held.release();
    }
  });

  it.each([
    ['overview', 'viewer', 'pageshow'],
    ['detail', 'viewer', 'visibilitychange'],
    ['overview', 'legacy', 'visibilitychange'],
    ['detail', 'legacy', 'pageshow'],
  ] as const)('retains keyboard retry after a cached Space error on %s (%s, %s)', async (view, mode, event) => {
    setLanguage('en');
    const workspace = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const a = mode === 'legacy' ? { ...workspace, viewerId: undefined } : workspace;
    const { user, client } = open(a, () => profile(viewerA));
    await screen.findByRole('link', { name: 'First owner client' });
    if (view === 'detail') {
      server.use(http.get('/api/access-requests/r1', () => HttpResponse.json({
        id: 'r1', agentClientId: 'client', agentNodeName: 'First owner client', mcpServerId: 'notes',
        mcpServerName: 'Synthetic notes', publisherNodeId: null, publisherNodeName: null,
        consumerId: 'client', status: 'Pending', requestedAt: now,
      })));
      await user.click(screen.getByRole('link', { name: 'Open request details' }));
      await screen.findByRole('button', { name: 'Allow access' });
    }
    await waitFor(() => expect(client.isFetching()).toBe(0));
    const held = holdResponse();
    let reads = 0;
    try {
      server.use(http.get('/api/space', async () => {
        if (++reads > 1) await held.pending;
        return new HttpResponse(null, { status: 403 });
      }));
      await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
      const retry = await screen.findByRole('button', { name: 'Retry' });
      act(() => retry.focus());
      await user.keyboard('{Enter}');
      await waitFor(() => expect(reads).toBe(2));
      restoreTab(event);
      await waitFor(() => expect(reads).toBeGreaterThan(2));
      await act(async () => held.release());
      await waitFor(() => expect(client.isFetching()).toBe(0));
      expect(retry).toHaveFocus();
      server.use(http.get('/api/space', () => HttpResponse.json(a)));
      await user.keyboard('{Enter}');
      await waitFor(() => expect(button(view === 'detail' ? 'Allow access' : 'Approve')).toBeEnabled());
    } finally {
      held.release();
    }
  });

  it.each(['profile', 'space'])('removes a visible receipt when the %s refresh fails', async failure => {
    setLanguage('en');
    const a = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const { user, client } = open(a, () => profile(viewerA));
    server.use(http.post('/api/access-requests/r1/approve', () => HttpResponse.json({ id: 'g', status: 'Active' })));
    const receipt = /access approved · First owner client → Synthetic notes · /;
    await waitFor(() => expect(button('Approve')).toBeEnabled());
    await user.click(button('Approve'));
    expect(await screen.findByText(receipt)).toBeVisible();
    await waitFor(() => expect(client.isFetching()).toBe(0));
    const isProfile = failure === 'profile';
    server.use(http.get(isProfile ? '/api/auth/me' : '/api/space', () => new HttpResponse(null, { status: 403 })));
    await act(() => client.refetchQueries({ queryKey: isProfile ? queryKeys.auth.me() : queryKeys.space.all }));
    await waitFor(() => expect(screen.queryByRole('article')).toBeNull());
    expect(screen.queryByText(receipt)).toBeNull();
  });

  it.each(['account', 'space'])('ignores a late request detail read after changing %s', async change => {
    setLanguage('en');
    const held = holdResponse();
    const heldSpace = holdResponse();
    const workspace = viewerSpace(viewerA, [request('r1', 'Original')]);
    const replacement = viewerSpace(change === 'account' ? viewerB : viewerA, [request('r1', 'Second owner client')], 'replacement-space');
    let reads = 0;
    let replacementRead = false;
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
    const { user, client } = open(workspace, () => profile(viewerA));
    try {
      await user.click(await screen.findByRole('link', { name: 'Open request details' }));
      const allow = await screen.findByRole('button', { name: 'Allow access' });
      await waitFor(() => expect(allow).toBeEnabled());
      await user.click(allow);
      await waitFor(() => expect(reads).toBe(2));
      if (change === 'account') {
        server.use(
          http.get('/api/auth/me', () => profile(viewerB)),
          http.get('/api/space', async () => {
            replacementRead = true;
            await heldSpace.pending;
            return HttpResponse.json(replacement);
          }),
        );
        await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
        expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(viewerB);
        await waitFor(() => expect(screen.queryByRole('heading', { name: /Original/i })).toBeNull());
        // A detail request cannot establish ownership independently of /api/space.
        expect(screen.queryByRole('button', { name: 'Allow access' })).toBeNull();
        expect(screen.queryByRole('heading', { name: /Second owner/i })).toBeNull();
        expect(reads).toBe(2);
        await waitFor(() => expect(replacementRead).toBe(true));
        expect(reads).toBe(2);
        await act(async () => heldSpace.release());
      } else {
        server.use(http.get('/api/space', () => HttpResponse.json(replacement)));
        await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
        expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.id.value).toBe('replacement-space');
      }
      // The next viewer can load the same request ID before the previous reply arrives.
      expect(await screen.findByRole('heading', { name: /Second owner/i })).toBeVisible();
      await act(async () => held.release());
      await waitFor(() => expect(client.isFetching()).toBe(0));
      expect(screen.queryByRole('heading', { name: /Request was approved/i })).toBeNull();
      expect(await screen.findByRole('heading', { name: /Second owner/i })).toBeVisible();
      await user.click(overview());
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      expect(screen.queryByRole('link', { name: 'Original' })).toBeNull();
      await waitFor(() => expect(button('Approve')).toBeEnabled());
    } finally {
      held.release();
      heldSpace.release();
    }
  });

  it('keeps a late personal approval out of the public sign-in screen after a 401', async () => {
    setLanguage('en');
    const held = holdResponse();
    let submitted = false;
    const { user, client } = open(space([request('r1', 'Original owner')]));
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
    const workspace = viewerSpace(viewerA, [request('r1', 'First owner client')]);
    const replacement = viewerSpace(change === 'account' ? viewerB : viewerA, [request('r1', 'Second owner client')], 'replacement-space');
    const { user, client } = open(workspace, () => profile(viewerA));
    const errorToast = vi.spyOn(toast, 'error');
    try {
      await waitFor(() => expect(button('Deny')).toBeEnabled());
      await user.click(button('Deny'));
      await waitFor(() => expect(writes).toEqual(['deny']));
      server.use(http.get('/api/space', () => HttpResponse.json(replacement)));
      if (change === 'account') {
        server.use(http.get('/api/auth/me', () => profile(viewerB)));
        await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me() }));
      } else {
        await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
      }
      expect(await screen.findByRole('link', { name: 'Second owner client' })).toBeVisible();
      expect(screen.queryByRole('link', { name: 'First owner client' })).toBeNull();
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
