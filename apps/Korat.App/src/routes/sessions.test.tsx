/**
 * Unit tests for the SessionsPage route component.
 *
 * Covers:
 *  - Renders all sessions unfiltered.
 *  - Filters by agentName search param.
 *  - Filters by serverName search param.
 *  - Filters by node search param (id-based, -3 parity).
 *  - ActiveFilterChip shows verbatim name and fires clear.
 *  - Stacked "Session" cell: id over an agent · server · node breadcrumb, each an
 *    EntityLink cross-navigating to /grants?agent= (agent, no detail entity),
 *    /servers/$serverId (server's own detail), /nodes/$name (node's own detail).
 *  - Filtered-to-empty shows scoped empty message + chip.
 *  - Empty state when no sessions at all.
 *  - Error state.
 */
import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';
import { act, render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import {
  createMemoryHistory,
  createRouter,
  createRootRoute,
  createRoute,
  RouterProvider,
  Outlet,
} from '@tanstack/react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import type { SessionCloseReason } from '@/types/api';

// ---------------------------------------------------------------------------
// Mock api module
// ---------------------------------------------------------------------------

const { mockSessionsList } = vi.hoisted(() => ({
  mockSessionsList: vi.fn(),
}));

vi.mock('@/lib/api', () => ({
  api: {
    sessions: {
      list: (...args: unknown[]) => mockSessionsList(...args),
    },
    auth: { me: vi.fn() },
    space: { get: vi.fn() },
    cli: { tokens: { list: vi.fn() } },
  },
  ApiError: class ApiError extends Error {
    constructor(public status: number, public body: string) {
      super(`HTTP ${status}`);
    }
  },
  getIdValue: (id: unknown) =>
    id !== null && typeof id === 'object' && 'value' in id
      ? String((id as { value: unknown }).value)
      : String(id),
}));

// ---------------------------------------------------------------------------
// Fixtures
// ---------------------------------------------------------------------------

const SESSION_ALPHA = {
  id: { value: 'session-aaa-111' },
  consumerId: 'agent-aaa',
  agentName: 'claude-flagship',
  mcpServerId: 'srv-111',
  serverName: 'My MCP Server',
  publisherNodeId: 'node-aaa',
  publisherNodeName: 'work-laptop',
  status: 'Active' as const,
  effectiveStatus: 'Active' as const,
  startedAt: '2026-06-15T10:00:00Z',
  endedAt: null,
  bytesClientToServer: 1024,
  bytesServerToClient: 2048,
  closeReason: null,
};

const SESSION_BETA = {
  id: { value: 'session-bbb-222' },
  consumerId: 'agent-bbb',
  agentName: 'gpt-bridge',
  mcpServerId: 'srv-222',
  serverName: 'Other Server',
  publisherNodeId: 'node-bbb',
  publisherNodeName: 'studio-runtime',
  status: 'Closed' as const,
  effectiveStatus: 'Closed' as const,
  startedAt: '2026-06-15T09:00:00Z',
  endedAt: '2026-06-15T09:30:00Z',
  bytesClientToServer: 512,
  bytesServerToClient: 256,
  closeReason: 'Completed' as const,
};

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

import { SessionsPage } from './sessions';

function makeQC() {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: 0 },
      mutations: { retry: false },
    },
  });
}

