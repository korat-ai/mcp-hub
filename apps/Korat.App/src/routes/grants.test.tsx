/**
 * Unit tests for the GrantsPage route component.
 *
 * Covers:
 *  - Unfiltered: all grants rendered.
 *  - ?server=<id> filters to matching grants only.
 *  - ?agent=<id> filters to matching grants only.
 *  - ActiveFilterChip appears when filter active; chip label resolves name.
 *  - Chip clear navigates to /grants without the filter param.
 *  - Agent cell self-filters /grants?agent=<consumerId> (when agentName present) —
 *    there is no dedicated agent detail page, so this remains a filtered-view link.
 *  - Server cell links to the server's own detail page /servers/$serverId (when
 *    serverName present) — parity: an entity name opens its own detail page.
 *  - Agent/Server cells show their full ID and do not link when the name is absent.
 *  - Filtered-to-empty shows scoped empty message with chip still visible.
 *  - Filtered-to-empty hint copy is scoped per active filter (-3 parity).
 *  - Revoke flow: inline row button → ConfirmDialog → mutation.isPending busy state.
 *  - Empty state when no grants at all.
 *  - Error state when grants query fails.
 *
 * Network is mocked at the api module boundary.
 */
import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';
import { act, render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import {
  createMemoryHistory,
  createRouter,
  createRootRoute,
  createRoute,
  RouterProvider,
  Outlet,
} from '@tanstack/react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

// ---------------------------------------------------------------------------
// Mock api module — must be declared before importing the route
// ---------------------------------------------------------------------------

const mockGrantsList = vi.fn();
const mockGrantsRevoke = vi.fn();
const ownerId = 'aa000000-1111-4111-a111-111111111111';

vi.mock('@/lib/api', () => ({
  api: {
    grants: {
      list: (...args: unknown[]) => mockGrantsList(...args),
      revoke: (...args: unknown[]) => mockGrantsRevoke(...args),
    },
    auth: { me: async () => ({
      userId: ownerId, displayName: 'Anna', primaryEmail: 'anna@example.test', pendingEmailChange: null,
    }) },
    organizationSharing: {
      serviceRequests: { list: async () => ({ accountId: ownerId, sent: [], received: [] }) },
    },
    cli: { tokens: { list: vi.fn() } },
  },
  ApiError: class ApiError extends Error {
    constructor(public status: number, public body: string) {
      super(`HTTP ${status}`);
    }
  },
  getIdValue: (id: unknown) =>
    typeof id === 'object' && id !== null && 'value' in id
      ? String((id as { value: unknown }).value)
      : String(id),
}));

// Stub toast so it doesn't blow up in tests.
vi.mock('@/lib/toast', () => ({
  toastReceipt: vi.fn(),
}));

// ---------------------------------------------------------------------------
// Fixtures
// ---------------------------------------------------------------------------

const GRANT_1 = {
  id: 'grant-001',
  consumerId: 'agent-aaa',
  mcpServerId: 'srv-111',
  agentName: 'Claude Agent',
  serverName: 'Auth Server',
  status: 'Active' as const,
  approvedAt: '2026-06-01T00:00:00Z',
  revokedAt: null,
};

const GRANT_2 = {
  id: 'grant-002',
  consumerId: 'agent-bbb',
  mcpServerId: 'srv-222',
  agentName: 'GPT Bridge',
  serverName: 'Data Server',
  status: 'Active' as const,
  approvedAt: '2026-06-02T00:00:00Z',
  revokedAt: null,
};

const SAME_NAME_GRANTS = [
  { ...GRANT_1, consumerId: 'a1111111-0011-4111-a111-111111111111' },
  { ...GRANT_1, id: 'grant-002', consumerId: 'a1111111-0022-4111-a111-111111111111' },
] as const;

const GRANT_NO_NAMES = {
  id: 'grant-003',
  consumerId: 'agent-ccc',
  mcpServerId: 'srv-333',
  agentName: undefined,
  serverName: undefined,
  status: 'Revoked' as const,
  approvedAt: '2026-06-03T00:00:00Z',
  revokedAt: '2026-06-04T00:00:00Z',
};

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

import { Route as GrantsFileRoute } from './grants';

function makeQC() {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: 0 },
      mutations: { retry: false },
    },
  });
}

