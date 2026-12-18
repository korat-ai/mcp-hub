import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { CatalogDto, ServiceRequestDto, SharedServiceListing } from '@/types/api';
import { server } from '../setup';

const employee = 'aa000000-1111-4111-a111-111111111111';
const owner = 'bb000000-1111-4111-b111-111111111111';
const publicationId = '33110000-1111-4111-a111-111111111111';
const revision = '33110000-1111-4111-a111-333333333333';
const endpoint = 'https://localhost/mcp';
const listingPath = `/api/organization-sharing/services/${publicationId}/listing`;
const requestsPath = '/api/organization-sharing/service-requests';
const approvedAt = '2026-05-01T13:47:29Z';
const summary = {
  id: publicationId, name: 'Runbooks / Откат', spaceName: 'Release Space', mode: 'anonymousHttp',
} as const;
const listing: SharedServiceListing = {
  ...summary, accountId: employee, organizationName: 'Release Engineering', approvedAt, revision, requestEndpoint: endpoint,
};
const catalog: CatalogDto = {
  accountId: employee, owned: { spaceId: 'private-space', spaceName: 'Private Space', services: [] },
  shared: { status: 'ready', services: [summary] },
};
const t = catalogMessages.en;
const requests = serviceRequestMessages.en;

function inbox(sent: ServiceRequestDto[] = [], registrationChanged = false) {
  return HttpResponse.json({ accountId: employee, sent, received: [], registrationChanged });
}

function request(status: ServiceRequestDto['status'], overrides: Partial<ServiceRequestDto> = {}): ServiceRequestDto {
  return {
    id: '44a00000-1111-4111-a111-111111111111', version: '55a00000-1111-4111-a111-111111111111',
    status, confirmation: status === 'approved' ? 'returnToApp' : undefined,
    employeeId: employee, employeeName: 'Synthetic Employee', ownerId: owner, ownerName: 'Synthetic Owner',
    clientId: 'release-console', clientName: 'Release Console', organizationName: listing.organizationName,
    spaceName: summary.spaceName, publicationId, revision, name: summary.name, mode: summary.mode, approvedAt,
    resource: endpoint, offlineAccess: false, submittedAt: new Date(Date.now() - 60_000).toISOString(),
    expiresAt: new Date(Date.now() + 86_400_000).toISOString(), ...overrides,
  };
}

function renderCatalog(mobile = false) {
  vi.stubGlobal('matchMedia', (media: string) => ({
    matches: media === '(min-width: 1024px)' && !mobile,
    media, addEventListener: vi.fn(), removeEventListener: vi.fn(),
  }));
  const query = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const history = createMemoryHistory({ initialEntries: ['/app/catalog'] });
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

async function selectListing(user: ReturnType<typeof userEvent.setup>) {
  const shared = within(await screen.findByRole('region', { name: t.shared }));
  await user.click(shared.getByRole('button', { name: /Runbooks/ }));
  return within(await screen.findByRole('region', { name: t.listingRequests }));
}

beforeEach(() => {
  setLanguage('en');
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: employee, displayName: 'Synthetic Employee', primaryEmail: 'employee@example.test',
      providers: [], pendingEmailChange: null,
    })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get('/api/catalog', () => HttpResponse.json(catalog)),
    http.get(listingPath, () => HttpResponse.json(listing)),
    http.get(requestsPath, () => inbox()),
  );
});

afterEach(() => {
  act(() => setLanguage('auto'));
  server.events.removeAllListeners('request:start');
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  window.sessionStorage.clear();
});