function renderPage(initialEntry = '/sessions') {
  const qc = makeQC();
  const rootRoute = createRootRoute({ component: () => <Outlet /> });
  const sessionsRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/sessions',
    component: SessionsPage,
    validateSearch: (
      s: Record<string, unknown>,
    ): { agentName?: string; serverName?: string; node?: string } => {
      const out: { agentName?: string; serverName?: string; node?: string } = {};
      if (typeof s.agentName === 'string') out.agentName = s.agentName;
      if (typeof s.serverName === 'string') out.serverName = s.serverName;
      if (typeof s.node === 'string') out.node = s.node;
      return out;
    },
  });
  // Sibling routes so the breadcrumb cross-nav links (Agent → /grants,
  // Server → /servers/$serverId, Node → /nodes/$name) resolve within the test
  // router (mirrors grants.test.tsx / nodes.$name.test.tsx).
  const grantsRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/grants',
    component: () => <div>Grants page</div>,
    validateSearch: (s: Record<string, unknown>): { agent?: string } => {
      const out: { agent?: string } = {};
      if (typeof s.agent === 'string') out.agent = s.agent;
      return out;
    },
  });
  const serverDetailRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/servers/$serverId',
    component: () => <div>Server detail page</div>,
  });
  const nodeDetailRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/nodes/$name',
    component: () => <div>Node detail page</div>,
  });
  const history = createMemoryHistory({ initialEntries: [initialEntry] });
  const router = createRouter({
    routeTree: rootRoute.addChildren([sessionsRoute, grantsRoute, serverDetailRoute, nodeDetailRoute]),
    history,
  });
  render(
    <QueryClientProvider client={qc}>
      <RouterProvider router={router} />
    </QueryClientProvider>,
  );
  return { qc, router };
}

// ---------------------------------------------------------------------------
// Tests
// ---------------------------------------------------------------------------

beforeEach(() => {
  vi.clearAllMocks();
  mockSessionsList.mockResolvedValue([]);
  setLanguage('en');
});

afterEach(() => {
  act(() => setLanguage('auto'));
});

describe('SessionsPage — empty state', () => {
  it('renders empty state when no sessions', async () => {
    renderPage();
    expect(await screen.findByText('No sessions yet')).toBeInTheDocument();
  });
});

describe('SessionsPage — unfiltered list', () => {
  beforeEach(() => {
    mockSessionsList.mockResolvedValue([SESSION_ALPHA, SESSION_BETA]);
  });

  it('renders all sessions when no filter param', async () => {
    renderPage('/sessions');
    expect(await screen.findByText('claude-flagship')).toBeInTheDocument();
    expect(screen.getByText('gpt-bridge')).toBeInTheDocument();
  });

  it('does not show filter chip when no filter is active', async () => {
    renderPage('/sessions');
    await screen.findByText('claude-flagship');
    expect(screen.queryByTestId('active-filter-chip')).toBeNull();
  });
});

describe('SessionsPage — agentName filter', () => {
  beforeEach(() => {
    mockSessionsList.mockResolvedValue([SESSION_ALPHA, SESSION_BETA]);
  });

  it('filters sessions by agentName search param', async () => {
    renderPage('/sessions?agentName=claude-flagship');
    // 'claude-flagship' appears in both the chip and the table cell — use findAllByText
    expect(await screen.findAllByText('claude-flagship')).not.toHaveLength(0);
    expect(screen.queryByText('gpt-bridge')).toBeNull();
  });

  it('shows active-filter chip with verbatim agentName label', async () => {
    renderPage('/sessions?agentName=claude-flagship');
    expect(await screen.findByTestId('active-filter-chip')).toBeInTheDocument();
    // chip label appears inside the chip element
    const chip = screen.getByTestId('active-filter-chip');
    expect(chip).toHaveTextContent('claude-flagship');
  });

  it('chip has a clear button', async () => {
    renderPage('/sessions?agentName=claude-flagship');
    await screen.findByTestId('active-filter-chip');
    expect(screen.getByRole('button', { name: 'Clear filter' })).toBeInTheDocument();
  });
});

describe('SessionsPage — serverName filter', () => {
  beforeEach(() => {
    mockSessionsList.mockResolvedValue([SESSION_ALPHA, SESSION_BETA]);
  });

  it('filters sessions by serverName search param', async () => {
    renderPage('/sessions?serverName=My%20MCP%20Server');
    // 'My MCP Server' appears in both the chip and the table cell — use findAllByText
    expect(await screen.findAllByText('My MCP Server')).not.toHaveLength(0);
    expect(screen.queryByText('Other Server')).toBeNull();
  });

  it('shows active-filter chip with verbatim serverName label', async () => {
    renderPage('/sessions?serverName=My%20MCP%20Server');
    expect(await screen.findByTestId('active-filter-chip')).toBeInTheDocument();
    const chip = screen.getByTestId('active-filter-chip');
    expect(chip).toHaveTextContent('My MCP Server');
  });
});