function renderPage(initialPath = '/grants') {
  const qc = makeQC();
  const rootRoute = createRootRoute({ component: () => <Outlet /> });

  // Build /grants route using the real component and validateSearch. The Agent cell
  // still self-filters this same route (-3 parity, no dedicated agent detail page);
  // the Server cell now links out to /servers/$serverId, so register that as a
  // sibling route for the link to resolve (mirrors sessions.test.tsx).
  const grantsRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/grants',
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    component: GrantsFileRoute.options.component as any,
    validateSearch: GrantsFileRoute.options.validateSearch,
  });

  const serverDetailRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/servers/$serverId',
    component: () => <div>Server detail page</div>,
  });

  const history = createMemoryHistory({ initialEntries: [initialPath] });
  const router = createRouter({
    routeTree: rootRoute.addChildren([grantsRoute, serverDetailRoute]),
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
  mockGrantsList.mockResolvedValue([GRANT_1, GRANT_2]);
  mockGrantsRevoke.mockResolvedValue(undefined);
});

afterEach(() => {
  setLanguage('auto');
});

// ---------------------------------------------------------------------------
// Unfiltered list
// ---------------------------------------------------------------------------

describe('GrantsPage — unfiltered list', () => {
  it('renders all grants when no filter param', async () => {
    renderPage();
    expect(await screen.findByText('Claude Agent')).toBeInTheDocument();
    const table = screen.getByRole('table', { name: 'Permissions' });
    const headers = Array.from(table.querySelectorAll('th'), head => head.textContent);
    expect(headers.slice(0, -1)).toEqual(['Consumer', 'Server', 'Status', 'Granted']);
    for (const row of table.querySelectorAll('tbody tr')) {
      expect(Array.from(row.querySelectorAll('td[data-label]'), cell => cell.getAttribute('data-label')))
        .toEqual(headers.slice(0, -1));
    }
    expect(screen.getByText('GPT Bridge')).toBeInTheDocument();
  });

  it('does not show the filter chip when no filter active', async () => {
    renderPage();
    await screen.findByText('Claude Agent');
    expect(screen.queryByTestId('active-filter-chip')).toBeNull();
  });

  it('renders server names for all grants', async () => {
    renderPage();
    await screen.findByText('Auth Server');
    expect(screen.getByText('Data Server')).toBeInTheDocument();
  });
});

// ---------------------------------------------------------------------------
// Server filter (?server=)
// ---------------------------------------------------------------------------

describe('GrantsPage — ?server= filter', () => {
  it('shows only grants whose mcpServerId matches the filter', async () => {
    renderPage('/grants?server=srv-111');
    expect(await screen.findByText('Claude Agent')).toBeInTheDocument();
    expect(screen.queryByText('GPT Bridge')).toBeNull();
  });

  it('renders ActiveFilterChip when server param is active', async () => {
    renderPage('/grants?server=srv-111');
    await screen.findByText('Claude Agent');
    expect(screen.getByTestId('active-filter-chip')).toBeInTheDocument();
  });

  it('chip label resolves serverName from first matching grant', async () => {
    renderPage('/grants?server=srv-111');
    await screen.findByText('Claude Agent');
    const chip = screen.getByTestId('active-filter-chip');
    expect(chip).toHaveTextContent('Server');
    expect(chip).toHaveTextContent('Auth Server');
  });

  it('clears filter when chip clear button is clicked', async () => {
    renderPage('/grants?server=srv-111');
    await screen.findByText('Claude Agent');
    const clearBtn = screen.getByRole('button', { name: /clear filter/i });
    fireEvent.click(clearBtn);
    // After clearing, both grants should be visible
    await waitFor(() => {
      expect(screen.getByText('GPT Bridge')).toBeInTheDocument();
    });
    expect(screen.queryByTestId('active-filter-chip')).toBeNull();
  });
});

// ---------------------------------------------------------------------------
// Agent filter (?agent=)
// ---------------------------------------------------------------------------

