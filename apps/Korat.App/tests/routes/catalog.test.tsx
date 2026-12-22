import { focusManager, onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { CatalogDto, SharedServiceListing } from '@/types/api';
import { server } from '../setup';

const owner = 'aa000000-1111-4111-a111-111111111111';
const colleague = 'bb000000-1111-4111-b111-111111111111';
const ownSpaceId = 'catalog-owned-%-space';
const endpoint = 'https://localhost/mcp/catalog-owned-%25-space';
const sameId = '33110000-1111-4111-a111-111111111111';
const otherId = '33110000-1111-4111-a111-222222222222';
const revision = '33110000-1111-4111-a111-333333333333';
const approvedAt = '2026-05-01T13:47:29.1234567+00:00';
const organizationName = 'Release Engineering';
const ownName = 'Release Rollback';
const spaceName = 'Release Space';
const offlineId = 'owner-local-publisher';
const offlineName = 'Runbook Index';
const path = '/api/catalog';
const listingPath = (id: string) => `/api/organization-sharing/services/${id}/listing`;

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
    { id: otherId, name: 'Disaster playbook', spaceName: 'Customer Success', mode: 'localProfile' },
  ];
  return catalog;
}

function listing(id = sameId, overrides: Partial<SharedServiceListing> = {}): SharedServiceListing {
  const summary = fullCatalog().shared.services.find((service) => service.id === id);
  if (!summary) throw new Error(`Unknown fixture listing ID: ${id}`);
  return { ...summary, accountId: owner, organizationName, revision, approvedAt, ...overrides };
}

function mockListings() {
  server.use(http.get(listingPath(':id'), ({ params }) => HttpResponse.json(listing(String(params.id)))));
}

function details() {
  return within(screen.getByRole('region', { name: 'Service details' }));
}

async function sharedRow(name = ownName) {
  return within(await screen.findByRole('region', { name: 'Shared with you' })).getByRole('button', { name: new RegExp(name) });
}

function deferred() {
  let resolve!: () => void;
  const promise = new Promise<void>((done) => { resolve = done; });
  return { promise, resolve };
}

function productionQueryClient() {
  return new QueryClient({ defaultOptions: { queries: { refetchOnWindowFocus: true, retry: 1, staleTime: 4000 } } });
}