describe('SessionsPage — node filter (id-based, -3 parity)', () => {
  beforeEach(() => {
    mockSessionsList.mockResolvedValue([SESSION_ALPHA, SESSION_BETA]);
  });

  it('filters sessions by the publisherNodeId search param', async () => {
    renderPage('/sessions?node=node-aaa');
    expect(await screen.findByText('claude-flagship')).toBeInTheDocument();
    expect(screen.queryByText('gpt-bridge')).toBeNull();
  });

  it('resolves the chip label from the matching session\'s publisherNodeName', async () => {
    renderPage('/sessions?node=node-aaa');
    const chip = await screen.findByTestId('active-filter-chip');
    expect(chip).toHaveTextContent('work-laptop');
  });
});

describe('SessionsPage — stacked Session cell breadcrumb cross-nav', () => {
  beforeEach(() => {
    mockSessionsList.mockResolvedValue([SESSION_ALPHA]);
  });

  it('agent breadcrumb links to /grants with the consumerId param', async () => {
    renderPage('/sessions');
    await screen.findByText('claude-flagship');
    const link = screen.getByRole('link', { name: 'claude-flagship' });
    const href = link.getAttribute('href') ?? '';
    expect(href).toContain('/grants');
    expect(href).toContain('agent=agent-aaa');
  });

  it('server breadcrumb links to the server\'s own detail page (/servers/$serverId)', async () => {
    renderPage('/sessions');
    await screen.findByText('My MCP Server');
    const link = screen.getByRole('link', { name: 'My MCP Server' });
    const href = link.getAttribute('href') ?? '';
    expect(href).toBe('/servers/srv-111');
  });

  it('node breadcrumb links to the node\'s own detail page (/nodes/$name)', async () => {
    renderPage('/sessions');
    await screen.findByText('work-laptop');
    const link = screen.getByRole('link', { name: 'work-laptop' });
    const href = link.getAttribute('href') ?? '';
    expect(href).toBe('/nodes/node-aaa');
  });

  it('renders the short session id above the breadcrumb, in the same cell', async () => {
    renderPage('/sessions');
    const agentLink = await screen.findByText('claude-flagship');
    // shortId(session-aaa-111) truncates to the first 12 chars — assert it's stacked in
    // the same "Session" cell as the breadcrumb (-3 parity: one column, not three).
    const cell = agentLink.closest('td');
    expect(cell?.textContent).toContain('session-aaa-');
  });
});

describe('SessionsPage — filtered-to-empty', () => {
  beforeEach(() => {
    mockSessionsList.mockResolvedValue([SESSION_ALPHA]);
  });

  it('shows scoped empty message when filter matches nothing', async () => {
    renderPage('/sessions?agentName=nonexistent-agent');
    expect(await screen.findByText('No sessions match this filter')).toBeInTheDocument();
  });

  it('chip is still visible when filtered to empty', async () => {
    renderPage('/sessions?agentName=nonexistent-agent');
    await screen.findByText('No sessions match this filter');
    expect(screen.getByTestId('active-filter-chip')).toBeInTheDocument();
  });
});

describe('SessionsPage — error state', () => {
  it('renders error state when sessions query fails', async () => {
    mockSessionsList.mockRejectedValue(new Error('Network error'));
    renderPage();
    expect(await screen.findByText('Could not load sessions')).toBeInTheDocument();
  });

  it('shows retry button in error state', async () => {
    mockSessionsList.mockRejectedValue(new Error('Network error'));
    renderPage();
    await screen.findByText('Could not load sessions');
    expect(screen.getByRole('button', { name: /retry/i })).toBeInTheDocument();
  });
});

describe('SessionsPage — chip clear navigation', () => {
  beforeEach(() => {
    mockSessionsList.mockResolvedValue([SESSION_ALPHA, SESSION_BETA]);
  });

  it('clicking clear removes the filter and shows all sessions', async () => {
    renderPage('/sessions?agentName=claude-flagship');
    await screen.findByTestId('active-filter-chip');
    const clearBtn = screen.getByRole('button', { name: 'Clear filter' });
    fireEvent.click(clearBtn);
    // After clearing, both sessions should be visible
    await waitFor(() => {
      expect(screen.queryByTestId('active-filter-chip')).toBeNull();
    });
    expect(await screen.findByText('claude-flagship')).toBeInTheDocument();
    expect(screen.getByText('gpt-bridge')).toBeInTheDocument();
  });
});