describe('GrantsPage — ?agent= filter', () => {
  it('shows only grants whose consumerId matches the filter', async () => {
    renderPage('/grants?agent=agent-aaa');
    // Wait for chip to appear (means data has loaded and filter is active)
    await waitFor(() => {
      expect(screen.getByTestId('active-filter-chip')).toBeInTheDocument();
    });
    // GPT Bridge should not be visible in the table
    expect(screen.queryByRole('link', { name: 'GPT Bridge' })).toBeNull();
  });

  it('renders ActiveFilterChip when agent param is active', async () => {
    renderPage('/grants?agent=agent-aaa');
    await waitFor(() => {
      expect(screen.getByTestId('active-filter-chip')).toBeInTheDocument();
    });
  });

  it('chip label resolves agentName from first matching grant', async () => {
    renderPage('/grants?agent=agent-aaa');
    const chip = await screen.findByTestId('active-filter-chip');
    expect(chip).toHaveTextContent('Claude Agent');
  });
});

// ---------------------------------------------------------------------------
// Outgoing links: agent cell → self-filters /grants?agent=<consumerId>
// ---------------------------------------------------------------------------

describe('GrantsPage — agent cell self-filters /grants?agent=', () => {
  it('agent name cell is a link when agentName is present', async () => {
    renderPage();
    await screen.findByText('Claude Agent');
    const link = screen.getByRole('link', { name: 'Claude Agent' });
    expect(link).toBeInTheDocument();
  });

  it('agent cell link points to /grants with the consumerId param', async () => {
    renderPage();
    await screen.findByText('Claude Agent');
    const link = screen.getByRole('link', { name: 'Claude Agent' });
    const href = link.getAttribute('href') ?? '';
    expect(href).toContain('/grants');
    expect(href).toContain('agent=agent-aaa');
  });
});

// ---------------------------------------------------------------------------
// Outgoing links: server cell → the server's own detail page /servers/$serverId
// ---------------------------------------------------------------------------

describe('GrantsPage — server cell links to /servers/$serverId', () => {
  it('server name cell is a link when serverName is present', async () => {
    renderPage();
    await screen.findByText('Auth Server');
    const link = screen.getByRole('link', { name: 'Auth Server' });
    expect(link).toBeInTheDocument();
  });

  it('server cell link points to the server\'s own detail page (not a /grants filter)', async () => {
    renderPage();
    await screen.findByText('Auth Server');
    const link = screen.getByRole('link', { name: 'Auth Server' });
    const href = link.getAttribute('href') ?? '';
    expect(href).toBe('/servers/srv-111');
  });
});

// ---------------------------------------------------------------------------
// Tooltip-only when name is absent
// ---------------------------------------------------------------------------

describe('GrantsPage — ID cells when name absent', () => {
  beforeEach(() => {
    mockGrantsList.mockResolvedValue([GRANT_NO_NAMES]);
  });

  it('agent cell renders no link when agentName is undefined', async () => {
    renderPage();
    // Wait for data to load (revoked badge appears)
    await screen.findByText('Revoked');
    // Access-section tabs are links; the data row itself must keep unnamed entities non-linking.
    const row = screen.getByText('Revoked').closest('tr');
    expect(row).not.toBeNull();
    expect(within(row!).queryByRole('link')).toBeNull();
  });
});

// ---------------------------------------------------------------------------
// Filtered-to-empty
// ---------------------------------------------------------------------------

describe('GrantsPage — filtered empty state', () => {
  it('shows scoped empty message when filter matches no grants', async () => {
    renderPage('/grants?server=srv-zzz');
    await waitFor(() => {
      expect(screen.getByTestId('active-filter-chip')).toBeInTheDocument();
    });
    expect(screen.getByText(/no permissions match this filter/i)).toBeInTheDocument();
  });

  it('scopes the hint copy to the server filter (-3 parity)', async () => {
    renderPage('/grants?server=srv-zzz');
    await waitFor(() => {
      expect(screen.getByTestId('active-filter-chip')).toBeInTheDocument();
    });
    expect(screen.getByText(/no consumer has access to .* yet\./i)).toBeInTheDocument();
  });

  it('scopes the hint copy to the agent filter (-3 parity)', async () => {
    renderPage('/grants?agent=agent-zzz');
    await waitFor(() => {
      expect(screen.getByTestId('active-filter-chip')).toBeInTheDocument();
    });
    expect(screen.getByText(/no permissions held by .* yet\./i)).toBeInTheDocument();
  });

  it('chip is still visible when filtered to empty', async () => {
    renderPage('/grants?agent=agent-zzz');
    await waitFor(() => {
      expect(screen.getByTestId('active-filter-chip')).toBeInTheDocument();
    });
  });
});