function renderCatalog({
  account = () => owner, initialEntry = '/app/catalog', mobile = false,
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } }),
}: {
  account?: () => string | null; initialEntry?: string; mobile?: boolean; client?: QueryClient;
} = {}) {
  vi.stubGlobal('matchMedia', (media: string) => ({
    matches: (media === '(min-width: 1024px)' && !mobile) || (media === '(max-width: 719px)' && mobile),
    media, addEventListener: vi.fn(), removeEventListener: vi.fn(),
  }));
  server.use(
    http.get('/api/auth/me', () => {
      const userId = account();
      return userId ? HttpResponse.json({
        userId, displayName: 'Synthetic User', primaryEmail: 'synthetic@example.test',
        providers: [], pendingEmailChange: null,
      }) : new HttpResponse(null, { status: 401 });
    }),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get('/api/organization-sharing/service-requests', () => new HttpResponse(null, { status: 404 })),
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
  focusManager.setFocused(undefined);
  onlineManager.setOnline(true);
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
    }), http.get(listingPath(sameId), ({ request }) => {
      const url = new URL(request.url);
      requests.push(url.pathname);
      expect(url.search).toBe('');
      expect(request.cache).toBe('no-store');
      expect(request.credentials).toBe('same-origin');
      expect(request.redirect).toBe('error');
      return HttpResponse.json(listing(sameId, { accountId: owner.replaceAll('-', '').toUpperCase() }));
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
    expect(requests).toEqual([path]);
    expect(screen.queryByText(organizationName)).toBeNull();

    await user.click(shared.getByRole('button', { name: /Release Rollback.*Listing only/ }));
    expect(await inspect().findByText('Listing only')).toBeVisible();
    expect(inspect().getByText(organizationName)).toBeVisible();
    expect(inspect().getByText(spaceName)).toBeVisible();
    expect(inspect().getByText(new Date(approvedAt).toLocaleString('en'))).toHaveAttribute('datetime', approvedAt);
    expect(inspect().getByText(/sends HTTP requests to the remote server without credentials/)).toBeVisible();
    expect(inspect().getByText(/requires separate access/)).toBeVisible();
    expect(screen.queryByText(revision)).toBeNull();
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
    expect(requests).toEqual([path, listingPath(sameId)]);
  });

  it('opens from mobile navigation, searches locally and preserves the filter and focus on return', async () => {
    const writes = vi.spyOn(window.Storage.prototype, 'setItem');
    server.use(http.get(path, () => HttpResponse.json(fullCatalog())));
    mockListings();
    const { user, history } = renderCatalog({ initialEntry: '/app/servers', mobile: true });
    const nav = within(await screen.findByRole('navigation', { name: 'Mobile navigation' }));
    await user.click(nav.getByRole('button', { name: 'More' }));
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
    await waitFor(() => expect(details().getByRole('heading', { name: 'Disaster playbook' })).toHaveFocus());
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

  it('reads a mobile listing only when opened and checks it again on keyboard reopen', async () => {
    const data = fullCatalog();
    data.owned.services = [];
    const recheck = deferred();
    let reads = 0;
    server.use(http.get(path, () => HttpResponse.json(data)), http.get(listingPath(sameId), async () => {
      if (++reads === 1) return HttpResponse.json(listing());
      await recheck.promise;
      return HttpResponse.json(listing(sameId, { organizationName: 'Updated organization' }));
    }));
    const { user } = renderCatalog({ mobile: true });
    const row = await sharedRow();
    expect(row).toHaveAttribute('aria-pressed', 'false');
    expect(reads).toBe(0);
    await user.click(row);
    expect(await details().findByText(organizationName)).toBeVisible();
    await user.keyboard('{Escape}');
    await waitFor(() => expect(row).toHaveFocus());

    act(() => window.dispatchEvent(new Event('focus')));
    act(() => onlineManager.setOnline(false));
    act(() => onlineManager.setOnline(true));
    const refreshedRow = await sharedRow();
    expect(screen.queryByRole('region', { name: 'Service details' })).toBeNull();
    expect(reads).toBe(1);

    refreshedRow.focus();
    await user.keyboard('{Enter}');
    try {
      expect(await details().findByText('Checking the shared listing…')).toBeVisible();
      await waitFor(() => expect(reads).toBe(2));
      expect(screen.queryByText(organizationName)).toBeNull();
    } finally {
      recheck.resolve();
    }
    expect(await details().findByText('Updated organization')).toBeVisible();
    expect(details().getByRole('heading', { name: ownName })).toHaveFocus();
  });

  it('cancels a late response for another shared listing even when the rows have the same name', async () => {
    const slow = deferred();
    const data = fullCatalog();
    data.shared.services[1] = { ...data.shared.services[1], name: ownName };
    let slowSignal: AbortSignal | undefined;
    server.use(http.get(path, () => HttpResponse.json(data)),
      http.get(listingPath(sameId), async ({ request }) => {
        slowSignal = request.signal;
        await slow.promise;
        return HttpResponse.json(listing());
      }), http.get(listingPath(otherId), () => HttpResponse.json(listing(otherId, {
        name: ownName, organizationName: 'Customer engineering',
      }))));
    const { user } = renderCatalog();
    const shared = within(await screen.findByRole('region', { name: 'Shared with you' }));
    await user.click(shared.getByRole('button', { name: /Release Rollback, Release Space/ }));
    try {
      await waitFor(() => expect(slowSignal).toBeDefined());
      await user.click(shared.getByRole('button', { name: /Release Rollback, Customer Success/ }));
      expect(await details().findByText('Customer engineering')).toBeVisible();
      expect(details().getByText(/publisher’s local runtime/)).toBeVisible();
      await waitFor(() => expect(slowSignal?.aborted).toBe(true));
    } finally {
      slow.resolve();
    }
    expect(details().getByText('Customer engineering')).toBeVisible();
    expect(details().queryByText(organizationName)).toBeNull();
    expect(details().queryByRole('link')).toBeNull();
  });

  it.each(['reselect', 'refresh', 'focus', 'visibility', 'reconnect'] as const)('rechecks a visible listing on %s and hides its previous details', async (event) => {
    const recheck = deferred();
    let reads = 0;
    server.use(http.get(path, () => HttpResponse.json(fullCatalog())), http.get(listingPath(sameId), async () => {
      if (++reads === 1) return HttpResponse.json(listing());
      await recheck.promise;
      return HttpResponse.json(listing(sameId, { organizationName: 'Organization after new read' }));
    }));
    const { user } = renderCatalog();
    const row = await sharedRow();
    await user.click(row);
    expect(await details().findByText(organizationName)).toBeVisible();
    try {
      switch (event) {
        case 'reselect': await user.click(row); break;
        case 'refresh': await user.click(screen.getByRole('button', { name: 'Refresh catalog' })); break;
        case 'focus': act(() => window.dispatchEvent(new Event('focus'))); break;
        case 'visibility':
          act(() => focusManager.setFocused(false));
          act(() => focusManager.setFocused(true));
          break;
        case 'reconnect':
          act(() => onlineManager.setOnline(false));
          expect(await screen.findByRole('alert')).toHaveTextContent('You are offline.');
          expect(screen.queryByText(organizationName)).toBeNull();
          act(() => onlineManager.setOnline(true));
          break;
      }
      await waitFor(() => expect(reads).toBeGreaterThanOrEqual(2));
      expect(screen.queryByText(organizationName)).toBeNull();
      expect(screen.getByText('Checking the shared listing…')).toBeVisible();
    } finally {
      recheck.resolve();
    }
    expect(await details().findByText('Organization after new read')).toBeVisible();
    expect(reads).toBe(2);
  });

  it.each(['another publication', 'padded ID', 'another mode', 'invalid revision', 'empty revision', 'impossible date', 'non-UTC date', 'extra field'] as const)(
    'rejects a response with %s and can retry the exact row', async (problem) => {
      const invalid = {
        'another publication': { id: otherId },
        'padded ID': { id: ` ${sameId} ` },
        'another mode': { mode: 'localProfile' },
        'invalid revision': { revision: 'source hint' },
        'empty revision': { revision: '00000000-0000-0000-0000-000000000000' },
        'impossible date': { approvedAt: '2026-02-30T13:47:29Z' },
        'non-UTC date': { approvedAt: '2026-05-01T14:47:29+01:00' },
        'extra field': { endpoint },
      }[problem];
      let attempts = 0;
      server.use(http.get(path, () => HttpResponse.json(fullCatalog())), http.get(listingPath(sameId), () => HttpResponse.json(
        ++attempts === 1 ? { ...listing(), ...invalid } : listing(),
      )));
      const { user } = renderCatalog();
      await user.click(await sharedRow());
      expect(await details().findByRole('alert')).toHaveTextContent('Could not verify the shared listing.');
      expect(screen.queryByText(organizationName)).toBeNull();
      expect(screen.queryByText(endpoint)).toBeNull();
      expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
      await user.click(details().getByRole('button', { name: 'Try again' }));
      expect(await details().findByText(organizationName)).toBeVisible();
      expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
      expect(attempts).toBe(2);
    },
  );

  it.each([
    { kind: 'HTTP failure', response: () => new HttpResponse('private upstream failure', { status: 503 }) },
    { kind: 'network failure', response: () => HttpResponse.error() },
    { kind: 'empty response', response: () => new HttpResponse(null, { status: 204 }) },
    { kind: 'broken JSON', response: () => new HttpResponse('{broken', { headers: { 'Content-Type': 'application/json' } }) },
  ])('offers a retry and keeps previous results private after $kind', async ({ response }) => {
    server.use(http.get(path, () => HttpResponse.json(fullCatalog())), http.get(listingPath(sameId), response));
    const { user } = renderCatalog();
    await user.click(await sharedRow());
    expect(await details().findByRole('alert')).toHaveTextContent('Could not verify the shared listing.');
    expect(details().getByRole('button', { name: 'Try again' })).toBeVisible();
    expect(details().getByRole('button', { name: 'Back to refreshed results' })).toBeVisible();
    expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Release Rollback.*Space setup/ })).toBeNull();
    expect(screen.queryByText('private upstream failure')).toBeNull();
  });

  it.each([
    { mobile: false, returnAction: 'Back to refreshed results' },
    { mobile: true, returnAction: 'Escape' },
  ])('keeps results hidden through a retry and reloads on $returnAction', async ({ mobile, returnAction }) => {
    const pending = deferred();
    let catalogReads = 0;
    let accountReads = 0;
    let listingReads = 0;
    let retrySignal: AbortSignal | undefined;
    server.use(http.get(path, () => {
      if (++catalogReads === 1) return HttpResponse.json(fullCatalog());
      const fresh = emptyCatalog();
      fresh.owned.services = [{ id: otherId, name: 'Fresh Rollback', mode: 'http', action: 'setup' }];
      return HttpResponse.json(fresh);
    }), http.get(listingPath(sameId), async ({ request }) => {
      if (++listingReads === 1) return new HttpResponse(null, { status: 503 });
      retrySignal = request.signal;
      await pending.promise;
      return HttpResponse.json(listing());
    }));
    const { user } = renderCatalog({ mobile, account: () => { accountReads++; return owner; }, client: productionQueryClient() });
    await user.type(await screen.findByRole('searchbox', { name: 'Search services' }), 'Rollback');
    await user.click(await sharedRow());
    expect(await details().findByRole('alert')).toHaveTextContent('Could not verify the shared listing.');
    await user.click(details().getByRole('button', { name: 'Try again' }));
    try {
      await waitFor(() => expect(retrySignal).toBeDefined());
      expect(await details().findByText('Checking the shared listing…')).toBeVisible();
      expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
      expect(catalogReads).toBe(1);
      expect(accountReads).toBe(1);
      if (returnAction === 'Escape') {
        await user.keyboard('{Escape}');
        await waitFor(() => expect(retrySignal?.aborted).toBe(true));
      } else {
        pending.resolve();
        expect(await details().findByText(organizationName)).toBeVisible();
        expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
        await user.click(details().getByRole('button', { name: returnAction }));
      }
      expect(await screen.findByRole('button', { name: /Fresh Rollback/ })).toBeVisible();
    } finally {
      pending.resolve();
    }
    const search = screen.getByRole('searchbox', { name: 'Search services' });
    expect(search).toHaveValue('Rollback');
    await waitFor(() => expect(search).toHaveFocus());
    expect(screen.queryByText(organizationName)).toBeNull();
    expect(screen.queryByRole('button', { name: /Release Rollback/ })).toBeNull();
    expect(catalogReads).toBe(2);
    expect(accountReads).toBe(2);
    expect(listingReads).toBe(2);
  });

  it.each(['window focus', 'tab visibility'] as const)('rechecks a successful retry on %s without reopening the old catalog', async (event) => {
    const recheck = deferred();
    let reads = 0;
    server.use(http.get(path, () => HttpResponse.json(fullCatalog())), http.get(listingPath(sameId), async () => {
      if (++reads === 1) return new HttpResponse(null, { status: 503 });
      if (reads === 2) return HttpResponse.json(listing());
      await recheck.promise;
      return new HttpResponse(null, { status: event === 'window focus' ? 404 : 401 });
    }));
    const { user } = renderCatalog({ client: productionQueryClient() });
    await user.click(await sharedRow());
    await user.click(await details().findByRole('button', { name: 'Try again' }));
    expect(await details().findByText(organizationName)).toBeVisible();
    try {
      if (event === 'window focus') {
        act(() => window.dispatchEvent(new Event('focus')));
      } else {
        act(() => focusManager.setFocused(false));
        act(() => focusManager.setFocused(true));
      }
      await waitFor(() => expect(reads).toBe(3));
      expect(await details().findByText('Checking the shared listing…')).toBeVisible();
      expect(screen.queryByText(organizationName)).toBeNull();
      expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
    } finally {
      recheck.resolve();
    }
    if (event === 'window focus') {
      expect(await details().findByRole('alert')).toHaveTextContent('This shared listing is no longer available.');
    } else {
      expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
    }
    expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
    expect(screen.queryByText(organizationName)).toBeNull();
  });

  it.each(['different account', 401, 403] as const)('hides the whole catalog and offers organization sign-in after %s', async (problem) => {
    let catalogReads = 0;
    let listingReads = 0;
    server.use(http.get(path, () => {
      catalogReads++;
      return HttpResponse.json(fullCatalog());
    }), http.get(listingPath(sameId), () => {
      listingReads++;
      return typeof problem === 'number'
        ? new HttpResponse('private SSO message', { status: problem })
        : HttpResponse.json(listing(sameId, { accountId: colleague }));
    }));
    const { user, history } = renderCatalog({ client: productionQueryClient() });
    await user.click(await sharedRow());
    const signIn = await screen.findByRole('link', { name: 'Continue with SSO' });
    expect(signIn).toHaveAttribute('href', '/signin/korat?returnUrl=%2Fapp%2Fcatalog');
    expect(screen.queryByText(organizationName)).toBeNull();
    expect(screen.queryByText('private SSO message')).toBeNull();
    expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
    expect(screen.queryByRole('region', { name: 'Service details' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Release Rollback.*Space setup/ })).toBeNull();
    expect(screen.queryByText(endpoint)).toBeNull();
    expect(history.location.href).toBe('/app/catalog');

    act(() => focusManager.setFocused(false));
    act(() => focusManager.setFocused(true));
    act(() => onlineManager.setOnline(false));
    expect(await screen.findByRole('alert')).toHaveTextContent('You are offline.');
    act(() => onlineManager.setOnline(true));
    expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
    expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
    expect(catalogReads).toBe(1);
    expect(listingReads).toBe(1);
  });

  it('unlocks the catalog only after an explicit fresh account read followed by a fresh catalog read', async () => {
    const accountRead = deferred();
    const catalogRead = deferred();
    let catalogReads = 0;
    let listingReads = 0;
    let accountReads = 0;
    server.use(http.get(path, async () => {
      if (++catalogReads === 1) return HttpResponse.json(fullCatalog());
      await catalogRead.promise;
      const recovered = emptyCatalog();
      recovered.owned.services = [{ id: sameId, name: 'Verified personal service', mode: 'http', action: 'setup' }];
      return HttpResponse.json(recovered);
    }), http.get(listingPath(sameId), () => {
      listingReads++;
      return new HttpResponse(null, { status: 401 });
    }));
    const { user } = renderCatalog({ client: productionQueryClient() });
    await user.click(await sharedRow());
    expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
    server.use(http.get('/api/auth/me', async ({ request }) => {
      expect(request.cache).toBe('no-store');
      accountReads++;
      await accountRead.promise;
      return HttpResponse.json({ userId: owner, displayName: 'Verified User', primaryEmail: 'verified@example.test' });
    }));
    const refresh = screen.getByRole('button', { name: 'Refresh catalog' });
    try {
      await user.click(refresh);
      await waitFor(() => expect(accountReads).toBe(1));
      expect(refresh).toBeDisabled();
      expect(catalogReads).toBe(1);
      expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
      accountRead.resolve();
      await waitFor(() => expect(catalogReads).toBe(2));
      expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
    } finally {
      accountRead.resolve();
      catalogRead.resolve();
    }
    expect(await screen.findByRole('button', { name: /Verified personal service/ })).toBeVisible();
    expect(screen.queryByRole('button', { name: /Release Rollback/ })).toBeNull();
    expect(listingReads).toBe(1);
  });

  it('keeps the authorization block when its explicit recovery read is interrupted', async () => {
    const interrupted = deferred();
    let reads = 0;
    let signal: AbortSignal | undefined;
    server.use(http.get(path, async ({ request }) => {
      const read = ++reads;
      if (read === 2) {
        signal = request.signal;
        await interrupted.promise;
      }
      return HttpResponse.json(read <= 2 ? fullCatalog() : emptyCatalog());
    }), http.get(listingPath(sameId), () => new HttpResponse(null, { status: 403 })));

    const { user } = renderCatalog({ client: productionQueryClient() });
    await user.click(await sharedRow());
    expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Refresh catalog' }));
    try {
      await waitFor(() => expect(signal).toBeDefined());
      act(() => onlineManager.setOnline(false));
      expect(await screen.findByRole('alert')).toHaveTextContent('You are offline.');
      expect(signal?.aborted).toBe(true);
      act(() => onlineManager.setOnline(true));
      expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
      expect(reads).toBe(2);
      expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
    } finally {
      interrupted.resolve();
    }
    await user.click(screen.getByRole('button', { name: 'Refresh catalog' }));
    expect(await screen.findByText('No services available yet')).toBeVisible();
    expect(reads).toBe(3);
  });

  it.each(['initial load', 'refresh'] as const)('cancels a catalog request interrupted during %s and ignores its eventual response', async (phase) => {
    const held = deferred();
    const firstRequest = phase === 'initial load' ? 1 : 2;
    let reads = 0;
    let heldSignal: AbortSignal | undefined;
    server.use(http.get(path, async ({ request }) => {
      const read = ++reads;
      if (read === firstRequest) {
        heldSignal = request.signal;
        await held.promise;
      }
      return HttpResponse.json(read <= firstRequest ? fullCatalog() : emptyCatalog());
    }));
    const { user } = renderCatalog({ client: productionQueryClient() });
    if (phase === 'refresh') {
      await sharedRow();
      await user.click(screen.getByRole('button', { name: 'Refresh catalog' }));
    }
    try {
      await waitFor(() => expect(heldSignal).toBeDefined());
      act(() => onlineManager.setOnline(false));
      expect(await screen.findByRole('alert')).toHaveTextContent('You are offline.');
      expect(heldSignal?.aborted).toBe(true);
      expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
      act(() => onlineManager.setOnline(true));
      expect(await screen.findByText('No services available yet')).toBeVisible();
      expect(reads).toBe(firstRequest + 1);
    } finally {
      held.resolve();
    }
    expect(screen.queryByRole('button', { name: /Release Rollback.*Space setup/ })).toBeNull();
    expect(screen.queryByRole('region', { name: 'Shared with you' })).toBeNull();
  });

  it.each(['account switch', 'sign-out'] as const)('discards a pending refresh on %s even for a publication ID visible to the next account', async (event) => {
    let account: string | null = owner;
    let reads = 0;
    let pendingSignal: AbortSignal | undefined;
    const pending = deferred();
    server.use(http.get(path, () => HttpResponse.json({ ...fullCatalog(), accountId: account })),
      http.get(listingPath(sameId), async ({ request }) => {
        if (++reads === 1) return HttpResponse.json(listing());
        if (reads === 2) {
          pendingSignal = request.signal;
          await pending.promise;
          return HttpResponse.json(listing(sameId, { organizationName: 'Old account’s late organization' }));
        }
        return HttpResponse.json(listing(sameId, { accountId: colleague, organizationName: 'New account’s organization' }));
      }));
    const { user, client } = renderCatalog({ account: () => account });
    const row = await sharedRow();
    await user.click(row);
    expect(await details().findByText(organizationName)).toBeVisible();
    await user.click(row);
    try {
      await waitFor(() => expect(pendingSignal).toBeDefined());
      account = event === 'sign-out' ? null : colleague;
      await act(async () => { await client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
      await waitFor(() => expect(pendingSignal?.aborted).toBe(true));
      expect(screen.queryByText(organizationName)).toBeNull();
    } finally {
      pending.resolve();
    }

    if (event === 'sign-out') {
      expect(await screen.findByText('Sign in again to view your catalog.')).toBeVisible();
      expect(screen.queryByRole('region', { name: 'Shared with you' })).toBeNull();
      expect(reads).toBe(2);
    } else {
      const newRow = await sharedRow();
      expect(newRow).toHaveAttribute('aria-pressed', 'false');
      expect(reads).toBe(2);
      await user.click(newRow);
      expect(await details().findByText('New account’s organization')).toBeVisible();
    }
    expect(screen.queryByText('Old account’s late organization')).toBeNull();
  });

  it.each([
    { mobile: true, action: 'Escape' },
    { mobile: true, action: 'Back to results' },
    { mobile: false, action: 'Back to refreshed results' },
  ])('blocks stale results after a 404 and returns via $action', async ({ mobile, action }) => {
    let withdrawn = false;
    const requests: string[] = [];
    server.use(http.get(path, () => {
      requests.push(path);
      const data = fullCatalog();
      if (withdrawn) data.shared.services = [];
      return HttpResponse.json(data);
    }), http.get(listingPath(sameId), () => {
      requests.push(listingPath(sameId));
      withdrawn = true;
      return new HttpResponse('private missing publication detail', { status: 404 });
    }));
    const { user } = renderCatalog({ mobile });
    await user.type(await screen.findByRole('searchbox', { name: 'Search services' }), 'Rollback');
    await user.click(await sharedRow());
    expect(await details().findByRole('alert')).toHaveTextContent('This shared listing is no longer available.');
    expect(screen.queryByText('private missing publication detail')).toBeNull();
    expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Release Rollback.*Space setup/ })).toBeNull();
    if (action === 'Escape') {
      await waitFor(() => expect(details().getByRole('heading', { name: 'Service details' })).toHaveFocus());
      await user.keyboard('{Escape}');
    } else {
      await user.click(details().getByRole('button', { name: action }));
    }
    expect(await screen.findByText('1 service found')).toBeVisible();
    const search = screen.getByRole('searchbox', { name: 'Search services' });
    expect(search).toHaveValue('Rollback');
    await waitFor(() => expect(search).toHaveFocus());
    expect(screen.getByRole('button', { name: /Release Rollback.*Space setup/ })).toHaveAttribute('aria-pressed', 'false');
    expect(screen.queryByRole('region', { name: 'Service details' })).toBeNull();
    expect(requests).toEqual([path, listingPath(sameId), path]);
  });

  it('reloads for a newly signed-in nonrecipient when a formerly visible shared listing returns 404', async () => {
    let account = owner;
    const catalogAccounts: string[] = [];
    server.use(http.get(path, () => {
      catalogAccounts.push(account);
      if (account === owner) return HttpResponse.json(fullCatalog());
      const next = emptyCatalog(colleague);
      next.owned.services = [{ id: otherId, name: 'Colleague’s own service', mode: 'http', action: 'setup' }];
      return HttpResponse.json(next);
    }), http.get(listingPath(sameId), () => account === owner
      ? HttpResponse.json(listing()) : new HttpResponse(null, { status: 404 })));

    const { user } = renderCatalog({ account: () => account, client: productionQueryClient() });
    await user.type(await screen.findByRole('searchbox', { name: 'Search services' }), 'Rollback');
    const row = await sharedRow();
    account = colleague;
    await user.click(row);
    expect(await details().findByRole('alert')).toHaveTextContent('This shared listing is no longer available.');
    expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Release Rollback.*Space setup/ })).toBeNull();
    await user.click(details().getByRole('button', { name: 'Back to refreshed results' }));
    expect(await screen.findByRole('button', { name: /Colleague’s own service/ })).toBeVisible();
    const search = screen.getByRole('searchbox', { name: 'Search services' });
    expect(search).toHaveValue('');
    await waitFor(() => expect(search).toHaveFocus());
    expect(screen.queryByRole('button', { name: /Release Rollback/ })).toBeNull();
    expect(screen.queryByText(endpoint)).toBeNull();
    expect(catalogAccounts).toEqual([owner, colleague]);
  });

  it('keeps results blocked when returning from a 404 yields a catalog for a different account', async () => {
    let catalogReads = 0;
    server.use(http.get(path, () => HttpResponse.json(++catalogReads === 1
      ? fullCatalog() : { ...fullCatalog(), accountId: colleague })),
    http.get(listingPath(sameId), () => new HttpResponse(null, { status: 404 })));
    const { user } = renderCatalog({ client: productionQueryClient() });
    await user.click(await sharedRow());
    expect(await details().findByRole('alert')).toHaveTextContent('This shared listing is no longer available.');
    await user.click(details().getByRole('button', { name: 'Back to refreshed results' }));
    expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
    expect(screen.queryByRole('region', { name: 'Catalog results' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Release Rollback/ })).toBeNull();
    expect(screen.queryByText(endpoint)).toBeNull();
    expect(catalogReads).toBe(2);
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
    mockListings();
    const { user, client } = renderCatalog();
    const shared = within(await screen.findByRole('region', { name: 'Shared with you' }));
    await user.click(shared.getByRole('button', { name: /Release Rollback.*Listing only/ }));
    expect(await details().findByText(organizationName)).toBeVisible();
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
    mockListings();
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
    mockListings();
    const { user } = renderCatalog();
    const search = await screen.findByRole('searchbox', { name: 'Search services' });
    await user.type(search, 'Disaster');
    const shared = within(screen.getByRole('region', { name: 'Shared with you' }));
    await user.click(shared.getByRole('button', { name: /Disaster playbook/ }));
    expect(await details().findByText('Listing only')).toBeVisible();

    data.shared.services = [];
    await user.click(screen.getByRole('button', { name: 'Refresh catalog' }));
    expect(await screen.findByText('No matching services')).toBeVisible();
    expect(screen.getByRole('searchbox', { name: 'Search services' })).toHaveValue('Disaster');
    expect(screen.queryByText('Disaster playbook')).toBeNull();
    expect(screen.queryByRole('region', { name: 'Service details' })).toBeNull();
  });
});
