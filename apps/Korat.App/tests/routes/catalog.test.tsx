import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { CatalogDto } from '@/types/api';
import { server } from '../setup';

const owner = 'aa000000-1111-4111-a111-111111111111';
const colleague = 'bb000000-1111-4111-b111-111111111111';
const ownSpaceId = 'catalog-owned-%-space';
const endpoint = 'https://localhost/mcp/catalog-owned-%25-space';
const sameId = '33110000-1111-4111-a111-111111111111';
const ownName = 'Release Rollback';
const spaceName = 'Release Space';
const offlineId = 'owner-local-publisher';
const offlineName = 'Runbook Index';
const path = '/api/catalog';

function emptyCatalog(accountId: string = owner): CatalogDto {
  return {
    accountId,
    owned: { spaceId: ownSpaceId, spaceName, services: [] },
    shared: { status: 'ready', services: [] },
  };
}

function fullCatalog(): CatalogDto {
  const catalog = emptyCatalog();
  catalog.owned.services = [
    { id: sameId, name: ownName, mode: 'http', action: 'setup' },
    { id: offlineId, name: offlineName, mode: 'local', action: 'offline' },
  ];
  catalog.shared.services = [
    { id: sameId, name: ownName, spaceName, mode: 'anonymousHttp' },
    { id: 'listing-another', name: 'Disaster playbook', spaceName: 'Customer Success', mode: 'localProfile' },
  ];
  return catalog;
}

