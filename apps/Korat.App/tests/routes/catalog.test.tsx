import { focusManager, onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { catalogMessages } from '@/i18n/catalog';
import { catalogReturnMessages } from '@/i18n/catalogReturn';
import { runtimesMessages } from '@/i18n/runtimes';
import { setLanguage } from '@/i18n';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { CatalogDto, ServiceRequestDto, ServiceRequestsDto, SharedServiceListing } from '@/types/api';
import { expectAccessReviewTime } from '../expectAccessReviewTime';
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
const requestsPath = '/api/organization-sharing/service-requests';
const catalogText = catalogMessages.en;
const requestText = serviceRequestMessages.en;
const registeredAppGuidance = 'To continue, start the connection in a registered app, then choose the service you need.';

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

function serviceRequest(index: number, overrides: Partial<ServiceRequestDto> = {}): ServiceRequestDto {
  const now = Date.now();
  return {
    id: `44a00000-1111-4111-a111-${String(index).padStart(12, '0')}`,
    version: '55a00000-1111-4111-a111-111111111111',
    status: 'approved', confirmation: 'returnToApp',
    employeeId: owner, employeeName: 'Synthetic User', ownerId: colleague, ownerName: 'Synthetic Owner',
    clientId: 'release-console', clientName: 'Release Console',
    organizationName, spaceName, publicationId: sameId, revision, name: ownName, mode: 'anonymousHttp', approvedAt,
    resource: 'https://example.test/mcp/synthetic-release', offlineAccess: false,
    submittedAt: new Date(now - 60_000).toISOString(), expiresAt: new Date(now + 86_400_000).toISOString(),
    ...overrides,
  };
}

function serviceQueue(sent: ServiceRequestDto[], overrides: Partial<ServiceRequestsDto> = {}) {
  return HttpResponse.json({ accountId: owner, sent, received: [], ...overrides });
}

function details() {
  return within(screen.getByRole('region', { name: 'Service details' }));
}

function requestHints() {
  const inspector = screen.queryByRole('region', { name: 'Service details' });
  return inspector && within(inspector).queryByRole('region', { name: catalogText.listingRequests });
}

async function findRequestHints() {
  const inspector = await screen.findByRole('region', { name: 'Service details' });
  return within(await within(inspector).findByRole('region', { name: catalogText.listingRequests }));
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
  serviceRequests = () => new HttpResponse(null, { status: 404 }),
}: {
  account?: () => string | null; initialEntry?: string; mobile?: boolean; client?: QueryClient;
  serviceRequests?: () => Response | Promise<Response>;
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
    http.get(requestsPath, serviceRequests),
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
  cleanup();
  focusManager.setFocused(undefined);
  onlineManager.setOnline(true);
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('shared catalog request guidance', () => {
  beforeEach(() => {
    server.use(http.get(path, () => HttpResponse.json(fullCatalog())));
    mockListings();
  });

  it('distinguishes identical service and Space labels even when both publication references start alike', async () => {
    const data = fullCatalog();
    data.shared.services[1] = { ...data.shared.services[0], id: otherId };
    const ref = (id: string) => id.replaceAll('-', '');
    server.use(http.get(path, () => HttpResponse.json(data)),
      http.get(listingPath(otherId), () => HttpResponse.json(listing(sameId, { id: otherId }))));
    const { user } = renderCatalog({ serviceRequests: () => serviceQueue([
      serviceRequest(1, { clientName: 'First app' }),
      serviceRequest(2, { publicationId: otherId, clientName: 'Second app' }),
    ]) });
    const shared = within(await screen.findByRole('region', { name: 'Shared with you' }));
    expect(shared.getByRole('button', { name: new RegExp(ref(sameId)) })).toBeVisible();
    await user.click(shared.getByRole('button', { name: new RegExp(ref(otherId)) }));
    const hints = await findRequestHints();
    expect(await hints.findByText('Second app')).toBeVisible();
    expect(hints.queryByText('First app')).toBeNull();
    expect(details().getByText(ref(otherId))).toBeVisible();
    expect(details().queryByText(ref(sameId))).toBeNull();
  });

  it('keeps requests with the right publication when only presentation marks distinguish the labels', async () => {
    const data = fullCatalog();
    const marked = { ...data.shared.services[0], id: otherId, name: 'Release Roll\uFE0Eback', spaceName: 'Release Spa\uFE0Fce' };
    data.shared.services[1] = marked;
    const read = vi.fn(() => HttpResponse.json(listing(otherId, marked)));
    server.use(http.get(path, () => HttpResponse.json(data)), http.get(listingPath(otherId), read));
    const { user } = renderCatalog({ serviceRequests: () => serviceQueue([
      serviceRequest(1, { status: 'withdrawn', confirmation: null, withdrawalCheck: 'completed' }),
      serviceRequest(2, { name: marked.name, spaceName: marked.spaceName, publicationId: marked.id, confirmation: 'confirmed' }),
    ]) });
    const shared = within(await screen.findByRole('region', { name: catalogText.shared }));
    const ref = (id: string) => id.replaceAll('-', '');
    expect(shared.getByRole('button', { name: new RegExp(ref(sameId)) })).toBeVisible();
    await user.type(screen.getByRole('searchbox'), 'rollback space');
    expect(shared.getAllByRole('button')).toHaveLength(2);
    const target = shared.getByRole('button', { name: new RegExp(ref(marked.id)) });
    expect(target.textContent).toContain(marked.name);
    expect(target.textContent).toContain(marked.spaceName);
    expect(read).not.toHaveBeenCalled();
    await user.click(target);
    const hints = await findRequestHints();
    expect(await hints.findByText(requestText.approved)).toBeVisible();
    expect(hints.queryByText(requestText.withdrawn)).toBeNull();
    expect(details().getByText(ref(marked.id))).toBeVisible();
    expect(read).toHaveBeenCalledTimes(1);
  });

  it.each([
    ['👩\u200D💻', '👩💻'],
    ['می\u200Cروم', 'میروم'],
  ])('keeps meaningful joiners when searching for %s', async (name, other) => {
    const data = emptyCatalog();
    data.shared.services = [
      { id: sameId, name, spaceName, mode: 'anonymousHttp' },
      { id: otherId, name: other, spaceName, mode: 'anonymousHttp' },
    ];
    server.use(http.get(path, () => HttpResponse.json(data)));
    const { user } = renderCatalog();
    const shared = within(await screen.findByRole('region', { name: catalogText.shared }));
    expect(shared.getAllByRole('button')).toHaveLength(2);
    expect(shared.queryAllByText(requestText.publication, { exact: false })).toHaveLength(0);
    await user.click(screen.getByRole('searchbox'));
    await user.paste(name);
    expect(shared.getByRole('button').textContent).toContain(name);
    expect(shared.queryByText(other)).toBeNull();
  });

  it('distinguishes matching display labels even when the browser collapses whitespace', async () => {
    const data = fullCatalog();
    data.shared.services[1] = { ...data.shared.services[0], id: otherId, name: 'Release  Rollback', spaceName: ' Release Space ' };
    server.use(http.get(path, () => HttpResponse.json(data)));
    renderCatalog();
    const shared = within(await screen.findByRole('region', { name: catalogText.shared }));
    for (const id of [sameId, otherId]) {
      expect(shared.getByRole('button', { name: new RegExp(id.replaceAll('-', '')) })).toBeVisible();
    }
  });

  it('distinguishes shared rows with matching visible names and opens the exact publication', async () => {
    const data = emptyCatalog();
    const first = { id: sameId, name: 'Café Rollback', spaceName: 'Release Space', mode: 'anonymousHttp' as const };
    const second = { ...first, id: otherId, name: 'Cafe\u200b\u0301 Roll\u00adback', spaceName: '\ufeffRelease\u2060 Space' };
    const anotherSpace = { ...first, id: '77110000-1111-4111-a111-111111111111', spaceName: 'Support Space' };
    const anotherService = { ...first, id: '88110000-1111-4111-a111-111111111111', name: 'Café Recovery' };
    data.shared.services = [first, second, anotherSpace, anotherService];
    const readListing = vi.fn((id: string) => {
      const summary = data.shared.services.find(service => service.id === id)!;
      return HttpResponse.json({ ...summary, accountId: owner, organizationName, revision, approvedAt });
    });
    server.use(http.get(path, () => HttpResponse.json(data)),
      http.get(listingPath(':id'), ({ params }) => readListing(String(params.id))));
    const { user } = renderCatalog();
    const shared = within(await screen.findByRole('region', { name: catalogText.shared }));
    const firstRef = first.id.replaceAll('-', '');
    const secondRef = second.id.replaceAll('-', '');

    expect(shared.getByRole('button', { name: new RegExp(firstRef) })).toBeVisible();
    const secondRow = shared.getByRole('button', { name: new RegExp(secondRef) });
    expect(secondRow).toBeVisible();
    expect(secondRow.textContent).toContain(second.name);
    expect(secondRow.textContent).toContain(second.spaceName);
    for (const row of [shared.getByRole('button', { name: /Support Space/ }), shared.getByRole('button', { name: /Café Recovery/ })]) {
      expect(row).not.toHaveTextContent(requestText.publication);
      expect(row).not.toHaveAccessibleName(new RegExp(requestText.publication));
    }
    expect(readListing).not.toHaveBeenCalled();
    await user.click(secondRow);
    expect(await details().findByText(secondRef)).toBeVisible();
    expect(details().getByRole('heading', { name: second.name })).toBeVisible();
    expect(details().getByText(second.spaceName, { normalizer: text => text })).toBeVisible();
    expect(details().queryByText(firstRef)).toBeNull();
    expect(readListing.mock.calls).toEqual([[otherId]]);
  });

  it('searches visible service and Space names with plain, composed and copied text', async () => {
    const data = emptyCatalog();
    data.owned.spaceName = 'Release\u200b Space';
    data.owned.services = [{ id: offlineId, name: 'Cafe\u200b\u0301 Roll\u00adback', mode: 'local', action: 'offline' }];
    data.shared.services = [
      { id: sameId, name: 'Café Rollback', spaceName: 'Release Space', mode: 'anonymousHttp' },
      { id: otherId, name: 'Cafe\u200b\u0301 Roll\u00adback', spaceName: '\ufeffRelease\u2060 Space', mode: 'localProfile' },
      { id: '77110000-1111-4111-a111-111111111111', name: 'Café Rollback', spaceName: 'Support Space', mode: 'anonymousHttp' },
    ];
    server.use(http.get(path, () => HttpResponse.json(data)));
    const { user } = renderCatalog();
    const search = await screen.findByRole('searchbox', { name: catalogText.search });
    for (const term of ['rollback release', 'CAFÉ rollback release', 'Cafe\u0301 Roll\u00adback \ufeffRelease\u2060',
      'Caf\uFE0Eé roll\u200Eback rele\uFE0Fase', 'Caf\u200Fé roll\u061Cback release']) {
      await user.clear(search);
      await user.type(search, term);
      expect(search).toHaveValue(term);
      const shared = within(screen.getByRole('region', { name: catalogText.shared }));
      expect(shared.getAllByRole('button')).toHaveLength(2);
      expect(screen.queryByRole('button', { name: /Support Space/ })).toBeNull();
      const owned = within(screen.getByRole('region', { name: catalogText.owned }));
      expect(owned.getAllByRole('button')).toHaveLength(1);
    }
    await user.clear(search);
    await user.type(search, '\u200b\u2060');
    expect(within(screen.getByRole('region', { name: catalogText.shared })).getAllByRole('button')).toHaveLength(3);
  });

  it.each(['listing', 'catalog'])('removes the former employee’s requests if the %s read detects a different account', async source => {
    let account = owner;
    server.use(
      http.get(path, () => HttpResponse.json({ ...fullCatalog(), accountId: account })),
      http.get(listingPath(sameId), () => HttpResponse.json(listing(sameId, { accountId: account }))),
    );
    const { user } = renderCatalog({
      account: () => account,
      client: productionQueryClient(),
      serviceRequests: () => serviceQueue([serviceRequest(1, { clientName: 'Former employee app' })]),
    });
    await user.click(await sharedRow());
    expect(await (await findRequestHints()).findByText(requestText.employeeReturnToApp)).toBeVisible();
    account = colleague;
    await user.click(source === 'listing' ? await sharedRow() : screen.getByRole('button', { name: catalogText.refresh }));
    await screen.findByRole('link', { name: source === 'listing' ? catalogText.continueSso : catalogText.signIn });
    expect(screen.queryByText(requestText.employeeReturnToApp)).toBeNull();
    expect(screen.queryByText('Former employee app')).toBeNull();
  });

  it.each([{ name: 'Changed service' }, { spaceName: 'Changed Space' }, { name: 'Release Roll\u200bback' }, { spaceName: 'Release\u2060 Space' }])(
    'rechecks the catalog instead of mixing old and new labels for %o', async changed => {
      server.use(http.get(listingPath(sameId), () => HttpResponse.json(listing(sameId, changed))));
      const { user } = renderCatalog({ serviceRequests: () => serviceQueue([serviceRequest(1, changed)]) });
      await user.click(await sharedRow());
      expect(await details().findByRole('alert')).toHaveTextContent('Could not verify the shared listing.');
      expect(requestHints()).toBeNull();
      expect(details().getByRole('button', { name: 'Back to refreshed results' })).toBeVisible();
    },
  );

  it('expires an approval that elapsed during the read before the next clock tick', async () => {
    const start = Date.now();
    const clock = vi.spyOn(Date, 'now').mockReturnValue(start);
    const approval = serviceRequest(1, { expiresAt: new Date(start + 200).toISOString() });
    let selected = false;
    const { user } = renderCatalog({ serviceRequests: () => {
      if (!selected) return serviceQueue([]);
      clock.mockReturnValue(start + 400);
      return serviceQueue([approval]);
    } });
    await screen.findByText(requestText.empty);
    selected = true;
    await user.click(await sharedRow());
    const hints = await findRequestHints();
    await hints.findByRole('button', { name: catalogText.viewListingRequest });
    expect(hints.getByText(requestText.expired)).toBeVisible();
    expect(screen.queryByText(requestText.employeeReturnToApp)).toBeNull();
  });

  it('does not attribute an account-wide registration change to a selected publication', async () => {
    const data = fullCatalog();
    data.shared.services[1] = { ...data.shared.services[0], id: otherId };
    server.use(http.get(path, () => HttpResponse.json(data)),
      http.get(listingPath(otherId), () => HttpResponse.json(listing(sameId, { id: otherId }))));
    const anotherPublication = serviceRequest(1);
    const staleRevision = serviceRequest(2, { publicationId: otherId, revision: sameId });
    const matching = serviceRequest(3, { publicationId: otherId, status: 'pending', confirmation: null });
    let rows = [anotherPublication, staleRevision];
    const { user } = renderCatalog({ serviceRequests: () => serviceQueue(rows, { registrationChanged: true }) });
    const shared = within(await screen.findByRole('region', { name: catalogText.shared }));
    await user.click(shared.getByRole('button', { name: new RegExp(otherId.replaceAll('-', '')) }));
    const hints = await findRequestHints();
    expect(await hints.findByText(catalogText.listingRequestsRegistrationChanged)).toBeVisible();
    expect(hints.getByText(registeredAppGuidance)).toBeVisible();
    expect(hints.queryByText(catalogText.listingRequestsFirstStep)).toBeNull();
    expect(hints.queryByText(requestText.approved)).toBeNull();
    expect(hints.queryByRole('button')).toBeNull();

    rows = [...rows, matching];
    await user.click(screen.getByRole('button', { name: catalogText.refresh }));
    const refreshed = await findRequestHints();
    expect(await refreshed.findByText(requestText.pending)).toBeVisible();
    expect(refreshed.getByText(catalogText.listingRequestsRegistrationChanged)).toBeVisible();
    expect(refreshed.queryByText(registeredAppGuidance)).toBeNull();
    expect(refreshed.queryByText(requestText.approved)).toBeNull();
  });

  it('matches only consistent sent requests and opens the exact independent request without a write', async () => {
    const pending = serviceRequest(1, { status: 'pending', confirmation: null });
    const approved = serviceRequest(2, { clientId: 'release-preview' });
    const anotherApp = serviceRequest(3, { clientId: 'incident-assistant', clientName: 'Incident Assistant', confirmation: 'confirmed' });
    const sameApplication = serviceRequest(4, { clientId: approved.clientId, status: 'denied', confirmation: null });
    const inconsistencies: Partial<ServiceRequestDto>[] = [
      { publicationId: otherId }, { revision: otherId }, { mode: 'localProfile' },
      { approvedAt: '2026-05-01T13:47:29.1234568+00:00' }, { name: 'Old label' },
      { spaceName: 'Other Space' }, { organizationName: 'Other Organization' },
    ];
    const sent = [pending, approved, anotherApp, sameApplication,
      ...inconsistencies.map((overrides, index) => serviceRequest(index + 5, overrides))];
    const received = [serviceRequest(20, { employeeId: colleague, ownerId: owner })];
    const write = vi.fn(() => new HttpResponse(null, { status: 204 }));
    let reads = 0;
    server.use(http.post(`${requestsPath}/:id/:action`, write));
    const { user, history } = renderCatalog({ serviceRequests: () => {
      reads++;
      return serviceQueue(sent, { received });
    } });
    const queue = await screen.findByRole('region', { name: requestText.sent });
    const requestDetails = (id: string) => queue.querySelector<HTMLDetailsElement>(`[data-request-id="${id}"]`);
    await waitFor(() => expect(requestDetails(approved.id)).toBeInTheDocument());
    expect(requestHints()).toBeNull();
    const beforeSelection = reads;

    await user.click(await sharedRow());
    const hints = await findRequestHints();
    const buttons = await hints.findAllByRole('button', { name: catalogText.viewListingRequest });
    expect(buttons).toHaveLength(4);
    expect(hints.getAllByText('Release Console')).toHaveLength(3);
    expect(hints.getByText('Incident Assistant')).toBeVisible();
    expect(hints.getAllByText('release-preview')).toHaveLength(2);
    expect(hints.getByText(requestText.pending)).toBeVisible();
    expect(hints.getByText(requestText.employeeReturnToApp)).toBeVisible();
    expect(hints.getByText(requestText.confirmationRecorded)).toBeVisible();
    expect(hints.queryByRole('link')).toBeNull();
    expect(reads).toBeGreaterThan(beforeSelection);

    const approvedRow = hints.getByText(requestText.employeeReturnToApp).closest('li');
    if (!approvedRow) throw new Error('Missing approved catalog request row');
    const viewApproved = within(approvedRow).getByRole('button', { name: catalogText.viewListingRequest });
    viewApproved.focus();
    await user.keyboard('{Enter}');
    await waitFor(() => {
      expect(requestDetails(approved.id)).toHaveAttribute('open');
      expect(requestDetails(approved.id)?.querySelector('summary')).toHaveFocus();
    });
    expect(requestDetails(pending.id)).not.toHaveAttribute('open');
    expect(requestDetails(anotherApp.id)).not.toHaveAttribute('open');
    expect(requestDetails(sameApplication.id)).not.toHaveAttribute('open');
    expect(history.location.href).toBe('/app/catalog');
    expect(write).not.toHaveBeenCalled();
  });

  it('waits for the verified listing and a distinct queue read even when the initial queue response arrives late', async () => {
    const earlyQueue = deferred();
    const selectedListing = deferred();
    const freshQueue = deferred();
    const calls: string[] = [];
    let reads = 0;
    server.use(http.get(listingPath(sameId), async () => {
      calls.push('listing');
      await selectedListing.promise;
      return HttpResponse.json(listing());
    }));
    const { user } = renderCatalog({ serviceRequests: async () => {
      if (++reads === 1) {
        calls.push('initial queue');
        await earlyQueue.promise;
        return serviceQueue([serviceRequest(1, { clientName: 'Earlier application' })]);
      }
      calls.push('fresh queue');
      await freshQueue.promise;
      return serviceQueue([serviceRequest(2, { clientName: 'Current application', confirmation: 'confirmed' })]);
    } });

    try {
      await waitFor(() => expect(calls).toEqual(['initial queue']));
      await user.click(await sharedRow());
      await waitFor(() => expect(calls).toEqual(['initial queue', 'listing']));
      expect(requestHints()).toBeNull();
      await act(async () => selectedListing.resolve());
      await waitFor(() => expect(calls).toContain('fresh queue'));
      await act(async () => earlyQueue.resolve());
      const hints = await findRequestHints();
      expect(hints.getByText(requestText.checking)).toBeVisible();
      expect(hints.queryByRole('button', { name: catalogText.viewListingRequest })).toBeNull();
      expect(screen.queryByText(/Earlier application/)).toBeNull();

      await act(async () => freshQueue.resolve());
      expect(await hints.findByText('Current application')).toBeVisible();
      expect(hints.getByText(requestText.confirmationRecorded)).toBeVisible();
      expect(hints.queryByText(requestText.employeeReturnToApp)).toBeNull();
      expect(calls).toEqual(['initial queue', 'listing', 'fresh queue']);
    } finally {
      earlyQueue.resolve();
      selectedListing.resolve();
      freshQueue.resolve();
    }
  });

  it('ignores a late queue response after switching between same-named shared publications', async () => {
    const data = fullCatalog();
    data.shared.services[1] = { ...data.shared.services[1], name: ownName };
    const slow = deferred();
    const old = serviceRequest(1, { clientName: 'Old application' });
    const fresh = serviceRequest(2, {
      publicationId: otherId, mode: 'localProfile', spaceName: 'Customer Success', clientName: 'Selected application',
    });
    let reads = 0;
    server.use(http.get(path, () => HttpResponse.json(data)), http.get(listingPath(':id'), ({ params }) =>
      HttpResponse.json(listing(String(params.id), { name: ownName }))));
    const { user } = renderCatalog({ serviceRequests: async () => {
      switch (++reads) {
        case 1: return serviceQueue([]);
        case 2:
          await slow.promise;
          return serviceQueue([old]);
        default: return serviceQueue([fresh]);
      }
    } });
    const queue = await screen.findByRole('region', { name: requestText.sent });
    expect(await within(queue).findByText(requestText.empty)).toBeVisible();
    const shared = within(await screen.findByRole('region', { name: 'Shared with you' }));
    await user.click(shared.getByRole('button', { name: /Release Rollback, Release Space/ }));
    try {
      await waitFor(() => expect(reads).toBe(2));
      expect((await findRequestHints()).queryByRole('button', { name: catalogText.viewListingRequest })).toBeNull();
      await user.click(shared.getByRole('button', { name: /Release Rollback, Customer Success/ }));
      const active = await findRequestHints();
      expect(await active.findByText('Selected application')).toBeVisible();
      await act(async () => slow.resolve());
      await waitFor(() => expect(queue.querySelector(`[data-request-id="${fresh.id}"] > summary`)).toHaveTextContent(fresh.clientName));
      expect(active.getByText('Selected application')).toBeVisible();
      expect(screen.queryByText(/Old application/)).toBeNull();
    } finally {
      slow.resolve();
    }
  });

  it('does not accept an in-progress manual queue refresh as the read for a new selection', async () => {
    const manualRead = deferred();
    const currentRead = deferred();
    const early = serviceRequest(1, { clientName: 'Before selection' });
    const current = { ...early, clientName: 'After selection', confirmation: 'confirmed' as const };
    let reads = 0;
    const { user } = renderCatalog({ serviceRequests: async () => {
      switch (++reads) {
        case 1: return serviceQueue([]);
        case 2:
          await manualRead.promise;
          return serviceQueue([early]);
        default:
          await currentRead.promise;
          return serviceQueue([current]);
      }
    } });
    const queue = within(await screen.findByRole('region', { name: requestText.sent }));
    expect(await queue.findByText(requestText.empty)).toBeVisible();
    await user.click(queue.getByRole('button', { name: requestText.refresh }));
    try {
      await waitFor(() => expect(reads).toBe(2));
      await user.click(await sharedRow());
      const hints = await findRequestHints();
      expect(hints.getByText(requestText.checking)).toBeVisible();
      await act(async () => manualRead.resolve());
      await waitFor(() => {
        expect(hints.queryByText('Before selection')).toBeNull();
        expect(reads).toBe(3);
      });
      expect(hints.queryByRole('button', { name: catalogText.viewListingRequest })).toBeNull();
      expect(hints.queryByText(requestText.employeeReturnToApp)).toBeNull();

      await act(async () => currentRead.resolve());
      expect(await hints.findByText('After selection')).toBeVisible();
      expect(hints.getByText(requestText.confirmationRecorded)).toBeVisible();
    } finally {
      manualRead.resolve();
      currentRead.resolve();
    }
  });

  it('shows only the owner decision for missing or unknown guidance and expires an explicit instruction while open', async () => {
    const nullHint = serviceRequest(1, { clientName: 'No app guidance', confirmation: null });
    const unknown = { ...serviceRequest(2, { clientName: 'Unknown app guidance' }), confirmation: 'future-confirmation' };
    const approved = serviceRequest(3, {
      clientName: 'App with verified guidance', expiresAt: new Date(Date.now() + 120_000).toISOString(),
    });
    const reads = vi.fn(() => HttpResponse.json({ accountId: owner, sent: [nullHint, unknown, approved], received: [] }));
    const { user } = renderCatalog({ serviceRequests: reads });
    await user.click(await sharedRow());
    const hints = await findRequestHints();
    expect(await hints.findByText(requestText.employeeReturnToApp)).toBeVisible();
    expect(hints.getAllByText(requestText.approved)).toHaveLength(3);
    expect(hints.getAllByText(catalogText.listingRequestOwnerApproved)).toHaveLength(2);
    expect(hints.queryByText(requestText.confirmationRecorded)).toBeNull();
    const beforeExpiry = reads.mock.calls.length;

    vi.spyOn(Date, 'now').mockReturnValue(Date.parse(approved.expiresAt));

    expect(await hints.findByText(requestText.expired, undefined, { timeout: 2_000 })).toBeVisible();
    expect(hints.queryByText(requestText.employeeReturnToApp)).toBeNull();
    expect(hints.getAllByText(requestText.approved)).toHaveLength(2);
    expect(reads).toHaveBeenCalledTimes(beforeExpiry);
  });

  it.each(['approved', 'registrationChanged'] as const)('hides the %s instruction through a failed queue refresh', async (initial) => {
    const approved = serviceRequest(1);
    const recheck = deferred();
    let result: typeof initial | 'failed' | 'empty' = initial;
    const { user } = renderCatalog({ serviceRequests: async () => {
      if (result === 'failed') {
        await recheck.promise;
        return new HttpResponse(null, { status: 503 });
      }
      return serviceQueue(result === 'approved' ? [approved] : [], { registrationChanged: result === 'registrationChanged' });
    } });
    await user.click(await sharedRow());
    const priorInstruction = initial === 'approved' ? requestText.employeeReturnToApp : registeredAppGuidance;
    expect(await (await findRequestHints()).findByText(priorInstruction)).toBeVisible();
    const queue = within(screen.getByRole('region', { name: requestText.sent }));

    result = 'failed';
    try {
      await user.click(queue.getByRole('button', { name: requestText.refresh }));
      expect(await queue.findByText(requestText.checking)).toBeVisible();
      expect(screen.queryByText(priorInstruction)).toBeNull();
      expect(screen.queryByText(catalogText.listingRequestsFirstStep)).toBeNull();
      expect(screen.queryByText(catalogText.listingRequestsRegistrationChanged)).toBeNull();
    } finally {
      await act(async () => recheck.resolve());
    }
    expect(await queue.findByText(requestText.loadFailed)).toBeVisible();
    const failed = await findRequestHints();
    expect(await failed.findByText(catalogText.listingRequestsUnavailable)).toBeVisible();
    expect(failed.queryByRole('button', { name: catalogText.viewListingRequest })).toBeNull();
    expect(failed.queryByText(catalogText.listingRequestsFirstStep)).toBeNull();
    expect(failed.queryByText(registeredAppGuidance)).toBeNull();
    expect(failed.queryByText(catalogText.listingRequestsRegistrationChanged)).toBeNull();

    result = 'empty';
    await user.click(queue.getByRole('button', { name: requestText.refresh }));
    expect(await queue.findByText(requestText.empty)).toBeVisible();
    expect(await (await findRequestHints()).findByText(catalogText.listingRequestsFirstStep)).toBeVisible();
    expect(screen.queryByText(registeredAppGuidance)).toBeNull();
  });

  it('hides instructions through an offline queue interruption and uses the recorded result after reconnect', async () => {
    const interrupted = deferred();
    const approved = serviceRequest(1);
    let reads = 0;
    const { user } = renderCatalog({ serviceRequests: async () => {
      const read = ++reads;
      if (read === 3) await interrupted.promise;
      return serviceQueue([read <= 3 ? approved : { ...approved, confirmation: 'confirmed' }]);
    } });
    await screen.findByRole('region', { name: requestText.sent });
    const row = await sharedRow();
    await user.click(row);
    expect(await (await findRequestHints()).findByText(requestText.employeeReturnToApp)).toBeVisible();
    await user.click(row);
    try {
      await waitFor(() => expect(reads).toBe(3));
      act(() => onlineManager.setOnline(false));
      expect(await screen.findByText(catalogText.offlineNotice)).toBeVisible();
      expect(requestHints()).toBeNull();
      expect(screen.queryByText(requestText.employeeReturnToApp)).toBeNull();
      await act(async () => interrupted.resolve());
      expect(requestHints()).toBeNull();
    } finally {
      interrupted.resolve();
      act(() => onlineManager.setOnline(true));
    }
    const reconnected = await findRequestHints();
    expect(await reconnected.findByText(requestText.confirmationRecorded)).toBeVisible();
    expect(reconnected.queryByText(requestText.employeeReturnToApp)).toBeNull();
    expect(reconnected.queryByText(catalogText.listingRequestsFirstStep)).toBeNull();
    expect(reconnected.queryByRole('button', { name: catalogText.requestGuideTitle })).toBeNull();
    expect(reconnected.queryByRole('button', { name: catalogText.newRequestGuideTitle })).toBeNull();
    expect(reconnected.queryByText(catalogText.afterDenial)).toBeNull();
    expect(details().getByText('Service listing')).toBeVisible();
    expect(details().getByText('The listing itself does not grant access to tools. Permissions depend on your account and app.')).toBeVisible();
  });

  it.each([{ outcome: 'recorded', succeeds: true }, { outcome: 'uncertain', succeeds: false }])('suppresses approval guidance during a withdrawal with a $outcome outcome', async ({ succeeds }) => {
    const holdDecision = deferred();
    const approved = serviceRequest(1);
    let withdrawn = false;
    const withdraw = vi.fn(async () => {
      await holdDecision.promise;
      withdrawn = succeeds;
      return new HttpResponse(null, { status: succeeds ? 204 : 503 });
    });
    server.use(http.post(`${requestsPath}/${approved.id}/withdraw`, withdraw));
    const { user } = renderCatalog({ serviceRequests: () => serviceQueue([
      withdrawn ? { ...approved, status: 'withdrawn', confirmation: null } : approved,
    ]) });
    await user.click(await sharedRow());
    const hints = await findRequestHints();
    expect(await hints.findByText(requestText.employeeReturnToApp)).toBeVisible();
    await user.click(hints.getByRole('button', { name: catalogText.viewListingRequest }));
    const queue = within(screen.getByRole('region', { name: requestText.sent }));
    await user.click(await queue.findByRole('button', { name: requestText.withdraw }));
    const confirm = within(await screen.findByRole('dialog')).getByRole('button', { name: requestText.withdraw });
    try {
      await user.click(confirm);
      await waitFor(() => expect(withdraw).toHaveBeenCalledTimes(1));
      expect(screen.queryByText(requestText.employeeReturnToApp)).toBeNull();
      const pendingHints = requestHints();
      if (pendingHints) expect(within(pendingHints).queryByRole('button', { name: catalogText.viewListingRequest })).toBeNull();
    } finally {
      await act(async () => holdDecision.resolve());
    }
    expect(await queue.findByText(succeeds ? requestText.requestWithdrawn : requestText.writeFailed)).toBeVisible();
    const finished = await findRequestHints();
    expect(await finished.findByText(succeeds ? requestText.withdrawn : catalogText.listingRequestsUnavailable)).toBeVisible();
    expect(finished.queryByText(requestText.employeeReturnToApp)).toBeNull();
  });
});

describe('MCP Catalog', () => {
  it.each(['en', 'ru', 'es'] as const)('exposes one localized page heading in the Catalog and Runtimes in %s', async locale => {
    act(() => setLanguage(locale));
    try {
      server.use(http.get(path, () => HttpResponse.json(fullCatalog())));
      const { history } = renderCatalog({ mobile: true });
      await screen.findByRole('region', { name: catalogMessages[locale].owned });
      const catalogHeading = screen.getByRole('heading', { level: 1, name: catalogMessages[locale].heading });
      expect(catalogHeading).toBeVisible();
      expect(screen.getAllByRole('heading', { level: 1 })).toEqual([catalogHeading]);

      act(() => history.push('/app/nodes'));
      await screen.findByText(runtimesMessages[locale].empty);
      const runtimeHeading = screen.getByRole('heading', { level: 1, name: runtimesMessages[locale].runtimes });
      expect(runtimeHeading).toHaveClass('sr-only');
      expect(screen.getAllByRole('heading', { level: 1 })).toEqual([runtimeHeading]);
    } finally { act(() => setLanguage('en')); }
  });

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

    await user.click(shared.getByRole('button', { name: /Release Rollback.*Service listing/ }));
    expect(await inspect().findByText('Service listing')).toBeVisible();
    expect(inspect().getByText(organizationName)).toBeVisible();
    expect(inspect().getByText(spaceName)).toBeVisible();
    const publicationTime = inspect().getByText('Publication approved at').nextElementSibling?.querySelector('time');
    expectAccessReviewTime(publicationTime, approvedAt);
    expect(inspect().getByText(/sends HTTP requests to the remote server without credentials/)).toBeVisible();
    expect(inspect().getByText('The listing itself does not grant access to tools. Permissions depend on your account and app.')).toBeVisible();
    expect(screen.queryByText(revision)).toBeNull();
    expect(inspect().queryByRole('button', { name: 'Space connection instructions' })).toBeNull();
    expect(requestHints()).toBeNull();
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
    await user.click(shared.getByRole('button', { name: /Release Rollback.*Service listing/ }));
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
    await user.click(shared.getByRole('button', { name: /Release Rollback.*Service listing/ }));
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

  it.each([false, true])('requires a new deliberate selection after a shared publication disappears on mobile=%s', async mobile => {
    const data = fullCatalog();
    const selectedPublication = data.shared.services[0];
    const namesake = { ...selectedPublication, id: otherId };
    data.shared.services = [selectedPublication, namesake];
    const readListing = vi.fn((id: string) => HttpResponse.json(listing(sameId, { id })));
    server.use(http.get(path, () => HttpResponse.json(data)), http.get(listingPath(':id'), ({ params }) => readListing(String(params.id))));
    const { user, client } = renderCatalog({ mobile });
    const ref = (id: string) => new RegExp(id.replaceAll('-', ''));
    const notice = catalogReturnMessages.en.unavailable;
    const shared = () => within(screen.getByRole('region', { name: catalogText.shared }));

    await user.type(await screen.findByRole('searchbox'), 'Rollback');
    expect(screen.getByText('3 services found')).toBeVisible();
    expect(readListing).not.toHaveBeenCalled();
    await user.click(shared().getByRole('button', { name: ref(sameId) }));
    expect(await details().findByText(organizationName)).toBeVisible();
    expect(details().getByText(sameId.replaceAll('-', ''))).toBeVisible();
    expect(readListing.mock.calls).toEqual([[sameId]]);

    data.shared.services = [namesake];
    await user.click(screen.getByRole('button', { name: catalogText.refresh }));
    expect(await screen.findByText('2 services found')).toBeVisible();
    expect(await screen.findByText(notice)).toBeVisible();
    expect(shared().getByRole('button', { name: /Release Rollback.*Service listing/ })).toHaveAttribute('aria-pressed', 'false');
    expect(within(screen.getByRole('region', { name: catalogText.owned })).getByRole('button', { name: /Release Rollback.*Space setup/ })).toHaveAttribute('aria-pressed', 'false');
    expect(screen.queryByRole('region', { name: catalogText.details })).toBeNull();
    expect(readListing).toHaveBeenCalledTimes(1);

    if (mobile) {
      const account = deferred();
      server.use(http.get('/api/auth/me', async () => {
        await account.promise;
        return HttpResponse.json({ userId: owner, displayName: 'Synthetic User', primaryEmail: 'synthetic@example.test' });
      }));
      const checkingAccount = client.invalidateQueries({ queryKey: queryKeys.auth.me() });
      try {
        expect(await screen.findByText(catalogText.refreshing)).toBeVisible();
        expect(screen.getByRole('searchbox')).toHaveValue('Rollback');
        expect(screen.queryByRole('region', { name: catalogText.shared })).toBeNull();
      } finally {
        account.resolve();
        await act(async () => { await checkingAccount; });
      }
    }

    data.shared.services = [selectedPublication, namesake];
    await user.click(screen.getByRole('button', { name: catalogText.refresh }));
    expect(await screen.findByText('3 services found')).toBeVisible();
    expect(screen.getByText(notice)).toBeVisible();
    expect(screen.getByRole('searchbox')).toHaveValue('Rollback');
    const returned = shared().getByRole('button', { name: ref(sameId) });
    expect(returned).toHaveAttribute('aria-pressed', 'false');
    expect(shared().getByRole('button', { name: ref(otherId) })).toHaveAttribute('aria-pressed', 'false');
    expect(screen.queryByRole('region', { name: catalogText.details })).toBeNull();
    expect(readListing).toHaveBeenCalledTimes(1);

    await user.click(returned);
    expect(await details().findByText(organizationName)).toBeVisible();
    expect(details().getByText(sameId.replaceAll('-', ''))).toBeVisible();
    expect(screen.queryByText(notice)).toBeNull();
    expect(readListing.mock.calls).toEqual([[sameId], [sameId]]);
  });

  it.each(['signIn', 'disabled'] as const)('preserves mobile selection through shared catalog status %s', async status => {
    const data = fullCatalog();
    const ready = data.shared;
    const readListing = vi.fn(() => HttpResponse.json(listing()));
    server.use(http.get(path, () => HttpResponse.json(data)), http.get(listingPath(sameId), readListing));
    const { user } = renderCatalog({ mobile: true });
    await user.click(await sharedRow());
    expect(await within(await screen.findByRole('region', { name: catalogText.details })).findByText(organizationName)).toBeVisible();

    data.shared = { status, services: [] };
    await user.click(screen.getByRole('button', { name: catalogText.refresh }));
    expect(await screen.findByText('2 services')).toBeVisible();
    expect(screen.queryByRole('region', { name: catalogText.shared })).toBeNull();
    expect(screen.queryByRole('region', { name: catalogText.details })).toBeNull();
    expect(screen.queryByText(catalogReturnMessages.en.unavailable)).toBeNull();
    expect(readListing).toHaveBeenCalledTimes(1);

    data.shared = ready;
    await user.click(screen.getByRole('button', { name: catalogText.refresh }));
    expect(await within(await screen.findByRole('region', { name: catalogText.details })).findByText(organizationName)).toBeVisible();
    expect(details().getByRole('heading', { name: ownName })).toBeVisible();
    expect(readListing).toHaveBeenCalledTimes(2);
    expect(screen.queryByText(catalogReturnMessages.en.unavailable)).toBeNull();
  });

  it('remembers a missing selection while the account check hides two catalog reads', async () => {
    const account = deferred();
    const readListing = vi.fn(() => HttpResponse.json(listing()));
    let data = fullCatalog();
    server.use(http.get(path, () => HttpResponse.json(data)), http.get(listingPath(sameId), readListing));
    const { user, client } = renderCatalog();
    await user.click(await sharedRow());
    expect(await details().findByText(organizationName)).toBeVisible();
    server.use(http.get('/api/auth/me', async () => {
      await account.promise;
      return HttpResponse.json({ userId: owner, displayName: 'Synthetic User', primaryEmail: 'synthetic@example.test' });
    }));

    const refreshAccount = client.invalidateQueries({ queryKey: queryKeys.auth.me() });
    try {
      expect(await screen.findByText(catalogText.refreshing)).toBeVisible();
      const key = ['catalog', owner];
      // Both reads may finish before React has a chance to render the first one.
      await act(async () => {
        for (const snapshot of [emptyCatalog(), fullCatalog()]) {
          data = snapshot;
          await client.refetchQueries({ queryKey: key, exact: true });
          expect(client.getQueryData(key)).toEqual(snapshot);
        }
      });
      expect(screen.queryByText(catalogReturnMessages.en.unavailable)).toBeNull();
      expect(screen.queryByRole('region', { name: catalogText.details })).toBeNull();
    } finally {
      account.resolve();
      await act(async () => { await refreshAccount; });
    }

    expect(await sharedRow()).toHaveAttribute('aria-pressed', 'false');
    expect(screen.getByText(catalogReturnMessages.en.unavailable)).toBeVisible();
    expect(readListing).toHaveBeenCalledTimes(1);
  });

  it('does not report a disappearance when a shared selection is filtered out', async () => {
    const reread = deferred();
    server.use(http.get(path, () => HttpResponse.json(fullCatalog())));
    mockListings();
    const { user } = renderCatalog();
    await user.click(await sharedRow());
    expect(await details().findByText(organizationName)).toBeVisible();
    await user.type(screen.getByRole('searchbox'), offlineName);
    expect(screen.getByText('1 service found')).toBeVisible();
    expect(screen.queryByRole('region', { name: catalogText.shared })).toBeNull();
    expect(screen.queryByText(catalogReturnMessages.en.unavailable)).toBeNull();

    server.use(http.get(path, async () => { await reread.promise; return HttpResponse.json(fullCatalog()); }));
    try {
      await user.click(screen.getByRole('button', { name: catalogText.refresh }));
      expect(await screen.findByText(catalogText.refreshing)).toBeVisible();
    } finally { reread.resolve(); }
    expect(await screen.findByText('1 service found')).toBeVisible();
    expect(screen.queryByText(catalogReturnMessages.en.unavailable)).toBeNull();

    await user.clear(screen.getByRole('searchbox'));
    expect(await sharedRow()).toHaveAttribute('aria-pressed', 'true');
    expect(await details().findByText(organizationName)).toBeVisible();
    expect(screen.queryByText(catalogReturnMessages.en.unavailable)).toBeNull();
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
    expect(await details().findByText('Service listing')).toBeVisible();

    data.shared.services = [];
    await user.click(screen.getByRole('button', { name: 'Refresh catalog' }));
    expect(await screen.findByText('No matching services')).toBeVisible();
    expect(screen.getByRole('searchbox', { name: 'Search services' })).toHaveValue('Disaster');
    expect(screen.queryByText('Disaster playbook')).toBeNull();
    expect(screen.queryByRole('region', { name: 'Service details' })).toBeNull();
  });
});


describe('same-tab shared catalog return', () => {
  const returnKey = 'korat:catalog-return';
  const returnLabel = 'Return to service';
  const dismissLabel = 'Dismiss return reminder';
  function seedReturn(overrides: Record<string, unknown> = {}) {
    sessionStorage.setItem(returnKey, JSON.stringify({
      accountId: owner, publicationId: sameId, revision, expiresAt: Date.now() + 30 * 60_000, ...overrides,
    }));
  }
  beforeEach(() => {
    sessionStorage.clear();
    server.use(http.get(path, () => HttpResponse.json(fullCatalog())));
    mockListings();
  });
  afterEach(() => { sessionStorage.clear(); });

  it.each([false, true])('offers explicit exact return and refreshes its requests on mobile=%s', async mobile => {
    seedReturn();
    let listingReads = 0;
    let selected = false;
    server.use(http.get(listingPath(sameId), () => {
      listingReads++;
      selected = true;
      return HttpResponse.json(listing());
    }));
    const { user } = renderCatalog({ mobile, serviceRequests: () => serviceQueue(selected
      ? [serviceRequest(1, { clientName: 'Current app' })] : []) });
    const returnButton = await screen.findByRole('button', { name: returnLabel });
    expect(listingReads).toBe(0);
    expect(screen.queryByText('Current app')).toBeNull();
    await user.click(returnButton);
    const hints = await findRequestHints();
    expect(await hints.findByText('Current app')).toBeVisible();
    expect(listingReads).toBe(1);
    await waitFor(() => expect(details().getByRole('heading', { name: ownName })).toHaveFocus());
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
  });

  it('persists only opaque navigation fields after the explicit guide and survives a same-tab reload', async () => {
    server.use(http.get(listingPath(sameId), () => HttpResponse.json(listing(sameId, { accountId: owner.replaceAll('-', '').toUpperCase(), requestEndpoint: 'https://localhost/mcp' }))));
    const { user } = renderCatalog({ serviceRequests: () => serviceQueue([]) });
    await user.type(await screen.findByRole('searchbox'), ownName);
    await user.click(await sharedRow());
    const guide = await screen.findByRole('button', { name: 'How to request access' });
    expect(sessionStorage.getItem(returnKey)).toBeNull();
    const before = Date.now();
    await user.click(guide);
    const persisted = JSON.parse(sessionStorage.getItem(returnKey)!);
    expect(persisted).toEqual({ accountId: owner, publicationId: sameId, revision, expiresAt: expect.any(Number) });
    expect(persisted.expiresAt).toBeGreaterThanOrEqual(before + 30 * 60_000);
    expect(persisted.expiresAt).toBeLessThanOrEqual(Date.now() + 30 * 60_000);
    expect(screen.getByRole('button', { name: 'Copy address' })).toBeVisible();
    cleanup();
    const returned = renderCatalog({ serviceRequests: () => serviceQueue([serviceRequest(1, { clientName: 'App after reload' })]) });
    await returned.user.click(await screen.findByRole('button', { name: returnLabel }));
    expect(await (await findRequestHints()).findByText('App after reload')).toBeVisible();
    expect(screen.getByRole('searchbox')).toHaveValue('');
  });

  it.each(['', 'Disaster'])('offers the saved return after leaving mobile details with search=%j', async search => {
    let catalogReads = 0;
    server.use(http.get(path, () => {
      catalogReads++;
      return HttpResponse.json(fullCatalog());
    }), http.get(listingPath(sameId), () => HttpResponse.json(listing(sameId, { requestEndpoint: 'https://localhost/mcp' }))));
    const { user } = renderCatalog({ mobile: true, serviceRequests: () => serviceQueue([]) });
    await user.click(await sharedRow());
    await user.click(await screen.findByRole('button', { name: 'How to request access' }));
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
    await user.click(details().getByRole('button', { name: 'Back to results' }));
    if (search) await user.type(await screen.findByRole('searchbox'), search);
    const previousReads = catalogReads;
    act(() => window.dispatchEvent(new Event('focus')));
    await waitFor(() => expect(catalogReads).toBeGreaterThan(previousReads));
    await user.click(await screen.findByRole('button', { name: returnLabel }));
    expect(await details().findByRole('heading', { name: ownName })).toBeVisible();
    expect(screen.getByRole('searchbox')).toHaveValue('');
  });

  it('keeps the guide revision on refresh of the same selection until a new explicit selection', async () => {
    let activeRevision = revision;
    let catalogReads = 0;
    let accountReads = 0;
    let queueReads = 0;
    const read = vi.fn(() => HttpResponse.json(listing(sameId, {
      revision: activeRevision, requestEndpoint: 'https://localhost/mcp',
      organizationName: activeRevision === revision ? organizationName : 'New revision organization',
    })));
    server.use(http.get(path, () => {
      catalogReads++;
      return HttpResponse.json(fullCatalog());
    }), http.get(listingPath(sameId), read));
    const { user } = renderCatalog({
      account: () => { accountReads++; return owner; },
      serviceRequests: () => { queueReads++; return serviceQueue([]); },
    });
    await user.click(await sharedRow());
    const guide = await screen.findByRole('button', { name: 'How to request access' });
    expect(read).toHaveBeenCalledTimes(1);
    const before = { catalogReads, accountReads, queueReads };
    await user.click(guide);
    expect(screen.getByRole('button', { name: 'Copy address' })).toBeVisible();
    expect(read).toHaveBeenCalledTimes(1);
    expect({ catalogReads, accountReads, queueReads }).toEqual(before);

    activeRevision = otherId;
    act(() => window.dispatchEvent(new Event('focus')));
    await waitFor(() => expect(details().getByRole('alert')).toHaveTextContent(catalogText.listingUnavailable));
    expect(read).toHaveBeenCalledTimes(2);
    expect(details().queryByText('New revision organization')).toBeNull();
    expect(sessionStorage.getItem(returnKey)).toBeNull();
    await user.click(screen.getByRole('button', { name: catalogText.backToRefreshedResults }));
    await user.click(await sharedRow());
    expect(await details().findByText('New revision organization')).toBeVisible();
  });

  it('requires a fresh account check even with a recently cached account', async () => {
    seedReturn();
    const client = productionQueryClient();
    client.setQueryData(queryKeys.auth.me(), {
      userId: owner, displayName: 'Synthetic User', primaryEmail: 'synthetic@example.test', providers: [], pendingEmailChange: null,
    });
    let accountReads = 0;
    renderCatalog({ client, account: () => { accountReads++; return colleague; } });
    await waitFor(() => expect(accountReads).toBeGreaterThan(0));
    await waitFor(() => expect(sessionStorage.getItem(returnKey)).toBeNull());
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
    expect(screen.queryByRole('heading', { name: ownName })).toBeNull();
  });

  it('rechecks the account at explicit return and discards a switched account', async () => {
    seedReturn();
    let account = owner;
    const read = vi.fn(() => HttpResponse.json(listing()));
    server.use(http.get(listingPath(sameId), read));
    const { user } = renderCatalog({ account: () => account });
    const button = await screen.findByRole('button', { name: returnLabel });
    account = colleague;
    await user.click(button);
    await waitFor(() => expect(sessionStorage.getItem(returnKey)).toBeNull());
    expect(read).not.toHaveBeenCalled();
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
  });

  it('keeps only the opaque reminder while SSO is required and checks again after sign-in', async () => {
    seedReturn();
    const signedOut = fullCatalog();
    signedOut.shared = { status: 'signIn', services: [] };
    server.use(http.get(path, () => HttpResponse.json(signedOut)));
    renderCatalog();
    await screen.findByRole('link', { name: catalogText.continueSso });
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
    expect(sessionStorage.getItem(returnKey)).not.toBeNull();
    cleanup();
    server.use(http.get(path, () => HttpResponse.json(fullCatalog())));
    const { user } = renderCatalog({ serviceRequests: () => serviceQueue([]) });
    await user.click(await screen.findByRole('button', { name: returnLabel }));
    expect(await details().findByRole('heading', { name: ownName })).toBeVisible();
  });

  it('expires a reminder while the route stays open', async () => {
    seedReturn({ expiresAt: Date.now() + 600 });
    renderCatalog();
    await screen.findByRole('button', { name: returnLabel });
    await waitFor(() => expect(screen.queryByRole('button', { name: returnLabel })).toBeNull());
    expect(sessionStorage.getItem(returnKey)).toBeNull();
  });

  it('does not start a return when the clock has advanced past expiry before the timer runs', async () => {
    const expiresAt = Date.now() + 30 * 60_000;
    seedReturn({ expiresAt });
    let accountReads = 0;
    const read = vi.fn(() => HttpResponse.json(listing()));
    server.use(http.get(listingPath(sameId), read));
    const { user } = renderCatalog({ account: () => { accountReads++; return owner; } });
    const button = await screen.findByRole('button', { name: returnLabel });
    const before = accountReads;
    vi.spyOn(Date, 'now').mockReturnValue(expiresAt + 1);
    await user.click(button);
    await waitFor(() => expect(sessionStorage.getItem(returnKey)).toBeNull());
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
    expect(accountReads).toBe(before);
    expect(read).not.toHaveBeenCalled();
  });

  it.each(['not json', 'null', '[]'])('ignores malformed stored data %s', async raw => {
    sessionStorage.setItem(returnKey, raw);
    const { user } = renderCatalog();
    await user.click(await sharedRow());
    expect(await details().findByRole('heading', { name: ownName })).toBeVisible();
    expect(sessionStorage.getItem(returnKey)).toBeNull();
  });

  it('dismisses the saved return across a route remount', async () => {
    seedReturn();
    const { user } = renderCatalog();
    await user.click(await screen.findByRole('button', { name: dismissLabel }));
    expect(sessionStorage.getItem(returnKey)).toBeNull();
    await waitFor(() => expect(screen.getByRole('searchbox')).toHaveFocus());
    cleanup();
    renderCatalog();
    await sharedRow();
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
  });

  it.each([
    { accountId: colleague }, { expiresAt: Date.now() - 1 }, { revision: 'invalid' },
    { publicationId: 'invalid' }, { unexpectedName: 'Must never persist names' },
    { expiresAt: Date.now() + 24 * 60 * 60_000 },
  ])('discards an invalid or expired reminder: %o', async overrides => {
    seedReturn(overrides);
    renderCatalog();
    await sharedRow();
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
    expect(sessionStorage.getItem(returnKey)).toBeNull();
  });

  it('never substitutes an identically named replacement publication', async () => {
    seedReturn();
    const catalog = fullCatalog();
    catalog.shared.services = [{ ...catalog.shared.services[0], id: otherId }];
    const read = vi.fn(() => HttpResponse.json(listing(sameId, { id: otherId })));
    server.use(http.get(path, () => HttpResponse.json(catalog)), http.get(listingPath(otherId), read));
    renderCatalog();
    await sharedRow();
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
    await waitFor(() => expect(sessionStorage.getItem(returnKey)).toBeNull());
    expect(read).not.toHaveBeenCalled();
  });

  it('rejects a changed revision at explicit return and permits a new ordinary selection', async () => {
    seedReturn();
    server.use(http.get(listingPath(sameId), () => HttpResponse.json(listing(sameId, { revision: otherId }))));
    const { user } = renderCatalog({ serviceRequests: () => serviceQueue([]) });
    await user.click(await screen.findByRole('button', { name: returnLabel }));
    await waitFor(() => expect(details().getByRole('alert')).toHaveTextContent(catalogText.listingUnavailable));
    expect(details().queryByRole('heading', { name: ownName })).toBeNull();
    expect(sessionStorage.getItem(returnKey)).toBeNull();
    await user.click(screen.getByRole('button', { name: catalogText.backToRefreshedResults }));
    await user.click(await sharedRow());
    expect(await details().findByRole('heading', { name: ownName })).toBeVisible();
  });

  it.each(['offline', 'failed catalog'])('withholds a former return button after %s', async failure => {
    seedReturn();
    const { user } = renderCatalog();
    await screen.findByRole('button', { name: returnLabel });
    if (failure === 'offline') act(() => onlineManager.setOnline(false));
    else {
      server.use(http.get(path, () => new HttpResponse(null, { status: 503 })));
      await user.click(screen.getByRole('button', { name: catalogText.refresh }));
      await screen.findByRole('alert');
    }
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
  });

  it('reports a publication disappearing at the click without selecting an owned namesake', async () => {
    seedReturn();
    const { user } = renderCatalog();
    const button = await screen.findByRole('button', { name: returnLabel });
    const current = fullCatalog();
    current.shared.services = [];
    server.use(http.get(path, () => HttpResponse.json(current)));
    await user.click(button);
    expect(await screen.findByText(catalogReturnMessages.en.unavailable)).toBeVisible();
    expect(screen.queryByRole('heading', { name: ownName })).toBeNull();
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
    expect(sessionStorage.getItem(returnKey)).toBeNull();
  });

  it.each(['en', 'ru', 'es'] as const)('localizes the return and dismissal controls in %s', async locale => {
    act(() => setLanguage(locale));
    try {
      seedReturn();
      renderCatalog({ mobile: true });
      expect(await screen.findByRole('button', { name: catalogReturnMessages[locale].returnToService })).toBeVisible();
      expect(screen.getByRole('button', { name: catalogReturnMessages[locale].dismiss })).toBeVisible();
    } finally { act(() => setLanguage('en')); }
  });

  it('does not resurrect a dismissed reminder after a blocked deletion and remount', async () => {
    seedReturn();
    const { user } = renderCatalog();
    const button = await screen.findByRole('button', { name: dismissLabel });
    const blocked = vi.spyOn(Storage.prototype, 'removeItem').mockImplementation(() => { throw new DOMException('Blocked'); });
    await user.click(button);
    cleanup();
    blocked.mockRestore();
    renderCatalog();
    await sharedRow();
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
    expect(sessionStorage.getItem(returnKey)).toBeNull();
  });

  it('keeps the guide and ordinary selection usable when storing a return is blocked', async () => {
    server.use(http.get(listingPath(sameId), () => HttpResponse.json(listing(sameId, { requestEndpoint: 'https://localhost/mcp' }))));
    const { user } = renderCatalog({ serviceRequests: () => serviceQueue([]) });
    await user.click(await sharedRow());
    const guide = await screen.findByRole('button', { name: 'How to request access' });
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('Blocked'); });
    await user.click(guide);
    expect(screen.getByRole('button', { name: 'Copy address' })).toBeVisible();
    await user.click(await sharedRow('Disaster playbook'));
    expect(await details().findByRole('heading', { name: 'Disaster playbook' })).toBeVisible();
  });

  it('keeps normal browsing usable when session storage is blocked', async () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => { throw new DOMException('Blocked'); });
    const { user } = renderCatalog();
    await user.click(await sharedRow());
    expect(await details().findByRole('heading', { name: ownName })).toBeVisible();
    expect(screen.queryByRole('button', { name: returnLabel })).toBeNull();
  });
});