describe('SessionsPage — localized connection history', () => {
  // List the expected visible labels separately from the implementation. The type
  // ensures a new client-side contract reason also needs an expectation.
  const reasons: Record<SessionCloseReason, [string, string, string]> = {
    Completed: ['Session completed', 'Сеанс завершён', 'Sesión finalizada'],
    Revoked: ['Access revoked', 'Доступ отозван', 'Acceso revocado'],
    ServerDisabled: ['Server disabled', 'Сервер отключён', 'Servidor desactivado'],
    ServerUnavailable: ['Server unavailable', 'Сервер недоступен', 'Servidor no disponible'],
    PublisherOffline: ['Publisher node offline', 'Узел издателя не в сети', 'Nodo publicador sin conexión'],
    PayloadLimitExceeded: ['Data size limit exceeded', 'Превышен лимит размера данных', 'Límite de tamaño de datos excedido'],
    CryptoFailure: ['Encryption error', 'Ошибка шифрования', 'Error de cifrado'],
    UserClosed: ['Closed by the user', 'Закрыт пользователем', 'Cierre por el usuario'],
    ServiceRestart: ['Session did not resume', 'Сеанс не возобновился', 'No se reanudó la sesión'],
    Error: ['Connection error', 'Ошибка соединения', 'Error de conexión'],
    Abandoned: ['Session closed automatically', 'Сеанс закрыт автоматически', 'Cierre automático de la sesión'],
  };
  const restartHints = [
    'If access is still valid, reconnect in the app with the same account and select the previous Space.',
    'Если доступ сохранился, подключитесь в приложении с тем же аккаунтом и выберите прежнее Пространство.',
    'Si conservas el acceso, vuelve a conectarte en la aplicación con la misma cuenta y selecciona el mismo espacio.',
  ];

  it.each([
    ['en', 0, 'Reason unavailable'],
    ['ru', 1, 'Причина недоступна'],
    ['es', 2, 'Motivo no disponible'],
  ] as const)('shows all contract reasons and safe fallbacks in %s', async (language, index, unknownLabel) => {
    const namedReasons = Object.entries(reasons);
    const unknownReasons = ['FutureCloseReason', '__proto__', 'constructor', 'reconnectHint', '', 42, { unexpected: true }];
    const cases = [
      ...namedReasons.map(([reason, expected]) => ({ reason, expected: expected[index] })),
      ...unknownReasons.map(reason => ({ reason, expected: unknownLabel })),
      { reason: null, expected: '—' },
      { reason: undefined, expected: '—' },
    ];
    const records = cases.map(({ reason }, i) => ({
      ...SESSION_BETA,
      id: { value: `history-${i}` },
      agentName: `client-${i}`,
      closeReason: reason,
    }));
    mockSessionsList.mockResolvedValue(records);
    setLanguage(language);
    renderPage();
    await screen.findByRole('link', { name: records[0].agentName });

    for (const [i, { reason, expected }] of cases.entries()) {
      const row = screen.getByRole('link', { name: records[i].agentName }).closest('tr')!;
      expect(within(row).getAllByRole('cell')).toHaveLength(4);
      expect(within(row).getByText(expected)).toBeVisible();
      if (typeof reason === 'string' && reason) {
        expect(within(row).queryByText(reason)).toBeNull();
        expect(within(row).queryByTitle(reason)).toBeNull();
      }
    }
    expect(screen.getAllByText(restartHints[index])).toHaveLength(1);
  });

  it('only provides reconnection guidance for a completed close on restart', async () => {
    const cases = [
      { agentName: 'restart-complete', closeReason: 'ServiceRestart' },
      { agentName: 'restart-failed', closeReason: 'ServiceRestart', status: 'Failed', effectiveStatus: 'Failed' },
      { agentName: 'restart-denied', closeReason: 'ServiceRestart', status: 'Denied', effectiveStatus: 'Denied' },
      { agentName: 'restart-active', closeReason: 'ServiceRestart', status: 'Active', effectiveStatus: 'Active' },
      { agentName: 'restart-effective-failed', closeReason: 'ServiceRestart', effectiveStatus: 'Failed' },
      { agentName: 'restart-raw-failed', closeReason: 'ServiceRestart', status: 'Failed' },
      { agentName: 'restart-no-end', closeReason: 'ServiceRestart', endedAt: null },
      { agentName: 'restart-missing-end', closeReason: 'ServiceRestart', endedAt: undefined },
      { agentName: 'restart-invalid-end', closeReason: 'ServiceRestart', endedAt: 'invalid timestamp' },
      { agentName: 'restart-contradictory', closeReason: 'ServiceRestart', endedAt: '2026-06-15T08:00:00Z' },
      { agentName: 'normal-end', closeReason: 'Completed' },
      { agentName: 'access-revoked', closeReason: 'Revoked' },
      { agentName: 'abandoned', closeReason: 'Abandoned' },
    ];
    mockSessionsList.mockResolvedValue(cases.map((entry, i) => ({
      ...SESSION_BETA, id: { value: `restart-${i}` }, ...entry,
    })));
    renderPage();
    await screen.findByRole('link', { name: 'restart-complete' });

    const eligible = screen.getByRole('link', { name: 'restart-complete' }).closest('tr')!;
    expect(within(eligible).getByText(restartHints[0])).toBeVisible();
    for (const { agentName } of cases.slice(1)) {
      const row = screen.getByRole('link', { name: agentName }).closest('tr')!;
      expect(within(row).queryByText(restartHints[0])).toBeNull();
    }
  });

  it('distinguishes clients with the same visible name even when the other client is filtered out', async () => {
    const first = { ...SESSION_ALPHA, consumerId: '1'.repeat(32), agentName: 'Release desk' };
    const second = { ...SESSION_BETA, consumerId: '1'.repeat(31) + '2', agentName: 'Release \u200b desk' };
    mockSessionsList.mockResolvedValue([first, second]);
    renderPage('/sessions?agentName=Release%20desk');
    await screen.findByRole('link', { name: first.agentName });
    const table = screen.getByRole('table');
    expect(within(table).getByText(first.consumerId)).toBeVisible();
    expect(within(table).queryByText(second.consumerId)).toBeNull();
  });

  it('preserves the exact grant target when the display name has no visible characters', async () => {
    const id = 'client-1234567890';
    mockSessionsList.mockResolvedValue([{ ...SESSION_ALPHA, consumerId: id, agentName: ' \u200b ' }]);
    renderPage('/sessions');
    const link = await screen.findByRole('link', { name: id.slice(0, 12) });
    expect(link).toHaveAttribute('href', '/grants?agent=' + id);
  });

  it('distinguishes unnamed clients whose short identifiers are the same', async () => {
    const first = { ...SESSION_ALPHA, consumerId: '1'.repeat(32), agentName: ' \u200b ' };
    const second = { ...SESSION_BETA, consumerId: '1'.repeat(31) + '2', agentName: '' };
    mockSessionsList.mockResolvedValue([first, second]);
    const { router } = renderPage();
    const links = await screen.findAllByRole('link', { name: '1'.repeat(12) });
    expect(links).toHaveLength(2);
    for (const [i, client] of [first, second].entries()) {
      // The router JSON-encodes numeric-looking strings to preserve their type.
      const href = new URL(links[i].getAttribute('href')!, 'https://example.test');
      expect(href.pathname).toBe('/grants');
      expect(JSON.parse(href.searchParams.get('agent')!)).toBe(client.consumerId);
      expect(within(links[i].closest('tr')!).getByText(client.consumerId)).toBeVisible();
    }
    fireEvent.click(links[1]);
    await screen.findByText('Grants page');
    expect(router.state.location.search).toEqual({ agent: second.consumerId });
  });

  it('does not repeat the client id for multiple sessions by one client', async () => {
    mockSessionsList.mockResolvedValue([SESSION_ALPHA, { ...SESSION_ALPHA, id: { value: 'second-session' } }]);
    renderPage('/sessions');
    expect(await screen.findAllByRole('link', { name: SESSION_ALPHA.agentName })).toHaveLength(2);
    expect(screen.queryByText(SESSION_ALPHA.consumerId)).toBeNull();
  });

  it('keeps the same filtered rows, names, links, count, metrics and dates while changing language', async () => {
    const restarted = {
      ...SESSION_BETA,
      id: { value: 'rest-1234567890' },
      agentName: 'Local Assistant',
      consumerId: 'client-1234567890',
      bytesClientToServer: 1024,
      bytesServerToClient: 2048,
      closeReason: 'ServiceRestart',
    };
    const revoked = {
      ...restarted,
      id: { value: 'revo-9876543210' },
      consumerId: 'client-9876543210',
      closeReason: 'Revoked',
      publisherNodeId: null,
      publisherNodeName: null,
    };
    mockSessionsList.mockResolvedValue([
      restarted,
      revoked,
      { ...SESSION_ALPHA, agentName: 'Local Assistant Preview' },
    ]);
    renderPage('/sessions?agentName=Local%20Assistant');
    await screen.findByText('Session did not resume');

    const assertions = [
      ['en', 'Close reason', 'Session did not resume', 'Access revoked', 'Closed', 'Clear filter', 'cloud-terminated'],
      ['ru', 'Причина закрытия', 'Сеанс не возобновился', 'Доступ отозван', 'Закрыт', 'Сбросить фильтр', 'через облако'],
      ['es', 'Motivo de cierre', 'No se reanudó la sesión', 'Acceso revocado', 'Cerrada', 'Quitar filtro', 'conexión en la nube'],
    ] as const;
    for (const [i, [language, heading, restartLabel, revokedLabel, status, clearFilter, cloudLabel]] of assertions.entries()) {
      act(() => setLanguage(language));
      const table = screen.getByRole('table');
      expect(within(table).getByRole('columnheader', { name: heading })).toBeInTheDocument();
      expect(within(table).getAllByRole('row')).toHaveLength(i === 0 ? 3 : 4);
      const row = within(table).getByText(restartLabel).closest('tr')!;
      const revokedRow = within(table).getByText(revokedLabel).closest('tr')!;
      expect(within(row).getByText(restartHints[i])).toBeVisible();
      expect(within(revokedRow).queryByText(restartHints[i])).toBeNull();
      expect(within(row).getByText(status)).toBeVisible();
      expect(within(row).getByText(restarted.serverName)).toBeVisible();
      expect(within(row).getByTitle(restarted.id.value)).toBeVisible();
      expect(within(row).getByText(restarted.consumerId)).toBeVisible();
      expect(within(revokedRow).getByText(revoked.consumerId)).toBeVisible();
      expect(within(row).getByRole('link', { name: restarted.agentName })).toHaveAttribute('href', '/grants?agent=client-1234567890');
      expect(within(revokedRow).getByRole('link', { name: restarted.agentName })).toHaveAttribute('href', '/grants?agent=client-9876543210');
      expect(within(row).getByRole('link', { name: restarted.serverName })).toHaveAttribute('href', '/servers/srv-222');
      expect(within(row).getByRole('link', { name: restarted.publisherNodeName })).toHaveAttribute('href', '/nodes/node-bbb');
      expect(within(revokedRow).getByText(cloudLabel, { exact: false })).toBeVisible();
      const date = (iso: string) => new Date(iso).toLocaleString(language);
      const quantity = (value: number) => value.toLocaleString(language, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
      expect(within(row).getByText(date(restarted.startedAt))).toBeVisible();
      const detailToggle = within(row).getByRole('button');
      if (i === 0) fireEvent.click(detailToggle);
      expect(detailToggle).toHaveAttribute('aria-expanded', 'true');
      const detail = document.getElementById(detailToggle.getAttribute('aria-controls')!)!;
      expect(within(detail).getByText(restarted.id.value)).toBeVisible();
      expect(within(detail).getByText(date(restarted.startedAt))).toBeVisible();
      expect(within(detail).getByText(date(restarted.endedAt))).toBeVisible();
      expect(within(detail).getByText(`${quantity(1)} kB`, { exact: false })).toBeVisible();
      expect(within(detail).getByText(`${quantity(2)} kB`, { exact: false })).toBeVisible();
      expect(screen.getByText('2', { exact: true })).toBeVisible();
      expect(screen.getByTestId('active-filter-chip')).toHaveTextContent(restarted.agentName);
      expect(screen.getByRole('button', { name: clearFilter })).toBeVisible();
      expect(screen.queryByRole('link', { name: 'Local Assistant Preview' })).toBeNull();
    }
  });
});

describe('SessionsPage — reported end-to-end encryption', () => {
  it('shows only an explicit boolean for each session in all supported languages', async () => {
    const cases = [
      { encrypted: true },
      { encrypted: false, closeReason: 'CryptoFailure' },
      { encrypted: null, closeReason: 'CryptoFailure' },
      {},
      { encrypted: 'true' },
      { encrypted: 'false' },
      { encrypted: 1 },
      { encrypted: 0 },
      { encrypted: { value: true } },
      { encrypted: '' },
      { publisherNodeId: null, publisherNodeName: null },
    ];
    const records = cases.map((entry, i) => ({
      ...SESSION_BETA,
      id: { value: `encryption-${i}` },
      agentName: `encryption-client-${i}`,
      ...entry,
    }));
    mockSessionsList.mockResolvedValue(records);
    renderPage();
    await screen.findByRole('link', { name: records[0].agentName });

    for (const [language, yes, no] of [
      ['en', 'End-to-end encrypted', 'No end-to-end encryption'],
      ['ru', 'Сквозное шифрование', 'Без сквозного шифрования'],
      ['es', 'Cifrado de extremo a extremo', 'Sin cifrado de extremo a extremo'],
    ] as const) {
      act(() => setLanguage(language));
      const table = screen.getByRole('table');
      for (const [i, record] of records.entries()) {
        const row = within(table).getByRole('link', { name: record.agentName }).closest('tr')!;
        const cells = within(row).getAllByRole('cell');
        expect(cells).toHaveLength(4);
        if (i === 0) expect(within(cells[0]).getByText(yes)).toBeVisible();
        else expect(within(row).queryByText(yes)).toBeNull();
        if (i === 1) expect(within(cells[0]).getByText(no)).toBeVisible();
        else expect(within(row).queryByText(no)).toBeNull();
      }
      expect(within(table).getAllByText(yes)).toHaveLength(1);
      expect(within(table).getAllByText(no)).toHaveLength(1);
    }
  });

  it('updates and removes the label for the same sessions after reloading', async () => {
    mockSessionsList.mockResolvedValue([
      { ...SESSION_ALPHA, encrypted: true },
      { ...SESSION_BETA, encrypted: false },
    ]);
    const { qc } = renderPage();
    const first = (await screen.findByRole('link', { name: SESSION_ALPHA.agentName })).closest('tr')!;
    const second = screen.getByRole('link', { name: SESSION_BETA.agentName }).closest('tr')!;
    expect(within(first).getByText('End-to-end encrypted')).toBeVisible();
    expect(within(second).getByText('No end-to-end encryption')).toBeVisible();

    mockSessionsList.mockResolvedValue([
      { ...SESSION_ALPHA, encrypted: false },
      SESSION_BETA,
    ]);
    await act(() => qc.invalidateQueries({ queryKey: queryKeys.sessions.all }));
    await waitFor(() => {
      expect(within(first).getByText('No end-to-end encryption')).toBeVisible();
      expect(within(first).queryByText('End-to-end encrypted')).toBeNull();
      expect(within(second).queryByText('No end-to-end encryption')).toBeNull();
      expect(within(second).queryByText('End-to-end encrypted')).toBeNull();
    });
    expect(mockSessionsList).toHaveBeenCalledTimes(2);
  });
});

describe('SessionsPage — connection details', () => {
  it.each([
    ['Active', 'Active', 'The connection is reported as active.', 'Активен', 'Соединение отмечено как активное.', 'Activa', 'La conexión figura como activa.'],
    ['Denied', 'Denied', 'This connection was denied.', 'Отказано', 'В этом подключении было отказано.', 'Denegada', 'Esta conexión fue denegada.'],
  ] as const)('shows only the recorded connection status for %s in each language', async (
    status, enLabel, enHint, ruLabel, ruHint, esLabel, esHint,
  ) => {
    mockSessionsList.mockResolvedValue([{ ...SESSION_ALPHA, status, effectiveStatus: status }]);
    renderPage();
    const row = (await screen.findByRole('link', { name: SESSION_ALPHA.agentName })).closest('tr')!;
    await userEvent.setup().hover(within(row).getByText(enLabel));
    expect(await screen.findByRole('tooltip')).toHaveTextContent(enHint);
    act(() => setLanguage('ru'));
    expect(within(row).getByText(ruLabel)).toBeVisible();
    expect(screen.getByRole('tooltip')).toHaveTextContent(ruHint);
    act(() => setLanguage('es'));
    expect(within(row).getByText(esLabel)).toBeVisible();
    expect(screen.getByRole('tooltip')).toHaveTextContent(esHint);
  });

  it('discloses the observed values of one session using the keyboard without expanding another', async () => {
    mockSessionsList.mockResolvedValue([SESSION_ALPHA, SESSION_BETA]);
    const user = userEvent.setup();
    renderPage();
    const first = await screen.findByRole('button', { name: 'Show session details for session-aaa-111' });
    const second = screen.getByRole('button', { name: 'Show session details for session-bbb-222' });
    const firstDetails = document.getElementById(first.getAttribute('aria-controls')!)!;
    const secondDetails = document.getElementById(second.getAttribute('aria-controls')!)!;
    expect(firstDetails).not.toBeVisible();
    expect(secondDetails).not.toBeVisible();
    expect(within(second.closest('tr')!).getByText('Session completed')).toBeVisible();
    // Connection status and byte counters do not establish individual tool results.
    expect(screen.getByText('Sessions show connection status and traffic. Check the MCP client for individual tool results.')).toBeVisible();
    // Native button remains keyboard-operable; focus from the visible row's links in order.
    await user.tab();
    expect(screen.getByRole('link', { name: 'claude-flagship' })).toHaveFocus();
    await user.tab();
    await user.tab();
    await user.tab();
    expect(first).toHaveFocus();
    await user.tab();
    await user.tab();
    await user.tab();
    await user.tab();
    expect(second).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(second).toHaveAttribute('aria-expanded', 'true');
    expect(secondDetails).toBeVisible();
    expect(firstDetails).not.toBeVisible();
    expect(within(secondDetails).getByText('session-bbb-222')).toBeInTheDocument();
    expect(within(secondDetails).getByText('512 B')).toBeInTheDocument();
    expect(within(secondDetails).getByText('256 B')).toBeInTheDocument();
    expect(within(secondDetails).getByText('Client to server (C→S)')).toBeInTheDocument();
    expect(within(secondDetails).getByText('Server to client (S→C)')).toBeInTheDocument();
    await user.keyboard(' ');
    expect(second).toHaveAttribute('aria-expanded', 'false');
    expect(secondDetails).not.toBeVisible();
    expect(second).toHaveFocus();
  });

  it('uses the server-provided effective status and handles null publisher/close reason', async () => {
    mockSessionsList.mockResolvedValue([{ ...SESSION_ALPHA, effectiveStatus: 'Stale', publisherNodeId: null, publisherNodeName: null }]);
    renderPage();
    const row = (await screen.findByText('claude-flagship')).closest('tr')!;
    expect(within(row).getByText('Stale')).toBeInTheDocument();
    expect(within(row).getByText('cloud-terminated')).toBeInTheDocument();
    expect(within(row).queryByText('Active')).toBeNull();
    expect(within(row).getByText('—')).toBeVisible();
    const toggle = within(row).getByRole('button', { name: /show session details/i });
    fireEvent.click(toggle);
    const details = document.getElementById(toggle.getAttribute('aria-controls')!)!;
    expect(within(details).getByText('Recorded status')).toBeInTheDocument();
    expect(within(details).getByText('Active')).toBeInTheDocument();
    expect(within(details).getByText('—')).toBeVisible();
  });
});