function renderCatalog({
  account = () => owner, initialEntry = '/app/catalog', mobile = false,
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } }),
}: {
  account?: () => string; initialEntry?: string; mobile?: boolean; client?: QueryClient;
} = {}) {
  vi.stubGlobal('matchMedia', (media: string) => ({
    matches: media === '(min-width: 1024px)' && !mobile,
    media, addEventListener: vi.fn(), removeEventListener: vi.fn(),
  }));
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: account(), displayName: 'Synthetic User', primaryEmail: 'synthetic@example.test',
      providers: [], pendingEmailChange: null,
    })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
  );
  const history = createMemoryHistory({ initialEntries: [initialEntry] });
  const router = createRouter({ routeTree, basepath: '/app', history });
  render(
    <ThemeProvider>
      <QueryClientProvider client={client}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
  return { client, user: userEvent.setup(), history };
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('MCP Catalog', () => {
  it('opens from desktop navigation and keeps owned setup separate from a same-name and same-ID shared listing', async () => {
    const requests: string[] = [];
    server.use(http.get(path, ({ request }) => {
      requests.push(new URL(request.url).pathname);
      expect(new URL(request.url).search).toBe('');
      expect(request.cache).toBe('no-store');
      expect(request.credentials).toBe('same-origin');
      return HttpResponse.json(fullCatalog());
    }));

    const { user, history } = renderCatalog({ initialEntry: '/app/' });
    const nav = within(await screen.findByRole('navigation', { name: 'Main' }));
    await user.click(nav.getByRole('link', { name: 'Catalog' }));
    expect(await screen.findByRole('heading', { name: 'MCP Catalog' })).toBeVisible();
    expect(history.location.href).toBe('/app/catalog');
    expect(nav.getByRole('link', { name: 'Catalog' })).toHaveAttribute('aria-current', 'page');

    const owned = within(await screen.findByRole('region', { name: 'Your services' }));
    const shared = within(screen.getByRole('region', { name: 'Shared with you' }));
    const inspect = () => within(screen.getByRole('region', { name: 'Service details' }));

    await user.click(shared.getByRole('button', { name: /Release Rollback.*Listing only/ }));
    expect(inspect().getByText('Listing only')).toBeVisible();
    expect(inspect().queryByRole('button', { name: 'Space connection instructions' })).toBeNull();
    expect(inspect().queryByRole('link')).toBeNull();
    expect(screen.queryByText(endpoint)).toBeNull();

    await user.click(owned.getByRole('button', { name: /Release Rollback.*Space setup/ }));
    const setup = inspect().getByRole('button', { name: 'Space connection instructions' });
    await user.click(setup);
    const dialog = within(await screen.findByRole('dialog', { name: 'Connect an MCP client to your Space' }));
    expect(dialog.getByText(endpoint)).toBeVisible();
    expect(dialog.queryByText('https://localhost/mcp/default')).toBeNull();
    await user.click(dialog.getByRole('button', { name: 'Other MCP clients' }));
    expect(dialog.getByText(/catalog-owned-%25-space/)).toBeVisible();
    await user.keyboard('{Escape}');
    await waitFor(() => expect(setup).toHaveFocus());

    await user.click(owned.getByRole('button', { name: /Runbook Index.*Publisher offline/ }));
    expect(inspect().getByText(/local publisher is offline/)).toBeVisible();
    expect(inspect().getByRole('link', { name: 'View server details' })).toHaveAttribute('href', `/app/servers/${offlineId}`);
    expect(inspect().queryByRole('button', { name: 'Space connection instructions' })).toBeNull();
    expect(history.location.href).toBe('/app/catalog');
    expect(requests).toEqual(['/api/catalog']);
  });

  it('opens from mobile navigation, searches locally and preserves the filter and focus on return', async () => {
    const writes = vi.spyOn(window.Storage.prototype, 'setItem');
    server.use(http.get(path, () => HttpResponse.json(fullCatalog())));
    const { user, history } = renderCatalog({ initialEntry: '/app/servers', mobile: true });
    const nav = within(await screen.findByRole('navigation', { name: 'Mobile navigation' }));
    await user.click(nav.getByRole('link', { name: 'Catalog' }));

    const search = await screen.findByRole('searchbox', { name: 'Search services' });
    await user.keyboard('/');
    await waitFor(() => expect(search).toHaveFocus());
    await user.type(search, 'customer playbook');
    expect(screen.getByText('1 service found')).toBeVisible();
    const group = within(screen.getByRole('region', { name: 'Shared with you' }));
    const row = group.getByRole('button', { name: /Disaster playbook/ });
    await user.click(row);
    const inspector = within(screen.getByRole('region', { name: 'Service details' }));
    await waitFor(() => expect(inspector.getByRole('heading', { name: 'Disaster playbook' })).toHaveFocus());

    await user.click(inspector.getByRole('button', { name: 'Back to results' }));
    expect(search).toHaveValue('customer playbook');
    await waitFor(() => expect(row).toHaveFocus());
    await user.click(row);
    await waitFor(() => expect(inspector.getByRole('heading', { name: 'Disaster playbook' })).toHaveFocus());
    await user.keyboard('{Escape}');
    await waitFor(() => expect(row).toHaveFocus());
    expect(search).toHaveValue('customer playbook');
    await user.click(search);
    await user.clear(search);
    await user.type(search, 'service not present');
    expect(screen.getByText('No matching services')).toBeVisible();
    expect(screen.queryByRole('region', { name: 'Service details' })).toBeNull();
    await user.keyboard('{Escape}');
    expect(search).toHaveValue('');
    expect(screen.getByText('4 services')).toBeVisible();
    expect(history.location.href).toBe('/app/catalog');
    expect(writes.mock.calls.filter(([key]) => key !== 'korat:theme')).toEqual([]);
  });

  it.each(['disabled', 'signIn'] as const)('does not use shared entries while sharing is %s', async (status) => {
    const data = emptyCatalog();
    data.shared = { status, services: fullCatalog().shared.services };
    server.use(http.get(path, () => HttpResponse.json(data)));
    renderCatalog();

    expect(await screen.findByText('No services available yet')).toBeVisible();
    expect(screen.queryByText(/Disaster playbook/)).toBeNull();
    expect(screen.queryByText(endpoint)).toBeNull();
    if (status === 'signIn') {
      expect(screen.getByRole('link', { name: 'Continue with SSO' })).toHaveAttribute(
        'href', '/signin/korat?returnUrl=%2Fapp%2Fcatalog',
      );
    } else {
      expect(screen.queryByRole('link', { name: 'Continue with SSO' })).toBeNull();
    }
  });

  it.each([401, 403, 500])('hides previously authorized data when refresh returns %d', async (status) => {
    const data = fullCatalog();
    let refreshStarted = false;
    let respond!: () => void;
    const pending = new Promise<void>((resolve) => { respond = resolve; });
    let first = true;
    server.use(http.get(path, async () => {
      if (first) {
        first = false;
        return HttpResponse.json(data);
      }
      refreshStarted = true;
      await pending;
      return new HttpResponse('Private error detail', { status });
    }));

    const { user } = renderCatalog();
    expect(await screen.findByRole('region', { name: 'Your services' })).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Refresh catalog' }));
    try {
      await waitFor(() => expect(refreshStarted).toBe(true));
      expect(screen.getByText('Refreshing catalog…')).toBeVisible();
      expect(screen.queryByText(ownName)).toBeNull();
      expect(screen.queryByRole('region', { name: 'Service details' })).toBeNull();
    } finally {
      respond();
    }
    expect(await screen.findByRole('alert')).toHaveTextContent(status === 500
      ? 'Could not load the catalog. Refresh and try again.'
      : 'Sign in again to view your catalog.');
    expect(screen.queryByText('Private error detail')).toBeNull();
    expect(screen.queryByRole('region', { name: 'Your services' })).toBeNull();
    expect(screen.queryByRole('region', { name: 'Shared with you' })).toBeNull();
  });

  it('waits for a live read and refuses a response for a different account', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['catalog', owner], fullCatalog());
    let requested = false;
    let respond!: () => void;
    const pending = new Promise<void>((resolve) => { respond = resolve; });
    server.use(http.get(path, async () => {
      requested = true;
      await pending;
      const data = emptyCatalog(colleague);
      data.owned.services = [{ id: 'other-account', name: 'Other account only', mode: 'http', action: 'setup' }];
      return HttpResponse.json(data);
    }));
    renderCatalog({ client });
    try {
      await waitFor(() => expect(requested).toBe(true));
      expect(screen.getByText('Loading catalog…')).toBeVisible();
      expect(screen.queryByText(ownName)).toBeNull();
      expect(screen.queryByRole('button', { name: 'Space connection instructions' })).toBeNull();
    } finally {
      respond();
    }
    expect(await screen.findByRole('link', { name: 'Sign in' })).toBeVisible();
    expect(screen.queryByText('Other account only')).toBeNull();
    expect(screen.queryByText(ownName)).toBeNull();
  });

  it('drops the previous account’s catalog and search when authenticated identity changes', async () => {
    let account = owner;
    server.use(http.get(path, () => HttpResponse.json(account === owner ? fullCatalog() : emptyCatalog(account))));
    const { user, client } = renderCatalog({ account: () => account });
    await user.type(await screen.findByRole('searchbox', { name: 'Search services' }), 'Release Rollback');
    expect(screen.getByText('2 services found')).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Space connection instructions' }));
    expect(await screen.findByText(endpoint)).toBeVisible();

    account = colleague;
    await act(async () => { await client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });

    expect(await screen.findByText('No services available yet')).toBeVisible();
    expect(screen.getByRole('searchbox', { name: 'Search services' })).toHaveValue('');
    expect(screen.queryByText(ownName)).toBeNull();
    expect(screen.queryByText(endpoint)).toBeNull();
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it.each(['catalog', 'account'])('hides cached results when an offline %s refresh pauses', async (source) => {
    server.use(http.get(path, () => HttpResponse.json(fullCatalog())));
    const { user, client } = renderCatalog();
    const shared = within(await screen.findByRole('region', { name: 'Shared with you' }));
    await user.click(shared.getByRole('button', { name: /Release Rollback.*Listing only/ }));
    try {
      act(() => onlineManager.setOnline(false));
      if (source === 'catalog') {
        await user.click(screen.getByRole('button', { name: 'Refresh catalog' }));
      } else {
        await act(async () => { await client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
      }
      expect(await screen.findByText('You are offline. Reconnect and refresh the catalog.')).toBeVisible();
      expect(screen.queryAllByText(ownName)).toHaveLength(0);
      expect(screen.queryByRole('region', { name: 'Service details' })).toBeNull();
      expect(screen.queryByRole('button', { name: 'Space connection instructions' })).toBeNull();
    } finally {
      act(() => onlineManager.setOnline(true));
    }
    expect(await screen.findByRole('region', { name: 'Shared with you' })).toBeVisible();
  });

  it('does not replace a withdrawn selection with setup for a personal namesake', async () => {
    const data = fullCatalog();
    server.use(http.get(path, () => HttpResponse.json(data)));
    const { user } = renderCatalog();
    const search = await screen.findByRole('searchbox', { name: 'Search services' });
    await user.type(search, 'Rollback');
    const shared = within(screen.getByRole('region', { name: 'Shared with you' }));
    await user.click(shared.getByRole('button', { name: /Release Rollback.*Listing only/ }));
    expect(screen.queryByRole('button', { name: 'Space connection instructions' })).toBeNull();
    data.shared.services = [];
    await user.click(screen.getByRole('button', { name: 'Refresh catalog' }));
    expect(await screen.findByText('No service selected')).toBeInTheDocument();
    expect(screen.getByRole('searchbox', { name: 'Search services' })).toHaveValue('Rollback');
    expect(screen.queryByRole('region', { name: 'Service details' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Space connection instructions' })).toBeNull();
    await user.click(screen.getByRole('button', { name: /Release Rollback.*Space setup/ }));
    expect(screen.getByRole('button', { name: 'Space connection instructions' })).toBeVisible();
  });

  it('removes the withdrawn listing from results and inspector after refreshing', async () => {
    const data = fullCatalog();
    server.use(http.get(path, () => HttpResponse.json(data)));
    const { user } = renderCatalog();
    const search = await screen.findByRole('searchbox', { name: 'Search services' });
    await user.type(search, 'Disaster');
    const shared = within(screen.getByRole('region', { name: 'Shared with you' }));
    await user.click(shared.getByRole('button', { name: /Disaster playbook/ }));
    expect(within(screen.getByRole('region', { name: 'Service details' })).getByText('Listing only')).toBeVisible();

    data.shared.services = [];
    await user.click(screen.getByRole('button', { name: 'Refresh catalog' }));
    expect(await screen.findByText('No matching services')).toBeVisible();
    expect(screen.getByRole('searchbox', { name: 'Search services' })).toHaveValue('Disaster');
    expect(screen.queryByText('Disaster playbook')).toBeNull();
    expect(screen.queryByRole('region', { name: 'Service details' })).toBeNull();
  });
});