describe('Starting a request for a shared service', () => {
  it('opens only after fresh listing and empty inbox checks, copying only the shared address with no request side effect', async () => {
    const network = vi.fn();
    server.events.on('request:start', ({ request }) => network(request.method, request.url));
    const { user, history } = renderCatalog();
    await screen.findByText(requests.empty);
    expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();

    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(http.get(requestsPath, async () => { await pending; return inbox(); }));
    const hints = await selectListing(user);
    try {
      expect(await hints.findByText(requests.checking)).toBeVisible();
      expect(hints.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
      expect(hints.queryByText(endpoint)).toBeNull();
    } finally {
      release();
    }

    const guide = await hints.findByRole('button', { name: t.requestGuideTitle });
    expect(guide).toHaveAttribute('aria-expanded', 'false');
    expect(hints.queryByText(endpoint)).toBeNull();
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    const beforeOpen = network.mock.calls.length;
    await user.click(guide);
    expect(guide).toHaveAttribute('aria-expanded', 'true');
    expect(hints.getByText(endpoint)).toBeVisible();
    expect(hints.getByText(t.requestGuideOpenApp)).toBeVisible();
    expect(hints.getByText(t.requestGuideChooseService)).toBeVisible();
    expect(hints.getByText(t.requestGuideSubmit)).toBeVisible();
    expect(hints.getByText(publicationId.slice(0, 8)).closest('code')).toHaveTextContent(publicationId.replaceAll('-', ''));
    expect(hints.queryByRole('link')).toBeNull();
    expect(write).not.toHaveBeenCalled();

    await user.click(hints.getByRole('button', { name: t.requestGuideCopyAddress }));
    expect(write).toHaveBeenCalledExactlyOnceWith(endpoint);
    expect(await navigator.clipboard.readText()).toBe(endpoint);
    expect(await hints.findByText(t.copied)).toBeVisible();
    expect(network.mock.calls.slice(beforeOpen)).toEqual([]);
    expect(history.location.href).toBe('/app/catalog');
    await user.click(guide);
    expect(guide).toHaveAttribute('aria-expanded', 'false');
    expect(hints.queryByText(endpoint)).toBeNull();
  });

  it('keeps the shared address and manual fallback on a mobile disclosure when the language changes', async () => {
    const { user } = renderCatalog(true);
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.requestGuideTitle }));
    const write = vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValue(new Error('Clipboard unavailable'));
    await user.click(hints.getByRole('button', { name: t.requestGuideCopyAddress }));
    expect(await hints.findByText(t.requestGuideCopyFallback)).toBeVisible();
    expect(hints.getByText(endpoint).closest('code')).toHaveClass('select-all');

    for (const locale of ['ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const translated = catalogMessages[locale];
      expect(hints.getByRole('button', { name: translated.requestGuideTitle })).toHaveAttribute('aria-expanded', 'true');
      expect(hints.getByRole('button', { name: translated.requestGuideCopyAddress })).toBeVisible();
      expect(hints.getByText(translated.requestGuideCopyFallback)).toBeVisible();
      expect(hints.getByText(translated.requestGuideOpenApp)).toBeVisible();
      expect(hints.getByText(translated.requestGuideChooseService)).toBeVisible();
      expect(hints.getByText(translated.requestGuideSubmit)).toBeVisible();
      expect(hints.getByText(endpoint)).toBeVisible();
    }
    expect(write).toHaveBeenCalledExactlyOnceWith(endpoint);
  });

  it.each([
    undefined, null, [endpoint], { url: endpoint }, 'http://localhost/mcp', 'https://other.example.test/mcp', 'https://localhost/mcp/private-space',
    'https://localhost/mcp/', 'https://localhost/mcp?next=app', 'https://localhost/mcp#app',
    'https://user@localhost/mcp', 'https://LOCALHOST/mcp', 'https://localhost:443/mcp',
    'https://localhost/%6dcp', ' https://localhost/mcp', '//localhost/mcp',
  ])('preserves the previous guidance for an absent or invalid endpoint %s', async (requestEndpoint) => {
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, requestEndpoint })));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    expect(await hints.findByText(t.listingRequestsFirstStep)).toBeVisible();
    expect(hints.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();
  });

  it.each(['pending', 'approved', 'registrationChanged', 'unavailable'] as const)(
    'withholds the address when the exact inbox state is %s', async (state) => {
      server.use(http.get(requestsPath, () => state === 'unavailable' ? new HttpResponse(null, { status: 503 })
        : state === 'registrationChanged' ? inbox([], true) : inbox([request(state)])));
      const { user } = renderCatalog();
      const hints = await selectListing(user);
      const expected = {
        pending: t.listingRequestPending, approved: requests.employeeReturnToApp,
        registrationChanged: t.listingRequestsRegistrationChanged, unavailable: t.listingRequestsUnavailable,
      }[state];
      expect(await hints.findByText(expected)).toBeVisible();
      expect(hints.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
      expect(hints.queryByText(endpoint)).toBeNull();
    },
  );

  it('removes an open guide during an inbox refresh and restores a closed guide only after a new empty check', async () => {
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.requestGuideTitle }));
    expect(hints.getByText(endpoint)).toBeVisible();
    const queue = within(screen.getByRole('region', { name: requests.sent }));
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(http.get(requestsPath, async () => { await pending; return inbox([request('pending')]); }));
    try {
      await user.click(queue.getByRole('button', { name: requests.refresh }));
      expect(await queue.findByText(requests.checking)).toBeVisible();
      expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
      expect(screen.queryByText(endpoint)).toBeNull();
    } finally {
      release();
    }
    await waitFor(() => expect(screen.getByText(t.listingRequestPending)).toBeVisible());
    expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    server.use(http.get(requestsPath, () => inbox()));
    await user.click(queue.getByRole('button', { name: requests.refresh }));
    expect(await screen.findByRole('button', { name: t.requestGuideTitle })).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByText(endpoint)).toBeNull();
  });

  it.each(['listing', 'inbox'] as const)('rejects guide data when the %s belongs to a different account', async (source) => {
    if (source === 'listing') {
      server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, accountId: owner })));
    } else {
      server.use(http.get(requestsPath, () => HttpResponse.json({ accountId: owner, sent: [], received: [] })));
    }
    const { user } = renderCatalog();
    const shared = within(await screen.findByRole('region', { name: t.shared }));
    await user.click(shared.getByRole('button', { name: /Runbooks/ }));
    await waitFor(() => expect(screen.queryByText(requests.checking)).toBeNull());
    if (source === 'listing') {
      await screen.findByText(t.listingAuthRequired);
    } else {
      await screen.findByText(t.listingRequestsUnavailable);
    }
    expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(screen.queryByText(endpoint)).toBeNull();
  });
});