// ---------------------------------------------------------------------------
// Revoke flow: inline button → ConfirmDialog → mutation.isPending busy state
// ---------------------------------------------------------------------------

describe('GrantsPage — revoke flow', () => {
  it('exposes full IDs for identical names and submits only the keyboard-selected record', async () => {
    mockGrantsList.mockResolvedValue(SAME_NAME_GRANTS);
    const user = userEvent.setup();
    renderPage();

    const buttons = await screen.findAllByRole('button', { name: /revoke/i });
    for (const [index, grant] of SAME_NAME_GRANTS.entries()) {
      expect(within(buttons[index].closest('tr')!).getByText(grant.consumerId)).toBeVisible();
      expect(buttons[index]).toHaveAccessibleName(new RegExp(grant.consumerId));
    }

    buttons[1].focus();
    await user.keyboard('{Enter}');
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(SAME_NAME_GRANTS[1].consumerId)).toBeVisible();
    expect(within(dialog).getByText(GRANT_1.mcpServerId)).toBeVisible();
    expect(within(dialog).queryByText(SAME_NAME_GRANTS[0].consumerId)).toBeNull();
    expect(mockGrantsRevoke).not.toHaveBeenCalled();
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(buttons[1]).toHaveFocus();
    expect(mockGrantsRevoke).not.toHaveBeenCalled();

    await user.keyboard('{Enter}');
    const confirm = within(await screen.findByRole('dialog')).getByRole('button', { name: 'Revoke' });
    await user.dblClick(confirm);
    await waitFor(() => expect(mockGrantsRevoke).toHaveBeenCalledExactlyOnceWith('grant-002'));
  });

  it('uses the full grant ID if the same client and server have two grants', async () => {
    const ids = ['grant-number-0001-same-suffix', 'grant-number-0002-same-suffix'];
    mockGrantsList.mockResolvedValue(ids.map(id => ({ ...GRANT_1, id })));
    renderPage();

    const buttons = await screen.findAllByRole('button', { name: /revoke/i });
    for (const [index, id] of ids.entries()) {
      expect(within(buttons[index].closest('tr')!).getByText(id)).toBeVisible();
      expect(buttons[index]).toHaveAccessibleName(new RegExp(id));
    }
    fireEvent.click(buttons[1]);
    expect(within(await screen.findByRole('dialog')).getByText(ids[1])).toBeVisible();
  });

  it('shows the reviewed grant ID when another grant for the same pair arrives during review', async () => {
    const { qc } = renderPage();
    fireEvent.click((await screen.findAllByRole('button', { name: /revoke/i }))[0]);
    expect(await screen.findByRole('dialog')).toBeInTheDocument();

    mockGrantsList.mockResolvedValue([GRANT_1, GRANT_2, { ...GRANT_1, id: 'grant-added' }]);
    await act(() => qc.invalidateQueries({ queryKey: queryKeys.grants.all }));
    const dialog = within(screen.getByRole('dialog'));
    expect(dialog.getByText(GRANT_1.id)).toBeVisible();
    expect(dialog.queryByText('grant-added')).toBeNull();
    expect(mockGrantsRevoke).not.toHaveBeenCalled();
  });

  it('keeps the real client ID when a shared alias is itself a full ID', async () => {
    const [first, second] = SAME_NAME_GRANTS;
    mockGrantsList.mockResolvedValue(SAME_NAME_GRANTS.map(grant => ({ ...grant, agentName: first.consumerId })));
    renderPage();

    const buttons = await screen.findAllByRole('button', { name: /revoke/i });
    expect(within(buttons[0].closest('tr')!).getAllByText(first.consumerId)).toHaveLength(1);
    expect(within(buttons[1].closest('tr')!).getByText(second.consumerId)).toBeVisible();
    expect(buttons[1]).toHaveAccessibleName(new RegExp(second.consumerId));
    fireEvent.click(buttons[1]);
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText(second.consumerId)).toBeVisible();
    fireEvent.click(dialog.getByRole('button', { name: 'Revoke' }));
    await waitFor(() => expect(mockGrantsRevoke).toHaveBeenCalledExactlyOnceWith(second.id));
  });

  it('falls back to full IDs for blank names and preserves the selection through RU and ES', async () => {
    const grant = { ...SAME_NAME_GRANTS[0], agentName: '  ', serverName: '\u200b', mcpServerId: 'server-1234567890-abc' };
    mockGrantsList.mockResolvedValue([grant]);
    renderPage();

    const button = await screen.findByRole('button', { name: /revoke/i });
    const row = within(button.closest('tr')!);
    expect(row.getByText(grant.consumerId)).toBeVisible();
    expect(row.getByText(grant.mcpServerId)).toBeVisible();
    fireEvent.click(button);
    for (const [language, label] of [['ru', 'Отозвать'], ['es', 'Revocar']] as const) {
      act(() => setLanguage(language));
      const dialog = within(screen.getByRole('dialog'));
      expect(dialog.getByText(grant.consumerId)).toBeVisible();
      expect(dialog.getByText(grant.mcpServerId)).toBeVisible();
      expect(dialog.getByRole('button', { name: label })).toBeEnabled();
    }
    fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revocar' }));
    await waitFor(() => expect(mockGrantsRevoke).toHaveBeenCalledExactlyOnceWith(grant.id));
  });

  it('clears confirmation when the filter changes even if the selected grant remains visible', async () => {
    const { router } = renderPage();
    fireEvent.click((await screen.findAllByRole('button', { name: /revoke/i }))[0]);
    expect(await screen.findByRole('dialog')).toBeInTheDocument();

    await act(() => router.navigate({ to: '/grants', search: { agent: GRANT_1.consumerId } }));
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.getByRole('link', { name: GRANT_1.agentName })).toBeVisible();
    expect(mockGrantsRevoke).not.toHaveBeenCalled();
  });

  it.each([
    ['vanishes', [GRANT_2]],
    ['becomes revoked', [{ ...GRANT_1, status: 'Revoked' }]],
    ['changes name', [{ ...GRANT_1, agentName: 'Renamed' }]],
    ['becomes ambiguous', [GRANT_1, { ...GRANT_2, id: GRANT_1.id }]],
  ])('clears confirmation when the refreshed selection %s', async (_description, grants) => {
    const { qc } = renderPage();
    fireEvent.click((await screen.findAllByRole('button', { name: /revoke/i }))[0]);
    expect(await screen.findByRole('dialog')).toBeInTheDocument();

    mockGrantsList.mockResolvedValue(grants);
    await act(() => qc.invalidateQueries({ queryKey: queryKeys.grants.all }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(mockGrantsRevoke).not.toHaveBeenCalled();
  });

  it('checks the cache again even when the refreshed grant has not yet been rendered', async () => {
    const { qc } = renderPage();
    fireEvent.click((await screen.findAllByRole('button', { name: /revoke/i }))[0]);
    const confirm = within(await screen.findByRole('dialog')).getByRole('button', { name: 'Revoke' });

    act(() => {
      qc.setQueryData(queryKeys.grants.all, [{ ...GRANT_1, consumerId: 'replacement-agent' }, GRANT_2]);
      fireEvent.click(confirm);
    });
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(mockGrantsRevoke).not.toHaveBeenCalled();
  });

  it('keeps another selection open when a prior confirmed revoke finishes', async () => {
    let resolveRevoke!: () => void;
    mockGrantsRevoke.mockImplementationOnce(() => new Promise<void>(resolve => { resolveRevoke = resolve; }));
    renderPage();
    fireEvent.click((await screen.findAllByRole('button', { name: /revoke/i }))[0]);
    const firstDialog = within(await screen.findByRole('dialog'));
    fireEvent.click(firstDialog.getByRole('button', { name: 'Revoke' }));
    await waitFor(() => expect(mockGrantsRevoke).toHaveBeenCalledExactlyOnceWith(GRANT_1.id));
    fireEvent.click(firstDialog.getByRole('button', { name: 'Cancel' }));

    fireEvent.click(screen.getAllByRole('button', { name: /revoke/i }).find(button => !button.hasAttribute('disabled'))!);
    expect(await screen.findByRole('dialog', { name: /GPT Bridge/ })).toBeInTheDocument();
    mockGrantsList.mockResolvedValue([{ ...GRANT_1, status: 'Revoked' }, GRANT_2]);
    await act(async () => resolveRevoke());
    await waitFor(() => {
      expect(within(screen.getByRole('dialog', { name: /GPT Bridge/ })).getByRole('button', { name: 'Revoke' })).toBeEnabled();
    });
    expect(mockGrantsRevoke).toHaveBeenCalledTimes(1);
  });

  it('keeps one labelled action per personal grant in the responsive layout', async () => {
    const longServer = 'Personal server '.repeat(12).trim();
    mockGrantsList.mockResolvedValue([{ ...GRANT_1, serverName: longServer }, GRANT_NO_NAMES]);
    renderPage();
    expect(await screen.findByRole('link', { name: longServer })).toHaveAttribute('href', '/servers/srv-111');

    const table = screen.getByRole('table');
    const row = within(table).getByRole('row', { name: new RegExp(longServer) });
    expect(table).toHaveClass('access-records');
    expect(within(table).getByRole('columnheader', { name: 'Server' })).toBeInTheDocument();
    for (const label of ['Consumer', 'Server', 'Status', 'Granted']) {
      expect(within(row).getByText(label)).toHaveAttribute('aria-hidden', 'true');
    }
    const actionName = `Revoke access for Claude Agent to ${longServer}`;
    expect(within(table).getAllByRole('button', { name: actionName })).toHaveLength(1);
    expect(within(table).getByRole('button', { name: actionName })).toBe(within(row).getByRole('button'));

    fireEvent.click(within(row).getByRole('button', { name: actionName }));
    const dialog = await screen.findByRole('dialog', { name: `Revoke Claude Agent's access to ${longServer}?` });
    expect(mockGrantsRevoke).not.toHaveBeenCalled();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Revoke' }));
    await waitFor(() => expect(mockGrantsRevoke).toHaveBeenCalledExactlyOnceWith('grant-001'));
  });

  it('opens a confirm dialog naming the agent and server', async () => {
    renderPage();
    await screen.findByText('Claude Agent');
    const revokeButtons = screen.getAllByRole('button', { name: /revoke/i });
    fireEvent.click(revokeButtons[0]);
    expect(
      await screen.findByText("Revoke Claude Agent's access to Auth Server?"),
    ).toBeInTheDocument();
  });

  it('surfaces the inline busy state on the row once the dialog is dismissed mid-flight', async () => {
    // ConfirmDialog documents Cancel as an abort *signal*, not real cancellation — the
    // mutation keeps running in the background. This proves the row's busy state is wired
    // to mutation.isPending independently of the dialog's own (masked-while-open) pending UI.
    let resolveRevoke: () => void = () => {};
    mockGrantsRevoke.mockImplementation(
      () => new Promise<void>((resolve) => { resolveRevoke = resolve; }),
    );
    renderPage();
    await screen.findByText('Claude Agent');
    fireEvent.click(screen.getAllByRole('button', { name: /revoke/i })[0]);
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Revoke' }));

    // Cancel closes the dialog while the mutation is still in flight.
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));

    // The row's inline Revoke button (now unmasked) goes busy ('…') and disables.
    await waitFor(() => {
      const rowButton = screen.getByRole('button', { name: /Revoke access for Claude Agent/ });
      expect(rowButton).toBeDisabled();
      expect(rowButton).toHaveAttribute('aria-busy', 'true');
    });

    resolveRevoke();
    await waitFor(() => {
      expect(screen.getByRole('button', { name: /Revoke access for Claude Agent/ })).toBeEnabled();
    });
  });
});

// ---------------------------------------------------------------------------
// Global empty state
// ---------------------------------------------------------------------------

describe('GrantsPage — global empty state', () => {
  it('renders empty state when no grants at all', async () => {
    mockGrantsList.mockResolvedValue([]);
    renderPage();
    expect(await screen.findByText('No personal permissions yet')).toBeInTheDocument();
  });
});

// ---------------------------------------------------------------------------
// Error state
// ---------------------------------------------------------------------------

describe('GrantsPage — error state', () => {
  it('renders error state when grants query fails', async () => {
    mockGrantsList.mockRejectedValue(new Error('Network error'));
    renderPage();
    expect(await screen.findByText(/could not load permissions/i)).toBeInTheDocument();
  });
});
