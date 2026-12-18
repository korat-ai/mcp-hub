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

function request(status: 'pending' | 'approved'): ServiceRequestDto {
  return {
    id: '44a00000-1111-4111-a111-111111111111', version: '55a00000-1111-4111-a111-111111111111',
    status, confirmation: status === 'approved' ? 'returnToApp' : undefined,
    employeeId: employee, employeeName: 'Synthetic Employee', ownerId: owner, ownerName: 'Synthetic Owner',
    clientId: 'release-console', clientName: 'Release Console', organizationName: listing.organizationName,
    spaceName: summary.spaceName, publicationId, revision, name: summary.name, mode: summary.mode, approvedAt,
    resource: endpoint, offlineAccess: false, submittedAt: new Date(Date.now() - 60_000).toISOString(),
    expiresAt: new Date(Date.now() + 86_400_000).toISOString(),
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
  return { user: userEvent.setup(), history };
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