describe('Returning to the registered app after approval', () => {
  it('discloses the shared address only within the approved request among same-named apps', async () => {
    const approved = request('approved');
    const pending = request('pending', {
      id: '44b00000-1111-4111-a111-111111111111', clientId: 'another-console',
    });
    server.use(http.get(requestsPath, () => inbox([pending, approved])));
    const network = vi.fn();
    server.events.on('request:start', ({ request }) => network(request.method, request.url));
    const { user, history } = renderCatalog();
    const hints = await selectListing(user);
    const guide = await hints.findByRole('button', { name: t.resumeGuideTitle });
    const row = within(guide.closest('li')!);
    expect(hints.getAllByText(approved.clientName)).toHaveLength(2);
    expect(row.getByText(approved.clientId)).toBeVisible();
    expect(row.getByText(requests.approved)).toBeVisible();
    const description = guide.getAttribute('aria-describedby')?.split(' ').map(id => document.getElementById(id));
    expect(description).toHaveLength(2);
    expect(description?.[0]).toHaveTextContent(approved.clientId);
    expect(description?.[1]?.querySelector('code')).toHaveAttribute('title', approved.id);
    expect(row.getByText(requests.expiresAt).parentElement?.querySelector('time')).toHaveAttribute('datetime', approved.expiresAt);
    expect(hints.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(guide).toHaveAttribute('aria-expanded', 'false');
    expect(hints.queryByText(endpoint)).toBeNull();

    const beforeOpen = network.mock.calls.length;
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    guide.focus();
    await user.keyboard('{Enter}');
    expect(guide).toHaveAttribute('aria-expanded', 'true');
    expect(row.getByText(endpoint)).toBeVisible();
    expect(row.getByText(t.resumeGuideOpenApp)).toBeVisible();
    expect(row.getByText(t.resumeGuideReview)).toBeVisible();
    expect(row.getByText(t.resumeGuideConfirm)).toBeVisible();
    expect(row.queryByText(t.requestGuideSubmit)).toBeNull();
    expect(hints.queryByRole('link')).toBeNull();
    expect(write).not.toHaveBeenCalled();
    await user.click(row.getByRole('button', { name: t.requestGuideCopyAddress }));
    expect(write).toHaveBeenCalledExactlyOnceWith(endpoint);
    expect(await row.findByText(t.copied)).toBeVisible();
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
    expect(network.mock.calls.slice(beforeOpen)).toEqual([]);
    expect(history.location.href).toBe('/app/catalog');
    await user.click(guide);
    expect(hints.queryByText(endpoint)).toBeNull();
  });

  it('keeps a failed copy selectable in the mobile resume guide across languages', async () => {
    server.use(http.get(requestsPath, () => inbox([request('approved')])));
    const { user } = renderCatalog(true);
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    const write = vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValue(new Error('Clipboard unavailable'));
    await user.click(hints.getByRole('button', { name: t.requestGuideCopyAddress }));
    expect(await hints.findByText(t.requestGuideCopyFallback)).toBeVisible();
    expect(hints.getByText(endpoint).closest('code')).toHaveClass('select-all');
    for (const locale of ['ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const translated = catalogMessages[locale];
      expect(hints.getByRole('button', { name: translated.resumeGuideTitle })).toHaveAttribute('aria-expanded', 'true');
      expect(hints.getByRole('button', { name: translated.requestGuideCopyAddress })).toBeVisible();
      expect(hints.getByText(translated.requestGuideCopyFallback)).toBeVisible();
      expect(hints.getByText(translated.resumeGuideConfirm)).toBeVisible();
      expect(hints.queryByText(translated.requestGuideSubmit)).toBeNull();
      expect(hints.getByText(endpoint)).toBeVisible();
    }
    expect(write).toHaveBeenCalledExactlyOnceWith(endpoint);
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
  });

  it.each([
    { label: 'pending', row: request('pending'), text: requests.pending },
    { label: 'denied', row: request('denied'), text: requests.denied },
    { label: 'confirmed', row: request('approved', { confirmation: 'confirmed' }), text: requests.confirmationRecorded },
    { label: 'other confirmation', row: request('approved', { confirmation: 'otherConfirmed' }), text: requests.otherRequestConfirmed },
    { label: 'unavailable confirmation', row: request('approved', { confirmation: 'unavailable' }), text: requests.confirmationUnavailable },
    { label: 'missing hint', row: request('approved', { confirmation: undefined }), text: t.listingRequestOwnerApproved },
    { label: 'mismatched resource', row: request('approved', { resource: 'https://other.example.test/mcp' }), text: t.resumeAddressUnverified },
  ])('withholds resume or new requests beside $label, even with withdrawn history', async ({ row, text }) => {
    const withdrawn = request('withdrawn', { id: '44b00000-1111-4111-a111-111111111111' });
    server.use(http.get(requestsPath, () => inbox([withdrawn, row])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    expect(await hints.findByText(text)).toBeVisible();
    expect(hints.getByText(requests.withdrawn)).toBeVisible();
    if (row.confirmation === 'confirmed') expect(hints.getByText(t.confirmedAppCheck)).toBeVisible();
    expect(hints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();
  });

  it.each([undefined, null, 'http://localhost/mcp', 'https://other.example.test/mcp', 'https://localhost/mcp/'])(
    'does not offer resume or a new request for approval with missing or invalid listing endpoint %s', async requestEndpoint => {
      server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, requestEndpoint })),
        http.get(requestsPath, () => inbox([request('approved')])));
      const { user } = renderCatalog();
      const hints = await selectListing(user);
      expect(await hints.findByText(requests.approved)).toBeVisible();
      expect(hints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      expect(hints.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
      expect(hints.queryByText(endpoint)).toBeNull();
    },
  );

  it.each([
    { registrationChanged: true, requestEndpoint: endpoint },
    { registrationChanged: false, requestEndpoint: undefined },
    { registrationChanged: false, requestEndpoint: 'https://other.example.test/mcp' },
  ])('withholds a new request from terminal history when verification is incomplete (%o)', async ({ registrationChanged, requestEndpoint }) => {
    server.use(http.get(requestsPath, () => inbox([request('withdrawn')], registrationChanged)),
      http.get(listingPath, () => HttpResponse.json({ ...listing, requestEndpoint })));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    expect(await hints.findByText(requests.withdrawn)).toBeVisible();
    expect(hints.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();
  });

  it('keeps new-request guidance and both old decisions on mobile in all supported languages', async () => {
    server.use(http.get(requestsPath, () => inbox([
      request('withdrawn'), request('expired', { id: '44b00000-1111-4111-a111-111111111111' }),
    ])));
    const { user } = renderCatalog(true);
    const hints = await selectListing(user);
    const guide = await hints.findByRole('button', { name: t.newRequestGuideTitle });
    expect(guide).toHaveAttribute('aria-expanded', 'false');
    await user.click(guide);
    for (const locale of ['en', 'ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const translated = catalogMessages[locale];
      const historyText = serviceRequestMessages[locale];
      expect(hints.getByRole('button', { name: translated.newRequestGuideTitle })).toHaveAttribute('aria-expanded', 'true');
      expect(hints.getByText(translated.newRequestReview)).toBeVisible();
      expect(hints.getByText(translated.requestGuideSubmit)).toBeVisible();
      expect(hints.getByText(historyText.withdrawn)).toBeVisible();
      expect(hints.getByText(historyText.expired)).toBeVisible();
      expect(hints.getByText(endpoint)).toBeVisible();
    }
  });

  it('does not resume with a changed registration or a previous reviewed revision', async () => {
    const approved = request('approved');
    server.use(http.get(requestsPath, () => inbox([approved], true)));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    expect(await hints.findByText(t.listingRequestsRegistrationChanged)).toBeVisible();
    expect(hints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();

    server.use(http.get(requestsPath, () => inbox([{ ...approved, revision: publicationId }])));
    const queue = within(screen.getByRole('region', { name: requests.sent }));
    await user.click(queue.getByRole('button', { name: requests.refresh }));
    await hints.findByRole('button', { name: t.requestGuideTitle });
    expect(hints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();
  });

  it('removes an open resume on expiry without a network refresh and retains the expired row', async () => {
    const now = Date.now();
    const clock = vi.spyOn(Date, 'now').mockReturnValue(now);
    const approved = request('approved', { expiresAt: new Date(now + 60_000).toISOString() });
    server.use(http.get(requestsPath, () => inbox([approved])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    expect(hints.getByText(endpoint)).toBeVisible();
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    clock.mockReturnValue(now + 61_000);
    // The clipboard action may occur before the next render from the one-second UI clock.
    act(() => hints.getByRole('button', { name: t.requestGuideCopyAddress }).click());
    expect(write).not.toHaveBeenCalled();
    const again = await hints.findByRole('button', { name: t.newRequestGuideTitle }, { timeout: 2_500 });
    expect(again).toHaveAttribute('aria-expanded', 'false');
    expect(hints.getByText(requests.expired)).toBeVisible();
    expect(hints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
  });

  it.each([true, false])('hides an open resume through refresh (success: %s)', async succeeds => {
    const approved = request('approved');
    server.use(http.get(requestsPath, () => inbox([approved])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    const queue = within(screen.getByRole('region', { name: requests.sent }));
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(http.get(requestsPath, async () => {
      await pending;
      return succeeds ? inbox([{ ...approved, confirmation: 'confirmed' }]) : new HttpResponse(null, { status: 503 });
    }));
    try {
      await user.click(queue.getByRole('button', { name: requests.refresh }));
      expect(await queue.findByText(requests.checking)).toBeVisible();
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      expect(screen.queryByText(endpoint)).toBeNull();
    } finally {
      release();
    }
    await waitFor(() => {
      const updatedHints = within(screen.getByRole('region', { name: t.listingRequests }));
      expect(updatedHints.getByText(succeeds ? t.confirmedAppCheck : t.listingRequestsUnavailable)).toBeVisible();
      if (succeeds) expect(updatedHints.getByText(requests.confirmationRecorded)).toBeVisible();
      expect(updatedHints.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
      expect(updatedHints.queryByText(endpoint)).toBeNull();
    });
  });

  it('offers a new request after withdrawal of the remaining approval, preserving all decisions', async () => {
    const approved = request('approved');
    const expired = request('expired', { id: '44b00000-1111-4111-a111-111111111111' });
    let status: ServiceRequestDto['status'] = 'approved';
    const withdraw = vi.fn(() => {
      status = 'withdrawn';
      return new HttpResponse(null, { status: 204 });
    });
    server.use(http.get(requestsPath, () => inbox([expired, {
      ...approved, status, confirmation: status === 'approved' ? 'returnToApp' : null,
    }])), http.post(`${requestsPath}/${approved.id}/withdraw`, withdraw));
    const { user, history } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    const row = within(hints.getByRole('button', { name: t.resumeGuideTitle }).closest('li')!);
    await user.click(row.getByRole('button', { name: t.viewListingRequest }));
    const queue = within(screen.getByRole('region', { name: requests.sent }));
    await user.click(await queue.findByRole('button', { name: requests.withdraw }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: requests.withdraw }));
    expect(await queue.findByText(requests.requestWithdrawn)).toBeVisible();
    expect(withdraw).toHaveBeenCalledTimes(1);
    const again = await hints.findByRole('button', { name: t.newRequestGuideTitle });
    expect(again).toHaveAttribute('aria-expanded', 'false');
    expect(hints.getByText(requests.withdrawn)).toBeVisible();
    expect(hints.getByText(requests.expired)).toBeVisible();
    expect(hints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();

    const network = vi.fn();
    server.events.on('request:start', ({ request }) => network(request.method, request.url));
    await user.click(again);
    expect(hints.getByText(t.newRequestReview)).toBeVisible();
    expect(hints.getByText(t.requestGuideSubmit)).toBeVisible();
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    await user.click(hints.getByRole('button', { name: t.requestGuideCopyAddress }));
    expect(write).toHaveBeenCalledExactlyOnceWith(endpoint);
    expect(JSON.parse(window.sessionStorage.getItem('korat:catalog-return')!)).toEqual({
      accountId: employee, publicationId, revision, expiresAt: expect.any(Number),
    });
    expect(network).not.toHaveBeenCalled();
    expect(history.location.href).toBe('/app/catalog');
  });

  it('discards a former account’s open resume during an authenticated account switch', async () => {
    let accountId = employee;
    server.use(http.get('/api/auth/me', () => HttpResponse.json({
      userId: accountId, displayName: 'Synthetic Employee', primaryEmail: 'employee@example.test',
      providers: [], pendingEmailChange: null,
    })), http.get('/api/catalog', () => HttpResponse.json({ ...catalog, accountId })),
    http.get(listingPath, () => HttpResponse.json({ ...listing, accountId })),
    http.get(requestsPath, () => accountId === employee ? inbox([request('approved')])
      : HttpResponse.json({ accountId, sent: [], received: [] })));
    const { user, query } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    expect(hints.getByText(endpoint)).toBeVisible();
    accountId = owner;
    await act(async () => { await query.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
    await waitFor(() => expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull());
    expect(screen.queryByText(endpoint)).toBeNull();
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
    const nextHints = await selectListing(user);
    expect(await nextHints.findByRole('button', { name: t.requestGuideTitle })).toHaveAttribute('aria-expanded', 'false');
    expect(nextHints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
  });
});

describe('Freshness across open guides', () => {
  it('requires selecting the service again after its reviewed revision changes on focus', async () => {
    let changed = false;
    server.use(http.get(listingPath, () => HttpResponse.json(changed ? { ...listing, revision: publicationId } : listing)),
      http.get(requestsPath, () => inbox(changed ? [] : [request('approved')])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    expect(hints.getByText(endpoint)).toBeVisible();
    changed = true;
    act(() => window.dispatchEvent(new Event('focus')));
    expect(await screen.findByText(t.listingUnavailable)).toBeVisible();
    const inspector = within(screen.getByRole('region', { name: t.details }));
    expect(inspector.queryByText(endpoint)).toBeNull();
    expect(inspector.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(inspector.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    expect(inspector.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
    await user.click(screen.getByRole('button', { name: t.backToRefreshedResults }));
    const refreshed = await selectListing(user);
    expect(await refreshed.findByRole('button', { name: t.requestGuideTitle })).toHaveAttribute('aria-expanded', 'false');
  });

  it.each(['account', 'inbox', 'catalog', 'listing'] as const)(
    'blocks a previously rendered copy control as soon as the %s query begins fetching', async target => {
      server.use(http.get(requestsPath, () => inbox([request('approved')])));
      const { user, query } = renderCatalog();
      const hints = await selectListing(user);
      await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
      const write = vi.spyOn(navigator.clipboard, 'writeText');
      const copy = hints.getByRole('button', { name: t.requestGuideCopyAddress });
      const prefix = {
        account: queryKeys.auth.me(), inbox: ['member-service-requests', employee],
        catalog: ['catalog', employee], listing: ['shared-service-listing', employee],
      }[target];
      const key = query.getQueryCache().findAll({ queryKey: prefix, type: 'active' })[0]?.queryKey;
      expect(key).toBeDefined();
      expect(query.getQueryState(key!)?.fetchStatus).toBe('idle');
      const url = { account: '/api/auth/me', inbox: requestsPath, catalog: '/api/catalog', listing: listingPath }[target];
      let unlock!: () => void;
      const pending = new Promise<void>(resolve => { unlock = resolve; });
      let began!: () => void;
      const started = new Promise<void>(resolve => { began = resolve; });
      server.use(http.get(url, async () => {
        began();
        await pending;
        return new HttpResponse(null, { status: 403 });
      }));
      let refresh!: Promise<void>;
      try {
        // Query state changes synchronously; React has not yet committed the next render.
        act(() => {
          refresh = query.invalidateQueries({ queryKey: key!, exact: true });
          expect(query.getQueryState(key!)?.fetchStatus).toBe('fetching');
          expect(copy).toBeInTheDocument();
          copy.click();
        });
        await started;
        expect(query.getQueryState(key!)?.fetchStatus).toBe('fetching');
        expect(write).not.toHaveBeenCalled();
      } finally {
        unlock();
        await act(async () => { await refresh; });
      }
    },
  );

  it.each(['approved', 'pending', 'denied', 'approved + withdrawn'] as const)(
    'retains global request history without guides when the same revision has conflicting Space names (%s)', async scenario => {
      const status = scenario === 'approved + withdrawn' ? 'approved' : scenario;
      const mismatched = request(status, { spaceName: 'Former synthetic Space' });
      const rows = scenario === 'approved + withdrawn'
        ? [mismatched, request('withdrawn', { id: '44b00000-1111-4111-a111-111111111111' })] : [mismatched];
      server.use(http.get(requestsPath, () => inbox(rows)));
      const { user } = renderCatalog();
      await selectListing(user);
      const queue = within(screen.getByRole('region', { name: requests.sent }));
      expect(await queue.findByText(requests[status])).toBeVisible();
      expect(queue.getByText('Release Engineering · Former synthetic Space · Release Console')).toBeVisible();
      if (scenario === 'approved + withdrawn') expect(queue.getByText(requests.withdrawn)).toBeVisible();
      await waitFor(() => {
        const hints = within(screen.getByRole('region', { name: t.listingRequests }));
        expect(hints.getByText(t.listingRequestsChanged)).toBeVisible();
        expect(hints.queryByText(requests.checking)).toBeNull();
        expect(hints.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
        expect(hints.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
        expect(hints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
        expect(hints.queryByText(endpoint)).toBeNull();
      });
    },
  );

  it('opens the exact request for the same app with different callbacks and scopes', async () => {
    const first = request('approved', { callbackNumber: 1 });
    const second = request('approved', {
      id: '44a00000-1111-4111-a111-111111111113', callbackNumber: 2, offlineAccess: true,
    });
    server.use(http.get(requestsPath, () => inbox([first, second])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    const buttons = await hints.findAllByRole('button', { name: t.resumeGuideTitle });
    expect(buttons).toHaveLength(2);
    await user.click(buttons[1]);
    const row = within(buttons[1].closest('li')!);
    await user.click(row.getByRole('button', { name: t.viewListingRequest }));
    const expanded = document.querySelector('details[open]');
    expect(expanded).toHaveAttribute('data-request-id', second.id);
    expect(expanded).toHaveTextContent('offline_access');
    expect(expanded).toHaveTextContent('Callback number2');
  });
});
