import { focusManager, onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { flushSync } from 'react-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { queryKeys } from '@/lib/queryKeys';
import { serviceRequestsKey, withdrawalReceiptsKey } from '@/account/serviceRequests';
import { routeTree } from '@/routeTree.gen';
import type { CatalogDto, ServiceRequestDto, ServiceRequestsDto, SharedServiceListing } from '@/types/api';
import { expectAccessReviewTime } from '../expectAccessReviewTime';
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
  act(() => { setLanguage('auto'); focusManager.setFocused(undefined); });
  server.events.removeAllListeners('request:start');
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  window.sessionStorage.clear();
});

const genericLogin = 'env CODEX_HOME="$HOME/Work Codex" codex mcp login "<name>"';
const workLogin = 'env CODEX_HOME="$HOME/Work Codex" codex mcp login work_catalog';

function expectProfileSteps(scope: ReturnType<typeof within>, messages: typeof t, prepared: boolean) {
  const path = scope.getByText(messages.codexWorkDirectory);
  const inspect = scope.getByText(prepared
    ? 'env CODEX_HOME="$HOME/Work Codex" codex mcp get work_catalog'
    : 'env CODEX_HOME="$HOME/Work Codex" codex mcp get "<name>"');
  const verify = scope.getByText(messages.codexWorkCheckAddress);
  const signIn = scope.getByText(messages.codexWorkLogin);
  const login = scope.getByText(prepared ? workLogin : genericLogin);
  const steps = [path, inspect, verify, signIn, login];
  steps.forEach((step, index) => {
    expect(step).toBeVisible();
    if (index > 0) expect(steps[index - 1].compareDocumentPosition(step)).toBe(Node.DOCUMENT_POSITION_FOLLOWING);
  });
  expect(path).toHaveTextContent('macOS');
  expect(path).toHaveTextContent('Linux');
  expect(path).toHaveTextContent('$HOME/Work Codex');
  expect(scope.getAllByText(/codex mcp (get|login)/)).toEqual([inspect, login]);
}

const codexWorkTexts = [
  { locale: 'en', initial: /personal Space separate/, resume: /original entry/, check: /stop and contact IT/, login: /work account.*verified by IT/ },
  { locale: 'ru', initial: /личного Пространства/, resume: /прежнее подключение/, check: /остановитесь и обратитесь в ИТ/, login: /рабочей учётной записью.*проверили в ИТ/ },
  { locale: 'es', initial: /Espacio personal/, resume: /conexión original/, check: /detente y consulta con TI/, login: /cuenta de trabajo.*verificado por TI/ },
] as const;

describe.each(['first', 'again', 'resume'] as const)('Codex work instructions for %s access', state => {
  it.each(codexWorkTexts)('offers optional localized instructions without actions in $locale', async ({ locale, initial, resume, check, login }) => {
    if (state !== 'first') {
      server.use(http.get(requestsPath, () => inbox([request(state === 'again' ? 'expired' : 'approved')])));
    }
    const network = vi.fn();
    server.events.on('request:start', ({ request }) => network(request.method, request.url));
    const { user } = renderCatalog(locale !== 'en');
    const hints = await selectListing(user);
    const guideKey = state === 'first' ? 'requestGuideTitle' : state === 'again' ? 'newRequestGuideTitle' : 'resumeGuideTitle';
    await hints.findByRole('button', { name: t[guideKey] });
    act(() => setLanguage(locale));
    const messages = catalogMessages[locale];
    const title = messages.codexWorkGuideTitle;
    const guide = hints.getByRole('button', { name: messages[guideKey] });
    expect(hints.queryByText(title)).toBeNull();
    const beforeOpen = network.mock.calls.length;
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    guide.focus();
    await user.keyboard('{Enter}');
    const disclosure = hints.getByText(title, { selector: 'summary' });
    expect(disclosure.closest('details')).not.toHaveAttribute('open');
    expect(hints.getByText(state === 'resume' ? resume : initial)).not.toBeVisible();
    await user.tab();
    expect(disclosure).toHaveFocus();
    await user.click(disclosure);
    expect(disclosure.closest('details')).toHaveAttribute('open');
    expect(hints.getByText(state === 'resume' ? resume : initial)).toBeVisible();
    expect(hints.getByText(check)).toBeVisible();
    expect(hints.getByText(messages.codexWorkLogin)).toHaveTextContent(login);
    expect(hints.getByText(messages.codexWorkEntry)).toHaveTextContent('<name>');
    expectProfileSteps(hints, messages, false);
    expect(hints.queryByText(state === 'resume' ? initial : resume)).toBeNull();
    expect(hints.getByText(check).compareDocumentPosition(hints.getByText(endpoint))).toBe(Node.DOCUMENT_POSITION_FOLLOWING);
    if (state === 'resume') {
      expect(hints.getByText(messages.resumeGuideReview)).toBeVisible();
      expect(hints.getByText(messages.resumeGuideConfirm)).toBeVisible();
      expect(hints.queryByText(messages.requestGuideSubmit)).toBeNull();
    } else {
      expect(hints.getByText(messages.requestGuideChooseService)).toBeVisible();
      expect(hints.getByText(messages.requestGuideSubmit)).toBeVisible();
      expect(hints.queryByText(messages.resumeGuideReview)).toBeNull();
    }
    expect(hints.getAllByRole('button', { name: messages.requestGuideCopyAddress })).toHaveLength(1);
    expect(within(disclosure.closest('details')!).queryByRole('button')).toBeNull();
    expect(within(disclosure.closest('details')!).queryByRole('link')).toBeNull();
    expect(write).not.toHaveBeenCalled();
    expect(network.mock.calls.slice(beforeOpen)).toEqual([]);
    await user.click(guide);
    expect(hints.queryByText(title)).toBeNull();
    expect(hints.queryByText(genericLogin)).toBeNull();
  });
});

describe('IT-approved Codex settings', () => {
  const profile = { cliVersion: '0.144.5', clientId: 'release-console', callbackPort: 45127 } as const;
  const expectedToml = 'mcp_oauth_callback_port = 45127\n\n[mcp_servers.work_catalog]\nurl = "https://localhost/mcp"\n'
    + 'scopes = ["korat:mcp"]\n\n[mcp_servers.work_catalog.oauth]\nclient_id = "release-console"\n';
  const approvedProfile = (row: ServiceRequestDto) => ({ ...profile, requestId: row.id, requestVersion: row.version });

  it.each(['focus', 'visibility'] as const)('rechecks the open guide after %s even when the catalog timestamp is unchanged', async event => {
    vi.spyOn(Date, 'now').mockReturnValue(Date.now());
    const approved = request('approved');
    const withdrawn = request('withdrawn', { version: revision, confirmation: null });
    const current = { ...listing, codexWorkProfile: approvedProfile(approved) };
    server.use(http.get(listingPath, () => HttpResponse.json(current)), http.get(requestsPath, () => inbox([approved])));
    const { user, query } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(workLogin)).toBeVisible();

    const key = ['catalog', employee];
    const before = query.getQueryState(key)!;
    const reads: string[] = [];
    server.use(
      http.get('/api/catalog', () => { reads.push('catalog'); return HttpResponse.json(catalog); }),
      http.get(listingPath, () => { reads.push('listing'); return HttpResponse.json(listing); }),
      http.get(requestsPath, () => { reads.push('requests'); return inbox([withdrawn]); }),
    );
    act(() => {
      if (event === 'focus') window.dispatchEvent(new Event('focus'));
      else { focusManager.setFocused(false); focusManager.setFocused(true); }
    });
    await waitFor(() => expect(query.getQueryState(key)?.dataUpdateCount).toBe(before.dataUpdateCount + 1));
    expect(query.getQueryState(key)?.dataUpdatedAt).toBe(before.dataUpdatedAt);
    await waitFor(() => expect(reads).toContain('listing'));
    expect(await screen.findByRole('button', { name: t.newRequestGuideTitle })).toBeVisible();
    expect(screen.queryByText(workLogin)).toBeNull();
    expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(reads.filter(read => read === 'listing')).toHaveLength(1);
    expect(reads.slice(reads.indexOf('listing') + 1)).toEqual(['requests']);
  });

  it('rejects a click on the previous settings after an identical catalog read but before repaint', async () => {
    vi.spyOn(Date, 'now').mockReturnValue(Date.now());
    const approved = request('approved');
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, codexWorkProfile: approvedProfile(approved) })),
      http.get(requestsPath, () => inbox([approved])));
    const { user, query } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    const copy = hints.getByRole('button', { name: t.codexProfileCopyComparison });
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    const key = ['catalog', employee];
    const before = query.getQueryState(key)!;
    await act(async () => {
      await query.invalidateQueries({ queryKey: key, exact: true });
      expect(query.getQueryState(key)?.dataUpdateCount).toBe(before.dataUpdateCount + 1);
      expect(query.getQueryState(key)?.fetchStatus).toBe('idle');
      expect(copy).toBeInTheDocument();
      copy.click();
    });
    expect(write).not.toHaveBeenCalled();
  });

  it('retains focus without another inbox read when withdrawal is cancelled on an already checked listing', async () => {
    const approved = request('approved');
    const read = vi.fn();
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, codexWorkProfile: approvedProfile(approved) })),
      http.get(requestsPath, () => { read(); return inbox([approved]); }));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await hints.findByRole('button', { name: t.resumeGuideTitle });
    const sent = within(screen.getByRole('region', { name: requests.sent }));
    await user.click(sent.getByText(approved.name));
    const trigger = sent.getByRole('button', { name: requests.withdraw });
    read.mockClear();
    await user.click(trigger);
    const dialog = await screen.findByRole('dialog');
    await user.keyboard('{Escape}');
    await waitFor(() => expect(dialog).not.toBeInTheDocument());
    await waitFor(() => expect(trigger).toHaveFocus());
    expect(read).not.toHaveBeenCalled();
  });

  it.each([true, false])('defers a late listing check until the employee dismisses withdrawal (profile: %s)', async enabled => {
    const approved = request('approved');
    const read = vi.fn();
    const writes = vi.fn();
    const checking = vi.fn();
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(http.get(requestsPath, () => { read(); return inbox([approved]); }),
      http.post(requestsPath + '/:id/withdraw', () => { writes(); return new HttpResponse(null, { status: 204 }); }));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await hints.findByRole('button', { name: t.resumeGuideTitle });
    server.use(http.get(listingPath, async () => {
      checking();
      await pending;
      return HttpResponse.json(enabled ? { ...listing, codexWorkProfile: approvedProfile(approved) } : listing);
    }));
    const sent = within(screen.getByRole('region', { name: requests.sent }));
    try {
      await user.click(sent.getByRole('button', { name: requests.refresh }));
      await waitFor(() => expect(checking).toHaveBeenCalled());
      await user.click(await sent.findByText(approved.name));
      await user.click(await sent.findByRole('button', { name: requests.withdraw }));
      const dialog = await screen.findByRole('dialog');
      read.mockClear();
      release();
      // Wait for this listing to mount behind the dialog, without a timer.
      await screen.findByText(t.listingRequests);
      expect(dialog).toBeVisible();
      expect(read).not.toHaveBeenCalled();
      await user.keyboard('{Escape}');
      await waitFor(() => expect(dialog).not.toBeInTheDocument());
      await waitFor(() => expect(read).toHaveBeenCalled());
      await user.click(await screen.findByRole('button', { name: t.resumeGuideTitle }));
      await user.click(screen.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
      expect(Boolean(screen.queryByText(/mcp_oauth_callback_port/))).toBe(enabled);
      expect(writes).not.toHaveBeenCalled();
    } finally {
      release();
    }
  });

  it.each(['setup', 'pending'] as const)('rechecks the selected service on a manual inbox refresh from %s', async stage => {
    const approved = request('approved');
    const pending = request('pending', { version: revision });
    let refreshed = false;
    let release!: () => void;
    const waitForListing = new Promise<void>(resolve => { release = resolve; });
    const nextListing = vi.fn();
    server.use(http.get(listingPath, async () => {
      if (!refreshed) return HttpResponse.json(stage === 'setup' ? { ...listing, codexWorkProfile: profile } : listing);
      nextListing();
      await waitForListing;
      return HttpResponse.json(stage === 'setup' ? listing : { ...listing, codexWorkProfile: approvedProfile(approved) });
    }), http.get(requestsPath, () => inbox(stage === 'setup' ? [] : [refreshed ? approved : pending])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    let copy: HTMLElement | undefined;
    if (stage === 'setup') {
      await user.click(await hints.findByRole('button', { name: t.requestGuideTitle }));
      await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
      copy = hints.getByRole('button', { name: t.codexProfileCopy });
    } else expect(await hints.findByText(requests.pending)).toBeVisible();
    refreshed = true;
    try {
      const sent = within(screen.getByRole('region', { name: requests.sent }));
      await user.click(sent.getByRole('button', { name: requests.refresh }));
      await waitFor(() => expect(nextListing).toHaveBeenCalled());
      expect(screen.queryByText(/mcp_oauth_callback_port/)).toBeNull();
      act(() => { copy?.click(); });
      expect(write).not.toHaveBeenCalled();
    } finally {
      release();
    }
    await user.click(await screen.findByRole('button', { name: stage === 'setup' ? t.requestGuideTitle : t.resumeGuideTitle }));
    await user.click(screen.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    if (stage === 'setup') {
      expect(screen.getByText(genericLogin)).toBeVisible();
      expect(screen.queryByText(/mcp_oauth_callback_port/)).toBeNull();
      expect(screen.queryByRole('button', { name: t.codexProfileCopy })).toBeNull();
    } else {
      await user.click(screen.getByRole('button', { name: t.codexProfileCopyComparison }));
      expect(write).toHaveBeenCalledExactlyOnceWith(expectedToml);
    }
  });

  it.each(['setup', 'approved'] as const)('keeps generic guidance on contradictory revisions during %s', async stage => {
    const approved = request('approved');
    const other = request('pending', { id: '44d00000-1111-4111-a111-111111111111', revision: publicationId });
    const setup = stage === 'setup';
    server.use(http.get(listingPath, () => HttpResponse.json({
      ...listing, codexWorkProfile: setup ? profile : approvedProfile(approved),
    })), http.get(requestsPath, () => inbox(setup ? [other] : [approved, other])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: setup ? t.requestGuideTitle : t.resumeGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.queryByText(/mcp_oauth_callback_port/)).toBeNull();
    expect(hints.getByText(genericLogin)).toBeVisible();
  });

  it.each(['en', 'ru', 'es'] as const)('offers the exact standalone settings and comparison in %s', async locale => {
    const approved = request('approved', { callbackNumber: 2 });
    let resumed = false;
    server.use(http.get(listingPath, () => HttpResponse.json({
      ...listing, codexWorkProfile: resumed ? approvedProfile(approved) : profile,
    })), http.get(requestsPath, () => inbox(resumed ? [approved] : [])));
    const { user } = renderCatalog(locale !== 'en');
    const hints = await selectListing(user);
    await hints.findByRole('button', { name: t.requestGuideTitle });
    act(() => setLanguage(locale));
    const messages = catalogMessages[locale];
    const network = vi.fn();
    server.events.on('request:start', ({ request }) => network(request.method, request.url));
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    await user.click(hints.getByRole('button', { name: messages.requestGuideTitle }));
    expect(hints.queryByText(messages.requestGuideCodex)).toBeNull();
    await user.click(hints.getByText(messages.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(messages.codexProfileStart)).toBeVisible();
    expectProfileSteps(hints, messages, true);
    expect(hints.getByText(messages.codexProfileCheck)).toBeVisible();
    expect(hints.queryByText(messages.codexProfileResumeEntry)).toBeNull();
    expect(hints.queryByText(genericLogin)).toBeNull();
    expect(screen.getByText(/mcp_oauth_callback_port/).textContent).toBe(expectedToml);
    expect(write).not.toHaveBeenCalled();
    await user.click(hints.getByRole('button', { name: messages.codexProfileCopy }));
    expect(write).toHaveBeenLastCalledWith(expectedToml);
    expect(await navigator.clipboard.readText()).toBe(expectedToml);
    expect(network).not.toHaveBeenCalled();
    expect(window.sessionStorage.getItem('korat:catalog-return')).not.toContain(profile.clientId);
    expect(window.sessionStorage.getItem('korat:catalog-return')).not.toContain('45127');

    resumed = true;
    act(() => window.dispatchEvent(new Event('focus')));
    const resume = await screen.findByRole('button', { name: messages.resumeGuideTitle });
    await user.click(resume);
    await user.click(screen.getByText(messages.codexWorkGuideTitle, { selector: 'summary' }));
    expect(screen.getByText(messages.codexProfileResume)).toBeVisible();
    expect(screen.getByText(messages.codexProfileResumeEntry)).toHaveTextContent('work_catalog');
    expectProfileSteps(screen, messages, true);
    expect(screen.queryByText(messages.codexProfileStart)).toBeNull();
    expect(screen.queryByRole('button', { name: messages.codexProfileCopy })).toBeNull();
    await user.click(screen.getByRole('button', { name: messages.codexProfileCopyComparison }));
    expect(write).toHaveBeenLastCalledWith(expectedToml);
  });

  it('keeps the original IT instructions and excludes unexpected extension fields from the listing cache', async () => {
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, codexWorkProfile: { ...profile, unexpected: 'synthetic' } })));
    const { user, query } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.requestGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(t.requestGuideCodex)).toBeVisible();
    expect(hints.getByText(genericLogin)).toBeVisible();
    expect(hints.queryByRole('button', { name: t.codexProfileCopy })).toBeNull();
    const key = query.getQueryCache().findAll({ queryKey: ['shared-service-listing', employee], type: 'active' })[0]?.queryKey;
    expect(key).toBeDefined();
    expect(query.getQueryData(key!)).toEqual(listing);
  });

  it.each([
    { label: 'setup-only', overrides: {}, changes: {}, setupOnly: true },
    { label: 'different request', overrides: { requestId: publicationId }, changes: {} },
    { label: 'different approval version', overrides: { requestVersion: revision }, changes: {} },
    { label: 'different public client', overrides: {}, changes: { clientId: 'other-console' } },
    { label: 'offline scope', overrides: {}, changes: { offlineAccess: true } },
  ])('preserves generic resume instructions for $label', async ({ overrides, changes, setupOnly }) => {
    const approved = request('approved', changes);
    const extension = setupOnly ? profile : { ...approvedProfile(approved), ...overrides };
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, codexWorkProfile: extension })),
      http.get(requestsPath, () => inbox([approved])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(genericLogin)).toBeVisible();
    expect(hints.queryByRole('button', { name: t.codexProfileCopyComparison })).toBeNull();
    expect(hints.queryByText(/mcp_oauth_callback_port/)).toBeNull();
  });

  it.each(['expired', 'withdrawn'] as const)('withholds stale setup settings in %s history', async status => {
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, codexWorkProfile: profile })),
      http.get(requestsPath, () => inbox([request(status)])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.newRequestGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(genericLogin)).toBeVisible();
    expect(hints.queryByText(/mcp_oauth_callback_port/)).toBeNull();
  });

  it.each(['pending', 'approved'] as const)('withholds stale approval settings when a second request is %s', async status => {
    const approved = request('approved');
    const other = request(status, { id: '44b00000-1111-4111-a111-111111111111', clientId: 'other-console' });
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, codexWorkProfile: approvedProfile(approved) })),
      http.get(requestsPath, () => inbox([approved, other])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    const first = (await hints.findAllByRole('button', { name: t.resumeGuideTitle }))[0];
    await user.click(first);
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(genericLogin)).toBeVisible();
    expect(hints.queryByText(/mcp_oauth_callback_port/)).toBeNull();
  });

  it('keeps the sole active eligible approval distinct from terminal history', async () => {
    const approved = request('approved');
    const withdrawn = request('withdrawn', { id: '44b00000-1111-4111-a111-111111111111', clientId: 'former-console' });
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, codexWorkProfile: approvedProfile(approved) })),
      http.get(requestsPath, () => inbox([withdrawn, approved])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByRole('button', { name: t.codexProfileCopyComparison })).toBeVisible();
    expect(hints.getByText(/mcp_oauth_callback_port/).textContent).toBe(expectedToml);
  });

  it('reports copy failures and leaves settings selectable', async () => {
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, codexWorkProfile: profile })));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.requestGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValue(new Error('Copy failed'));
    await user.click(hints.getByRole('button', { name: t.codexProfileCopy }));
    expect(await hints.findByText(t.codexProfileCopyFallback)).toBeVisible();
    expect(hints.getByText(/mcp_oauth_callback_port/).textContent).toBe(expectedToml);
  });

  it('does not expose a stale approved pair as initial settings after expiration', async () => {
    const now = Date.now();
    const clock = vi.spyOn(Date, 'now').mockReturnValue(now);
    const approved = request('approved', { expiresAt: new Date(now + 60_000).toISOString() });
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, codexWorkProfile: approvedProfile(approved) })),
      http.get(requestsPath, () => inbox([approved])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    clock.mockReturnValue(now + 61_000);
    act(() => hints.getByRole('button', { name: t.codexProfileCopyComparison }).click());
    expect(write).not.toHaveBeenCalled();
    await user.click(await hints.findByRole('button', { name: t.newRequestGuideTitle }, { timeout: 2_500 }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(genericLogin)).toBeVisible();
    expect(hints.queryByText(/mcp_oauth_callback_port/)).toBeNull();
  });

  it.each(['confirmed', 'withdrawn'] as const)('hides settings throughout refresh and after %s', async outcome => {
    const approved = request('approved');
    server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, codexWorkProfile: approvedProfile(approved) })),
      http.get(requestsPath, () => inbox([approved])));
    const { user, query } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    const copy = hints.getByRole('button', { name: t.codexProfileCopyComparison });
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    const changed: ServiceRequestDto = outcome === 'withdrawn'
      ? { ...approved, status: 'withdrawn', confirmation: null, version: revision }
      : { ...approved, confirmation: 'confirmed' };
    server.use(http.get(requestsPath, async () => { await pending; return inbox([changed]); }));
    let refresh!: Promise<void>;
    try {
      act(() => {
        refresh = query.invalidateQueries({ queryKey: serviceRequestsKey(employee), exact: true });
        expect(copy).toBeInTheDocument();
        copy.click();
      });
      expect(write).not.toHaveBeenCalled();
      await waitFor(() => expect(hints.queryByText(/mcp_oauth_callback_port/)).toBeNull());
    } finally {
      release();
      await act(async () => { await refresh; });
    }
    if (outcome === 'withdrawn') {
      await user.click(await hints.findByRole('button', { name: t.newRequestGuideTitle }));
      await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
      expect(hints.getByText(genericLogin)).toBeVisible();
    } else expect(await hints.findByRole('button', { name: t.confirmedGuideTitle })).toBeVisible();
    expect(hints.queryByText(/mcp_oauth_callback_port/)).toBeNull();
    expect(write).not.toHaveBeenCalled();
  });
});

describe('Starting a request for a shared service', () => {
  it.each(['empty', 'filtered'] as const)('helps a Space owner when shared results are %s', async reason => {
    const owned = {
      ...catalog.owned,
      services: [{ id: publicationId, name: summary.name, mode: 'http', action: 'setup' }],
    };
    server.use(http.get('/api/catalog', () => HttpResponse.json({
      ...catalog, owned, shared: { ...catalog.shared, services: reason === 'empty' ? [] : [summary] },
    })));
    const { user } = renderCatalog();
    const group = within(await screen.findByRole('region', { name: t.owned }));
    if (reason === 'filtered') {
      expect(screen.getByRole('region', { name: t.shared })).toBeVisible();
      await user.type(screen.getByRole('searchbox', { name: t.search }), 'Private Space');
    }
    expect(screen.queryByRole('region', { name: t.shared })).toBeNull();
    await user.click(group.getByRole('button', { name: /Runbooks/ }));
    await user.click(screen.getByRole('button', { name: t.ownerSetupButton }));
    const setup = within(await screen.findByRole('dialog', { name: t.setupTitle }));
    expect(setup.getByText(/clear the search.*owner/i)).toBeVisible();
    expect(setup.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    await user.keyboard('{Escape}');
    if (reason === 'filtered') {
      await user.click(screen.getByRole('button', { name: t.clearSearch }));
      await selectListing(user);
      expect(await screen.findByRole('button', { name: t.requestGuideTitle })).toBeVisible();
    }
  });

  it('keeps same-named personal setup and shared request distinct, with no request side effect', async () => {
    server.use(http.get('/api/catalog', () => HttpResponse.json({
      ...catalog,
      owned: {
        ...catalog.owned,
        services: [{ id: publicationId, name: summary.name, mode: 'http', action: 'setup' }],
      },
    })));
    const network = vi.fn();
    server.events.on('request:start', ({ request }) => network(request.method, request.url));
    const { user, history } = renderCatalog();
    await screen.findByText(requests.empty);
    expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();

    const owned = within(await screen.findByRole('region', { name: t.owned }));
    await user.click(owned.getByRole('button', { name: /Runbooks/ }));
    await user.click(screen.getByRole('button', { name: t.ownerSetupButton }));
    const personal = within(await screen.findByRole('dialog', { name: t.setupTitle }));
    expect(personal.getByText(t.personalSetupChoice)).toBeVisible();
    expect(personal.queryByText(t.requestGuideCodex)).toBeNull();
    expect(personal.queryByText(t.codexWorkGuideTitle)).toBeNull();
    await user.click(personal.getByRole('button', { name: 'Copy URL' }));
    expect(await navigator.clipboard.readText()).toBe(location.origin + '/mcp/private-space');
    await user.keyboard('{Escape}');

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
    guide.focus();
    await user.keyboard('{Enter}');
    expect(guide).toHaveAttribute('aria-expanded', 'true');
    expect(hints.getByText(endpoint)).toBeVisible();
    expect(hints.getByText(t.requestGuideOpenApp)).toBeVisible();
    expect(hints.getByText(t.requestGuideChooseService)).toBeVisible();
    expect(hints.getByText(t.requestGuideSubmit)).toBeVisible();
    expect(hints.getByText(t.requestGuideConsentOnly)).toBeVisible();
    expect(hints.queryByText(t.personalSetupChoice)).toBeNull();
    expect(hints.queryByText(t.resumeGuideVerify)).toBeNull();
    const copy = hints.getByRole('button', { name: t.requestGuideCopyAddress });
    expect(hints.getByText(t.requestGuideCodex).compareDocumentPosition(copy)).toBe(Node.DOCUMENT_POSITION_FOLLOWING);
    expect(hints.getByText(publicationId.slice(0, 8)).closest('code')).toHaveTextContent(publicationId.replaceAll('-', ''));
    expect(hints.queryByRole('link')).toBeNull();
    expect(write).not.toHaveBeenCalled();

    await user.click(copy);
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
      expect(hints.getByText(translated.requestGuideCodex)).toBeVisible();
      expect(hints.getByText(translated.requestGuideConsentOnly)).toBeVisible();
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
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(genericLogin)).toBeVisible();
    const queue = within(screen.getByRole('region', { name: requests.sent }));
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(http.get(requestsPath, async () => { await pending; return inbox([request('pending')]); }));
    try {
      await user.click(queue.getByRole('button', { name: requests.refresh }));
      expect(await queue.findByText(requests.checking)).toBeVisible();
      expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
      expect(screen.queryByText(endpoint)).toBeNull();
      expect(screen.queryByText(t.requestGuideCodex)).toBeNull();
      expect(screen.queryByText(t.codexWorkGuideTitle)).toBeNull();
      expect(screen.queryByText(genericLogin)).toBeNull();
      expect(screen.queryByText(t.requestGuideConsentOnly)).toBeNull();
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
  it.each([undefined, endpoint])('rechecks the open listing after a registration change (address %s)', async address => {
    const pendingConfirmation = request('approved');
    const confirmed = request('approved', {
      id: '44b00000-1111-4111-a111-111111111111', clientId: 'other-console', confirmation: 'confirmed',
    });
    let changed = false;
    server.use(
      http.get(requestsPath, () => inbox([pendingConfirmation, confirmed], changed)),
      http.get(listingPath, () => HttpResponse.json({ ...listing, requestEndpoint: address })),
    );
    const { user } = renderCatalog();
    const initial = await selectListing(user);
    expect(await initial.findByText(requests.employeeReturnToApp)).toBeVisible();

    const sent = () => within(screen.getByRole('region', { name: requests.sent }));
    const openListing = () => within(screen.getByRole('region', { name: t.listingRequests }));
    changed = true;
    await user.click(sent().getByRole('button', { name: requests.refresh }));
    expect(await screen.findByText(t.listingRequestsRegistrationChanged)).toBeVisible();
    expect(sent().getByText(requests.registrationChanged)).toBeVisible();
    for (const view of [sent(), openListing()]) {
      expect(view.getByText(requests.confirmationRecorded)).toBeVisible();
      expect(view.queryByText(requests.employeeReturnToApp)).toBeNull();
    }
    expect(openListing().queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(openListing().getByText(t.resumeAddressUnverified)).toBeVisible();

    changed = false;
    await user.click(sent().getByRole('button', { name: requests.refresh }));
    await waitFor(() => expect(openListing().getByText(requests.employeeReturnToApp)).toBeVisible());
    expect(sent().getByText(requests.employeeReturnToApp)).toBeVisible();
    expect(openListing().queryByText(t.resumeAddressUnverified)).toBeNull();
    const resume = openListing().queryByRole('button', { name: t.resumeGuideTitle });
    if (address) expect(resume).toBeVisible();
    else expect(resume).toBeNull();
  });

  it.each([
    ['en', 'Use ‘View request’ to compare the full request reference and deadline (UTC) with the app’s confirmation form before connecting. Check the permissions and, if shown, the callback number.'],
    ['ru', 'Нажмите «К заявке», чтобы перед подключением сравнить полный идентификатор запроса и срок действия (UTC) с данными в форме подтверждения приложения. Сверьте разрешения и, если указан, номер адреса возврата.'],
    ['es', 'En «Ver solicitud», compara la referencia completa de la solicitud y el plazo (UTC) con los del formulario de confirmación de la aplicación antes de conectar. Comprueba los permisos y, si aparece, el número de la URL de retorno.'],
  ] as const)('makes the full reference and UTC deadline available through View request in %s', async (locale, review) => {
    const approved = request('approved', { callbackNumber: 2, offlineAccess: true });
    server.use(http.get(requestsPath, () => inbox([approved])));
    const network = vi.fn();
    server.events.on('request:start', ({ request }) => network(request.method));
    const { user, history } = renderCatalog(true);
    const hints = await selectListing(user);
    await hints.findByRole('button', { name: t.resumeGuideTitle });
    act(() => setLanguage(locale));
    const messages = catalogMessages[locale];
    const labels = serviceRequestMessages[locale];
    const guide = hints.getByRole('button', { name: messages.resumeGuideTitle });
    guide.focus();
    await user.keyboard('{Enter}');
    const row = within(guide.closest('li')!);
    expect(row.getByText(review)).toBeVisible();
    const view = row.getByRole('button', { name: messages.viewListingRequest });
    view.focus();
    await user.keyboard('{Enter}');
    const expanded = document.querySelector<HTMLDetailsElement>(`details[data-request-id="${approved.id}"]`)!;
    expect(expanded.open).toBe(true);
    expect(expanded.querySelector('summary')).toHaveFocus();
    expect(expanded.querySelector('summary')).not.toHaveTextContent(approved.id);
    const facts = within(expanded.querySelector('dl')!);
    const reference = facts.getByText(labels.requestReference, { selector: 'dt' }).nextElementSibling;
    expect(reference).toBeVisible();
    expect(reference?.querySelector('code')?.textContent).toBe(approved.id);
    expect(facts.getByText(labels.publication).nextElementSibling).toHaveTextContent(approved.publicationId);
    expect(facts.getByText(labels.callbackNumber).nextElementSibling).toHaveTextContent('2');
    expect(facts.getByText(labels.scopes).nextElementSibling).toHaveTextContent('offline_access');
    expectAccessReviewTime(facts.getByText(labels.expiresAt).nextElementSibling?.querySelector('time'), approved.expiresAt, locale);
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(network.mock.calls.every(([method]) => method === 'GET')).toBe(true);
    expect(history.location.href).toBe('/app/catalog');
  });

  it.each([
    ['en', 'This request can’t be confirmed in the app yet. Ask your administrator to check the app registration and exact return address.'],
    ['ru', 'Этот запрос пока нельзя подтвердить в приложении. Уточните у администратора регистрацию приложения и точный адрес возврата.'],
    ['es', 'Esta solicitud aún no se puede confirmar en la aplicación. Pide al administrador que compruebe el registro de la aplicación y la dirección de retorno exacta.'],
  ] as const)('offers an administrator check when app confirmation is unavailable in %s', async (locale, guidance) => {
    const approved = request('approved', { confirmation: 'unavailable' });
    server.use(http.get(requestsPath, () => inbox([approved])));
    const { user } = renderCatalog(true);
    const hints = await selectListing(user);
    await hints.findByText(requests.approved);
    act(() => setLanguage(locale));
    const messages = catalogMessages[locale];
    expect(hints.getByText(guidance)).toBeVisible();
    expect(hints.getByRole('button', { name: messages.viewListingRequest })).toBeVisible();
    expect(hints.queryByRole('button', { name: messages.resumeGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: messages.requestGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: messages.newRequestGuideTitle })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();
  });

  it('discloses the shared address only within the approved request among same-named apps', async () => {
    const approved = request('approved', { expiresAt: '2099-05-01T21:15:29Z' });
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
    const deadline = row.getByText(requests.expiresAt).parentElement?.querySelector('time');
    expectAccessReviewTime(deadline, approved.expiresAt);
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
    expect(row.getByText(t.resumeGuideVerify)).toBeVisible();
    expect(row.queryByText(t.requestGuideConsentOnly)).toBeNull();
    expect(row.queryByText(t.requestGuideSubmit)).toBeNull();
    const copy = row.getByRole('button', { name: t.requestGuideCopyAddress });
    expect(row.getByText(t.resumeGuideOpenApp).compareDocumentPosition(copy)).toBe(Node.DOCUMENT_POSITION_FOLLOWING);
    expect(hints.queryByRole('link')).toBeNull();
    expect(write).not.toHaveBeenCalled();
    await user.click(copy);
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
      expect(hints.getByText(translated.resumeGuideOpenApp)).toBeVisible();
      expect(hints.getByText(translated.resumeGuideConfirm)).toBeVisible();
      expect(hints.getByText(translated.resumeGuideVerify)).toBeVisible();
      expect(hints.queryByText(translated.requestGuideConsentOnly)).toBeNull();
      expect(hints.queryByText(translated.requestGuideSubmit)).toBeNull();
      expect(hints.getByText(endpoint)).toBeVisible();
    }
    expect(write).toHaveBeenCalledExactlyOnceWith(endpoint);
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
  });

  it('shows read-only connection instructions in the exact confirmed request on a direct Catalog visit', async () => {
    const first = request('approved', { confirmation: 'confirmed' });
    const second = request('approved', {
      confirmation: 'confirmed', id: '44a00000-2222-4111-a111-111111111111',
      clientId: 'recovery-console', callbackNumber: 2, offlineAccess: true,
    });
    server.use(http.get(requestsPath, () => inbox([first, second])));
    const network = vi.fn();
    server.events.on('request:start', ({ request }) => network(request.method, request.url));
    const { user, history } = renderCatalog(true);
    const hints = await selectListing(user);
    expect(await hints.findAllByRole('button', { name: 'How to check the connection' })).toHaveLength(2);
    expect(hints.getAllByText(first.clientName)).toHaveLength(2);
    const firstRow = within(hints.getByTitle(first.id).closest('li')!);
    const secondRow = within(hints.getByTitle(second.id).closest('li')!);
    const firstGuide = firstRow.getByRole('button', { name: t.confirmedGuideTitle });
    const secondGuide = secondRow.getByRole('button', { name: t.confirmedGuideTitle });
    for (const [guide, row] of [[firstGuide, first], [secondGuide, second]] as const) {
      expect(guide).toHaveAttribute('aria-expanded', 'false');
      expect(guide).toHaveAccessibleDescription(expect.stringContaining(row.clientId));
      // These request references have the same compact prefix and suffix.
      expect(guide).toHaveAccessibleDescription(expect.stringContaining(row.id));
      expect(guide.closest('li')).toContainElement(document.getElementById(guide.getAttribute('aria-controls')!));
    }
    expect(firstGuide.getAttribute('aria-controls')).not.toBe(secondGuide.getAttribute('aria-controls'));
    expect(hints.queryByText(t.confirmedAppRead)).toBeNull();
    expect(hints.queryByText(t.confirmedAppRecovery)).toBeNull();

    const clipboard = vi.spyOn(navigator.clipboard, 'writeText');
    network.mockClear();
    firstGuide.focus();
    await user.keyboard('{Enter}');
    expect(firstGuide).toHaveAttribute('aria-expanded', 'true');
    expect(firstRow.getByText(t.confirmedAppRead)).toBeVisible();
    expect(firstRow.getByText(t.confirmedAppRecovery)).toBeVisible();
    expect(secondGuide).toHaveAttribute('aria-expanded', 'false');
    expect(secondRow.queryByText(t.confirmedAppRead)).toBeNull();
    await user.click(secondGuide);
    expect(secondGuide).toHaveAttribute('aria-expanded', 'true');
    firstGuide.focus();
    await user.keyboard(' ');
    expect(firstGuide).toHaveAttribute('aria-expanded', 'false');
    expect(firstRow.queryByText(t.confirmedAppRecovery)).toBeNull();

    for (const [locale, title] of [
      ['ru', 'Как проверить подключение'], ['es', 'Cómo comprobar la conexión'], ['en', 'How to check the connection'],
    ] as const) {
      act(() => setLanguage(locale));
      const messages = catalogMessages[locale];
      expect(firstRow.getByRole('button', { name: title })).toHaveAttribute('aria-expanded', 'false');
      expect(secondRow.getByRole('button', { name: title })).toHaveAttribute('aria-expanded', 'true');
      expect(secondRow.getByText(messages.confirmedAppRead)).toBeVisible();
      expect(secondRow.getByText(messages.confirmedAppRecovery)).toBeVisible();
      expect(hints.queryByRole('button', { name: messages.resumeGuideTitle })).toBeNull();
      expect(hints.queryByRole('button', { name: messages.requestGuideTitle })).toBeNull();
      expect(hints.queryByRole('button', { name: messages.newRequestGuideTitle })).toBeNull();
      expect(hints.queryByRole('button', { name: messages.requestGuideCopyAddress })).toBeNull();
    }
    expect(hints.queryByRole('link')).toBeNull();
    expect(hints.queryByRole('button', { name: requests.withdraw })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();
    expect(clipboard).not.toHaveBeenCalled();
    expect(network).not.toHaveBeenCalled();
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
    expect(history.location.href).toBe('/app/catalog');

    await user.click(secondRow.getByRole('button', { name: t.viewListingRequest }));
    const expanded = document.querySelector<HTMLDetailsElement>('details[open]')!;
    expect(expanded).toHaveAttribute('data-request-id', second.id);
    expect(expanded.querySelector('summary')).toHaveFocus();
    expect(expanded).toHaveTextContent('offline_access');
    expect(network.mock.calls.every(([method]) => method === 'GET')).toBe(true);
  });

  it.each([
    { label: 'pending', row: request('pending'), text: requests.pending },
    { label: 'denied', row: request('denied'), text: requests.denied },
    { label: 'confirmed', row: request('approved', { confirmation: 'confirmed' }), text: requests.confirmationRecorded },
    { label: 'confirmation for another resource', row: request('approved', { confirmation: 'confirmed', resource: 'https://other.example.test/mcp' }), text: requests.confirmationRecorded },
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
    if (row.status === 'denied') expect(hints.getByText(t.afterDenial)).toBeVisible();
    else expect(hints.queryByText(t.afterDenial)).toBeNull();
    if (text === requests.confirmationRecorded) expect(hints.getByText(t.confirmedAppCheck)).toBeVisible();
    if (row.confirmation === 'confirmed' && row.resource === endpoint && text === requests.confirmationRecorded) {
      expect(hints.getByRole('button', { name: t.confirmedGuideTitle })).toHaveAttribute('aria-expanded', 'false');
    } else {
      expect(hints.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
    }
    expect(hints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();
  });

  it.each([
    { withdrawalCheck: 'pending', message: requests.withdrawalPending, canRequestAgain: false },
    { withdrawalCheck: 'incomplete', message: requests.withdrawalIncomplete, canRequestAgain: false },
    { withdrawalCheck: 'completed', message: requests.withdrawalCompleted, canRequestAgain: true },
    { withdrawalCheck: 'no_grants', message: requests.withdrawalNoGrants, canRequestAgain: true },
  ])('shows the $withdrawalCheck check on the withdrawn app beside a confirmed app', async ({ withdrawalCheck, message, canRequestAgain }) => {
    const withdrawn = request('withdrawn', { confirmation: null, withdrawalCheck });
    const neighbour = request('approved', {
      id: '44b00000-1111-4111-a111-111111111111', clientId: 'other-release-console', confirmation: 'confirmed',
    });
    let rows = [withdrawn, neighbour];
    server.use(http.get(requestsPath, () => inbox(rows)));
    const network = vi.fn();
    server.events.on('request:start', ({ request: req }) => network(req.method));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    const targetRow = within((await hints.findByTitle(withdrawn.id)).closest('li')!);
    const neighbourRow = within(hints.getByTitle(neighbour.id).closest('li')!);
    expect(targetRow.getByText(requests.withdrawn)).toBeVisible();
    expect(targetRow.getByText(message)).toBeVisible();
    expect(targetRow.getByRole('button', { name: t.viewListingRequest })).toHaveAccessibleDescription(
      expect.stringContaining(message));
    expect(neighbourRow.queryByText(message)).toBeNull();
    if (canRequestAgain) expect(targetRow.getByText(t.requestAgainInApp)).toBeVisible();
    else expect(hints.queryByText(t.requestAgainInApp)).toBeNull();
    expect(neighbourRow.queryByText(t.requestAgainInApp)).toBeNull();
    expect(hints.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    expect(hints.queryByText(endpoint)).toBeNull();
    await user.click(neighbourRow.getByRole('button', { name: t.confirmedGuideTitle }));
    expect(neighbourRow.getByText(t.confirmedAppRead)).toBeVisible();
    if (withdrawalCheck === 'completed') {
      // A fresh approval for the withdrawn app removes only its suggestion.
      const reconnected = request('approved', { id: '44c00000-1111-4111-a111-111111111111', confirmation: 'confirmed' });
      rows = [reconnected, withdrawn, neighbour];
      const sent = within(screen.getByRole('region', { name: requests.sent }));
      await user.click(sent.getByRole('button', { name: requests.refresh }));
      const updated = await waitFor(() => {
        const region = within(screen.getByRole('region', { name: t.listingRequests }));
        expect(region.getByTitle(reconnected.id)).toBeVisible();
        return region;
      });
      const refreshed = within(updated.getByTitle(withdrawn.id).closest('li')!);
      expect(refreshed.getByText(message)).toBeVisible();
      expect(updated.queryByText(t.requestAgainInApp)).toBeNull();
      expect(updated.getAllByRole('button', { name: t.confirmedGuideTitle })).toHaveLength(2);
    }
    expect(network.mock.calls.every(([method]) => method === 'GET')).toBe(true);
  });

  it.each([
    { label: 'missing check', overrides: { withdrawalCheck: undefined } },
    { label: 'unknown check', overrides: { withdrawalCheck: 'unknown' } },
    { label: 'different resource', overrides: { resource: 'https://other.example.test/mcp' } },
    { label: 'contradictory confirmation', overrides: { confirmation: 'confirmed' as const } },
    { label: 'registration changed', registrationChanged: true },
    { label: 'inconsistent history', neighbourName: 'Other service' },
  ])('withholds a positive withdrawal check and suggestion for $label', async ({ overrides, registrationChanged, neighbourName }) => {
    const withdrawn = request('withdrawn', { confirmation: null, withdrawalCheck: 'completed', ...overrides });
    const neighbour = request('approved', {
      id: '44b00000-1111-4111-a111-111111111111', clientId: 'other-release-console', confirmation: 'confirmed',
      name: neighbourName ?? summary.name,
    });
    server.use(http.get(requestsPath, () => inbox([withdrawn, neighbour], registrationChanged)));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    const targetRow = within((await hints.findByTitle(withdrawn.id)).closest('li')!);
    expect(targetRow.getByText(requests.withdrawn)).toBeVisible();
    expect(hints.queryByText(requests.withdrawalCompleted)).toBeNull();
    expect(hints.queryByText(requests.withdrawalNoGrants)).toBeNull();
    expect(hints.queryByText(t.requestAgainInApp)).toBeNull();
  });

  it('opens help for access confirmed until revoked after its request deadline', async () => {
    const expiresAt = new Date(Date.now() - 86_400_000).toISOString();
    const confirmed = request('approved', { confirmation: 'confirmed', accessUntilRevoked: true, expiresAt });
    server.use(http.get(requestsPath, () => inbox([confirmed])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.confirmedGuideTitle }));
    expect(hints.getByText(t.confirmedAppRecovery)).toBeVisible();
    const row = within(hints.getByTitle(confirmed.id).closest('li')!);
    expect(row.getByText(requests.accessUntilRevoked)).toBeVisible();
    expect(row.queryByText(requests.expired)).toBeNull();
  });

  it('removes open confirmed help while refreshing and keeps replacement or unverified requests closed', async () => {
    const confirmed = request('approved', { confirmation: 'confirmed' });
    server.use(http.get(requestsPath, () => inbox([confirmed])));
    const { user, query } = renderCatalog();
    const hints = await selectListing(user);
    const guide = await hints.findByRole('button', { name: t.confirmedGuideTitle });
    await user.click(guide);
    expect(hints.getByText(t.confirmedAppRead)).toBeVisible();
    const queue = within(screen.getByRole('region', { name: requests.sent }));
    const replacement = { ...confirmed, version: '55b00000-1111-4111-a111-111111111111' };
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    try {
      server.use(http.get(requestsPath, async () => { await pending; return inbox([replacement]); }));
      await user.click(queue.getByRole('button', { name: requests.refresh }));
      expect(await queue.findByText(requests.checking)).toBeVisible();
      expect(screen.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
      expect(screen.queryByText(t.confirmedAppRead)).toBeNull();
    } finally {
      release();
    }
    await screen.findByRole('button', { name: t.confirmedGuideTitle });
    await waitFor(() => expect(query.isFetching()).toBe(0));
    const refreshed = screen.getByRole('button', { name: t.confirmedGuideTitle });
    expect(refreshed).toHaveAttribute('aria-expanded', 'false');
    await user.click(refreshed);
    expect(screen.getByText(t.confirmedAppRecovery)).toBeVisible();

    server.use(http.get(requestsPath, () => inbox([replacement], true)));
    await user.click(queue.getByRole('button', { name: requests.refresh }));
    expect(await screen.findByText(t.listingRequestsRegistrationChanged)).toBeVisible();
    expect(screen.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
    expect(screen.queryByText(t.confirmedAppRecovery)).toBeNull();
  });

  it('closes confirmed help on a version change and rejects reopening before an inbox refresh renders', async () => {
    const confirmed = request('approved', { confirmation: 'confirmed' });
    const replacement = { ...confirmed, version: '55b00000-1111-4111-a111-111111111111' };
    server.use(http.get(requestsPath, () => inbox([confirmed])));
    const { user, query } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.confirmedGuideTitle }));
    expect(hints.getByText(t.confirmedAppRead)).toBeVisible();
    const key = serviceRequestsKey(employee);
    act(() => {
      query.setQueryData<ServiceRequestsDto>(key, current => ({ ...current!, sent: [replacement] }));
      expect(query.getQueryState(key)?.fetchStatus).toBe('idle');
    });
    await waitFor(() => expect(hints.getByRole('button', { name: t.confirmedGuideTitle })).toHaveAttribute('aria-expanded', 'false'));
    expect(hints.queryByText(t.confirmedAppRecovery)).toBeNull();
    const closed = hints.getByRole('button', { name: t.confirmedGuideTitle });

    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(http.get(requestsPath, async () => { await pending; return inbox([replacement]); }));
    let refresh!: Promise<void>;
    try {
      act(() => {
        refresh = query.invalidateQueries({ queryKey: key, exact: true });
        expect(query.getQueryState(key)?.fetchStatus).toBe('fetching');
        // Commit a click on the previous control before the query observer renders the refresh.
        flushSync(() => closed.click());
        expect(closed).toBeInTheDocument();
        expect(closed).toHaveAttribute('aria-expanded', 'false');
      });
    } finally {
      release();
      await act(async () => { await refresh; });
    }
  });

  it('rejects a guide click after expiry before the next clock tick and removes previously open confirmed help', async () => {
    const start = Date.now();
    const clock = vi.spyOn(Date, 'now').mockReturnValue(start);
    const confirmed = request('approved', { confirmation: 'confirmed', expiresAt: new Date(start + 60_000).toISOString() });
    const other = request('approved', {
      confirmation: 'confirmed', id: '44b00000-1111-4111-a111-111111111111', expiresAt: confirmed.expiresAt,
    });
    server.use(http.get(requestsPath, () => inbox([confirmed, other])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    const [open, closed] = await hints.findAllByRole('button', { name: t.confirmedGuideTitle });
    await user.click(open);
    expect(hints.getByText(t.confirmedAppRead)).toBeVisible();
    act(() => {
      clock.mockReturnValue(start + 60_000);
      closed.click();
    });
    expect(closed).toHaveAttribute('aria-expanded', 'false');
    await waitFor(() => expect(hints.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull(), { timeout: 2_500 });
    expect(hints.getAllByText(requests.expired)).toHaveLength(2);
    expect(hints.queryByText(t.confirmedAppRead)).toBeNull();
    expect(hints.queryByText(t.confirmedAppRecovery)).toBeNull();
  });

  it('withholds confirmed help during unresolved withdrawal history and restores only a different current request', async () => {
    const target = request('approved', { confirmation: 'confirmed' });
    const neighbour = request('approved', {
      confirmation: 'confirmed', id: '44b00000-1111-4111-a111-111111111111', clientId: 'other-release-console',
    });
    let current = target;
    const withdraw = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(requestsPath, () => inbox([current, neighbour])),
      http.post(`${requestsPath}/${target.id}/withdraw`, withdraw));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    expect(await hints.findAllByRole('button', { name: t.confirmedGuideTitle })).toHaveLength(2);
    const targetRow = within(hints.getByTitle(target.id).closest('li')!);
    await user.click(targetRow.getByRole('button', { name: t.confirmedGuideTitle }));
    await user.click(targetRow.getByRole('button', { name: t.viewListingRequest }));
    const queue = within(screen.getByRole('region', { name: requests.sent }));
    const opened = document.querySelector<HTMLDetailsElement>(`details[data-request-id="${target.id}"]`)!;
    await waitFor(() => expect(opened.open).toBe(true));
    await user.click(await within(opened).findByRole('button', { name: requests.withdraw }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: requests.withdraw }));
    expect(await queue.findByText(requests.requestWithdrawn)).toBeVisible();
    expect(await screen.findByText(t.listingRequestsChanged)).toBeVisible();
    expect(screen.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
    expect(screen.queryByText(t.confirmedAppRecovery)).toBeNull();

    current = { ...target, status: 'withdrawn', confirmation: null, withdrawalCheck: 'completed' };
    await user.click(queue.getByRole('button', { name: requests.refresh }));
    const unresolved = within(await screen.findByRole('region', { name: t.listingRequests }));
    expect(await unresolved.findByText(requests.withdrawn)).toBeVisible();
    expect(await unresolved.findByText(t.listingRequestsChanged)).toBeVisible();
    expect(unresolved.queryByText(requests.withdrawalCompleted)).toBeNull();
    expect(unresolved.queryByText(t.requestAgainInApp)).toBeNull();

    current = { ...current, version: '55b00000-1111-4111-a111-111111111111' };
    await user.click(queue.getByRole('button', { name: requests.refresh }));
    const otherGuide = await screen.findByRole('button', { name: t.confirmedGuideTitle });
    const verified = within(screen.getByRole('region', { name: t.listingRequests }));
    const verifiedRow = within(verified.getByTitle(target.id).closest('li')!);
    expect(verifiedRow.getByText(requests.withdrawalCompleted)).toBeVisible();
    expect(verifiedRow.getByText(t.requestAgainInApp)).toBeVisible();
    expect(otherGuide).toHaveAttribute('aria-expanded', 'false');
    expect(within(otherGuide.closest('li')!).getByTitle(neighbour.id)).toBeVisible();
    expect(withdraw).toHaveBeenCalledTimes(1);
  });

  it.each([undefined, null, 'http://localhost/mcp', 'https://other.example.test/mcp', 'https://localhost/mcp/'])(
    'does not offer resume or a new request for approval with missing or invalid listing endpoint %s', async requestEndpoint => {
      server.use(http.get(listingPath, () => HttpResponse.json({ ...listing, requestEndpoint })),
        http.get(requestsPath, () => inbox([request('approved'), request('approved', {
          confirmation: 'confirmed', id: '44b00000-1111-4111-a111-111111111111',
        })])));
      const { user } = renderCatalog();
      const hints = await selectListing(user);
      expect(await hints.findByText(requests.confirmationRecorded)).toBeVisible();
      expect(hints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      expect(hints.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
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

  it('explains a changed business need after denial without reopening the request or offering an address', async () => {
    const denied = request('denied', { expiresAt: new Date(Date.now() - 1000).toISOString() });
    let rows = [denied];
    server.use(http.get(requestsPath, () => inbox(rows)));
    const { user, query } = renderCatalog(true);
    const hints = await selectListing(user);
    expect(await hints.findByText(t.afterDenial)).toBeVisible();
    for (const locale of ['ru', 'es', 'en'] as const) {
      act(() => setLanguage(locale));
      const translated = catalogMessages[locale];
      expect(hints.getByText(serviceRequestMessages[locale].denied)).toBeVisible();
      expect(hints.getByText(translated.afterDenial)).toBeVisible();
      expect(hints.queryByRole('button', { name: translated.resumeGuideTitle })).toBeNull();
      expect(hints.queryByRole('button', { name: translated.newRequestGuideTitle })).toBeNull();
      expect(hints.queryByText(endpoint)).toBeNull();
    }
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();

    for (const status of ['pending', 'approved'] as const) {
      rows = [denied, request(status, { id: '44b00000-1111-4111-a111-111111111111' })];
      await act(async () => { await query.invalidateQueries({ queryKey: serviceRequestsKey(employee) }); });
      expect(await hints.findByText(requests[status])).toBeVisible();
      expect(hints.getByText(requests.denied)).toBeVisible();
      expect(hints.queryByText(t.afterDenial)).toBeNull();
      expect(hints.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    }
    expect(hints.getAllByRole('button', { name: t.resumeGuideTitle })).toHaveLength(1);
  });

  it.each([
    { registrationChanged: true, requestEndpoint: endpoint, resource: endpoint },
    { registrationChanged: false, requestEndpoint: undefined, resource: endpoint },
    { registrationChanged: false, requestEndpoint: 'https://other.example.test/mcp', resource: endpoint },
    { registrationChanged: false, requestEndpoint: endpoint, resource: 'https://other.example.test/mcp' },
  ])('keeps denials visible without suggesting a fresh request on unverified data (%o)', async ({ registrationChanged, requestEndpoint, resource }) => {
    server.use(http.get(requestsPath, () => inbox([request('denied', { resource })], registrationChanged)),
      http.get(listingPath, () => HttpResponse.json({ ...listing, requestEndpoint })));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    expect(await hints.findByText(requests.denied)).toBeVisible();
    expect(hints.queryByText(t.afterDenial)).toBeNull();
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
    await screen.findByRole('button', { name: t.requestGuideTitle });
    const updated = within(screen.getByRole('region', { name: t.listingRequests }));
    expect(updated.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(updated.queryByText(endpoint)).toBeNull();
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
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(genericLogin)).toBeVisible();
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
    expect(hints.queryByText(t.codexWorkGuideTitle)).toBeNull();
    expect(hints.queryByText(genericLogin)).toBeNull();
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
  });

  it.each([true, false])('hides an open resume through refresh (success: %s)', async succeeds => {
    const approved = request('approved');
    server.use(http.get(requestsPath, () => inbox([approved])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(genericLogin)).toBeVisible();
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
      expect(screen.queryByText(t.codexWorkGuideTitle)).toBeNull();
      expect(screen.queryByText(genericLogin)).toBeNull();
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
      version: status === 'withdrawn' ? '55b00000-1111-4111-a111-111111111111' : approved.version,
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

  it('discards a former account’s open guides during an authenticated account switch', async () => {
    let accountId = employee;
    server.use(http.get('/api/auth/me', () => HttpResponse.json({
      userId: accountId, displayName: 'Synthetic Employee', primaryEmail: 'employee@example.test',
      providers: [], pendingEmailChange: null,
    })), http.get('/api/catalog', () => HttpResponse.json({ ...catalog, accountId })),
    http.get(listingPath, () => HttpResponse.json({ ...listing, accountId })),
    http.get(requestsPath, () => accountId === employee ? inbox([request('approved'), request('approved', {
      confirmation: 'confirmed', id: '44b00000-1111-4111-a111-111111111111',
    })])
      : HttpResponse.json({ accountId, sent: [], received: [] })));
    const { user, query } = renderCatalog();
    const hints = await selectListing(user);
    await user.click(await hints.findByRole('button', { name: t.resumeGuideTitle }));
    await user.click(hints.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(hints.getByText(genericLogin)).toBeVisible();
    expect(hints.getByText(endpoint)).toBeVisible();
    await user.click(hints.getByRole('button', { name: t.confirmedGuideTitle }));
    expect(hints.getByText(t.confirmedAppRecovery)).toBeVisible();
    accountId = owner;
    await act(async () => { await query.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
    await waitFor(() => expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull());
    expect(screen.queryByText(endpoint)).toBeNull();
    expect(screen.queryByText(t.codexWorkGuideTitle)).toBeNull();
    expect(screen.queryByText(genericLogin)).toBeNull();
    expect(screen.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
    expect(screen.queryByText(t.confirmedAppRecovery)).toBeNull();
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
    const nextHints = await selectListing(user);
    expect(await nextHints.findByRole('button', { name: t.requestGuideTitle })).toHaveAttribute('aria-expanded', 'false');
    expect(nextHints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(nextHints.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
  });
});

describe('Recovery and reminder navigation', () => {
  it.each([
    { rows: [], title: t.requestGuideTitle },
    { rows: [request('approved')], title: t.resumeGuideTitle },
    { rows: [request('withdrawn')], title: t.newRequestGuideTitle },
  ])('opens and copies the current guide after an exact listing retry ($title)', async ({ rows, title }) => {
    let reads = 0;
    let catalogReads = 0;
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(
      http.get('/api/catalog', () => { catalogReads++; return HttpResponse.json(catalog); }),
      http.get(listingPath, async () => {
        if (++reads === 1) return new HttpResponse(null, { status: 503 });
        await pending;
        return HttpResponse.json(listing);
      }),
      http.get(requestsPath, () => inbox(rows)),
    );
    const { user } = renderCatalog();
    const shared = within(await screen.findByRole('region', { name: t.shared }));
    await user.click(shared.getByRole('button', { name: /Runbooks/ }));
    await user.click(await screen.findByRole('button', { name: t.listingRetry }));
    try {
      await waitFor(() => expect(reads).toBe(2));
      expect(screen.queryByRole('region', { name: t.results })).toBeNull();
      const inspector = within(screen.getByRole('region', { name: t.details }));
      expect(inspector.queryByRole('button', { name: title })).toBeNull();
      expect(inspector.queryByText(endpoint)).toBeNull();
    } finally {
      release();
    }
    const inspector = within(screen.getByRole('region', { name: t.details }));
    const guide = await inspector.findByRole('button', { name: title });
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    await user.click(guide);
    expect(guide).toHaveAttribute('aria-expanded', 'true');
    expect(inspector.getByText(endpoint)).toBeVisible();
    await user.click(inspector.getByRole('button', { name: t.requestGuideCopyAddress }));
    expect(write).toHaveBeenCalledExactlyOnceWith(endpoint);
    expect(screen.queryByRole('region', { name: t.results })).toBeNull();
    expect(catalogReads).toBe(1);
    const hint = window.sessionStorage.getItem('korat:catalog-return');
    if (title === t.resumeGuideTitle) expect(hint).toBeNull();
    else expect(JSON.parse(hint!)).toEqual({ accountId: employee, publicationId, revision, expiresAt: expect.any(Number) });
  });

  it.each([503, 401, 403, 404])('handles exact retry after a failed catalog refresh (%s)', async status => {
    let catalogReads = 0;
    let listingReads = 0;
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(
      http.get('/api/catalog', async () => {
        if (++catalogReads === 1) return HttpResponse.json(catalog);
        await pending;
        return new HttpResponse(null, { status });
      }),
      http.get(listingPath, () => ++listingReads === 1
        ? new HttpResponse(null, { status: 503 }) : HttpResponse.json(listing)),
    );
    const { user } = renderCatalog();
    const shared = within(await screen.findByRole('region', { name: t.shared }));
    await user.click(shared.getByRole('button', { name: /Runbooks/ }));
    const back = await screen.findByRole('button', { name: t.backToRefreshedResults });
    try {
      await user.click(back);
      await waitFor(() => expect(catalogReads).toBe(2));
      expect(await screen.findByText(t.refreshing)).toBeVisible();
      expect(screen.queryByRole('region', { name: t.results })).toBeNull();
      expect(screen.queryByText(endpoint)).toBeNull();
      expect(listingReads).toBe(1);
    } finally {
      release();
    }
    if (status !== 503) {
      if (status === 404) expect(await screen.findByText(t.listingUnavailable)).toBeVisible();
      else expect(await screen.findByRole('link', { name: t.continueSso })).toBeVisible();
      expect(screen.queryByRole('button', { name: t.listingRetry })).toBeNull();
      expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
      expect(screen.queryByRole('region', { name: t.results })).toBeNull();
      expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
      return;
    }
    await user.click(await screen.findByRole('button', { name: t.listingRetry }));
    const guide = await screen.findByRole('button', { name: t.requestGuideTitle });
    await user.click(guide);
    expect(guide).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByText(endpoint)).toBeVisible();
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    await user.click(screen.getByRole('button', { name: t.requestGuideCopyAddress }));
    expect(write).toHaveBeenCalledExactlyOnceWith(endpoint);
    expect(JSON.parse(window.sessionStorage.getItem('korat:catalog-return')!))
      .toEqual({ accountId: employee, publicationId, revision, expiresAt: expect.any(Number) });
    expect(screen.queryByRole('region', { name: t.results })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Return to service' })).toBeNull();
    expect(catalogReads).toBe(2);
    expect(listingReads).toBe(2);

    server.use(http.get('/api/catalog', () => { catalogReads++; return HttpResponse.json(catalog); }));
    await user.click(screen.getByRole('button', { name: t.backToRefreshedResults }));
    expect(await screen.findByRole('button', { name: 'Return to service' })).toBeVisible();
    expect(screen.getByRole('region', { name: t.results })).toBeVisible();
    expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(catalogReads).toBe(3);
    expect(listingReads).toBe(2);
  });

  it.each(['desktop search', 'mobile back', 'mobile Escape', 'mobile slash', 'mobile back and type', 'mobile back and tap'] as const)(
    'keeps keyboard navigation usable during delayed reminder account verification (%s)', async action => {
      const second = { ...summary, id: revision, name: 'Disaster playbook' };
      server.use(http.get('/api/catalog', () => HttpResponse.json({
        ...catalog, shared: { status: 'ready', services: [summary, second] },
      })));
      const mobile = action !== 'desktop search';
      const typing = action === 'desktop search' || action === 'mobile slash' || action === 'mobile back and type';
      const { user } = renderCatalog(mobile);
      const hints = await selectListing(user);
      await user.click(await hints.findByRole('button', { name: t.requestGuideTitle }));
      let release!: () => void;
      let begin!: () => void;
      const pending = new Promise<void>(resolve => { release = resolve; });
      const started = new Promise<void>(resolve => { begin = resolve; });
      server.use(http.get('/api/auth/me', async () => {
        begin();
        await pending;
        return HttpResponse.json({
          userId: employee, displayName: 'Synthetic Employee', primaryEmail: 'employee@example.test',
          providers: [], pendingEmailChange: null,
        });
      }));
      const search = screen.getByRole('searchbox', { name: t.search });
      try {
        if (action === 'desktop search') await user.type(search, 'D');
        else if (action.startsWith('mobile back')) await user.click(screen.getByRole('button', { name: t.backToResults }));
        else await user.keyboard(action === 'mobile Escape' ? '{Escape}' : '/');
        await started;
        expect(await screen.findByText(t.refreshing)).toBeVisible();
        expect(screen.queryByRole('button', { name: /Runbooks/ })).toBeNull();
        expect(screen.queryByRole('button', { name: /Disaster playbook/ })).toBeNull();
        expect(screen.queryByText(endpoint)).toBeNull();
        if (typing) {
          expect(screen.getByRole('searchbox', { name: t.search })).toBe(search);
          await waitFor(() => expect(search).toHaveFocus());
          await user.keyboard(action === 'desktop search' ? 'isaster' : 'Disaster');
          expect(search).toHaveValue('Disaster');
        } else if (action === 'mobile back and tap') {
          await waitFor(() => expect(search).toHaveFocus());
          await user.click(search);
          expect(search).toHaveValue('');
        }
      } finally {
        release();
      }
      expect(await screen.findByRole('button', { name: 'Return to service' })).toBeVisible();
      expect(await screen.findByRole('button', { name: /Disaster playbook/ })).toBeVisible();
      if (typing) {
        expect(search).toHaveFocus();
        expect(search).toHaveValue('Disaster');
        expect(screen.queryByRole('button', { name: /Runbooks/ })).toBeNull();
      } else if (action === 'mobile back and tap') {
        // Give the row-restoration effect time to run after the result commits.
        await act(async () => { await new Promise<void>(resolve => window.requestAnimationFrame(() => resolve())); });
        expect(search).toHaveFocus();
        expect(search).toHaveValue('');
      } else {
        await waitFor(() => expect(screen.getByRole('button', { name: /Runbooks/ })).toHaveFocus());
      }
    },
  );

  it.each([
    { target: 'account', failedCatalogRefresh: false },
    { target: 'listing', failedCatalogRefresh: false },
    { target: 'account', failedCatalogRefresh: true },
    { target: 'listing', failedCatalogRefresh: true },
  ] as const)('blocks recovered guide copying as soon as a fresh $target check starts (failed catalog refresh=$failedCatalogRefresh)', async ({ target, failedCatalogRefresh }) => {
    let reads = 0;
    let catalogReads = 0;
    server.use(
      http.get('/api/catalog', () => ++catalogReads === 1 || !failedCatalogRefresh
        ? HttpResponse.json(catalog) : new HttpResponse(null, { status: 503 })),
      http.get(listingPath, () => ++reads === 1
        ? new HttpResponse(null, { status: 503 }) : HttpResponse.json(listing)),
    );
    const { user, query } = renderCatalog();
    const shared = within(await screen.findByRole('region', { name: t.shared }));
    await user.click(shared.getByRole('button', { name: /Runbooks/ }));
    if (failedCatalogRefresh) {
      await user.click(await screen.findByRole('button', { name: t.backToRefreshedResults }));
      await waitFor(() => expect(catalogReads).toBe(2));
    }
    await user.click(await screen.findByRole('button', { name: t.listingRetry }));
    const guide = await screen.findByRole('button', { name: t.requestGuideTitle });
    await user.click(guide);
    const copy = screen.getByRole('button', { name: t.requestGuideCopyAddress });
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    const prefix = target === 'account' ? queryKeys.auth.me() : ['shared-service-listing', employee];
    const key = query.getQueryCache().findAll({ queryKey: prefix, type: 'active' })[0].queryKey;
    let release!: () => void;
    let begin!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    const started = new Promise<void>(resolve => { begin = resolve; });
    server.use(http.get(target === 'account' ? '/api/auth/me' : listingPath, async () => {
      begin();
      await pending;
      return new HttpResponse(null, { status: 403 });
    }));
    let refresh!: Promise<void>;
    try {
      act(() => {
        refresh = query.invalidateQueries({ queryKey: key, exact: true });
        expect(query.getQueryState(key)?.fetchStatus).toBe('fetching');
        copy.click();
      });
      await started;
      expect(write).not.toHaveBeenCalled();
      await waitFor(() => expect(screen.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull());
      expect(screen.queryByText(endpoint)).toBeNull();
      expect(screen.queryByRole('region', { name: t.results })).toBeNull();
    } finally {
      release();
      await act(async () => { await refresh; });
    }
  });
});

describe('Freshness across a recovered listing', () => {
  async function openRecoveredGuide() {
    let reads = 0;
    server.use(http.get(listingPath, () => ++reads === 1
      ? new HttpResponse(null, { status: 503 }) : HttpResponse.json(listing)));
    const rendered = renderCatalog(true);
    const shared = within(await screen.findByRole('region', { name: t.shared }));
    await rendered.user.click(shared.getByRole('button', { name: /Runbooks/ }));
    await rendered.user.click(await screen.findByRole('button', { name: t.listingRetry }));
    await rendered.user.click(await screen.findByRole('button', { name: t.requestGuideTitle }));
    expect(screen.getByText(endpoint)).toBeVisible();
    return rendered;
  }

  it.each([
    { catalogResponse: 403, listingResponse: 200 },
    { catalogResponse: 404, listingResponse: 404 },
    { catalogResponse: 'empty', listingResponse: 403 },
    { catalogResponse: 'empty', listingResponse: 200 },
  ] as const)('keeps focus revalidation on the exact listing during a delayed account check ($catalogResponse/$listingResponse)', async ({ catalogResponse, listingResponse }) => {
    const { user, query } = await openRecoveredGuide();
    let release!: () => void;
    let begin!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    const started = new Promise<void>(resolve => { begin = resolve; });
    let catalogReads = 0;
    let listingReads = 0;
    server.use(
      http.get('/api/auth/me', async () => {
        begin();
        await pending;
        return HttpResponse.json({
          userId: employee, displayName: 'Synthetic Employee', primaryEmail: 'employee@example.test',
          providers: [], pendingEmailChange: null,
        });
      }),
      http.get('/api/catalog', () => {
        catalogReads++;
        return catalogResponse === 'empty' ? HttpResponse.json({
          ...catalog, shared: { status: 'ready', services: [] },
        }) : new HttpResponse(null, { status: catalogResponse });
      }),
      http.get(listingPath, () => {
        listingReads++;
        return listingResponse === 200 ? HttpResponse.json(listing) : new HttpResponse(null, { status: listingResponse });
      }),
    );
    try {
      const queue = within(screen.getByRole('region', { name: requests.sent }));
      await user.click(queue.getByRole('button', { name: requests.refresh }));
      await started;
      expect(await screen.findByText(t.refreshing)).toBeVisible();
      act(() => window.dispatchEvent(new Event('focus')));
      expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
      expect(screen.queryByText(endpoint)).toBeNull();
      expect(screen.queryByRole('region', { name: t.results })).toBeNull();
    } finally {
      release();
    }
    await waitFor(() => expect(query.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('idle'));
    await waitFor(() => expect(listingReads).toBeGreaterThan(0));
    await waitFor(() => expect(query.isFetching()).toBe(0));
    expect(catalogReads).toBe(0);
    if (listingResponse === 200) {
      const guide = await screen.findByRole('button', { name: t.requestGuideTitle });
      expect(guide).toHaveAttribute('aria-expanded', 'false');
      expect(screen.queryByText(endpoint)).toBeNull();
      await user.click(guide);
      expect(screen.getByText(endpoint)).toBeVisible();
    } else {
      if (listingResponse === 404) expect(await screen.findByText(t.listingUnavailable)).toBeVisible();
      else expect(await screen.findByRole('link', { name: t.continueSso })).toBeVisible();
      expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
      expect(screen.queryByText(endpoint)).toBeNull();
      expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
    }
    expect(screen.queryByRole('region', { name: t.results })).toBeNull();

    if (catalogResponse === 'empty' && listingResponse === 200) {
      const before = listingReads;
      await user.click(screen.getByRole('button', { name: t.backToRefreshedResults }));
      expect(await screen.findByRole('region', { name: t.results })).toBeVisible();
      expect(catalogReads).toBe(1);
      expect(listingReads).toBe(before);
      expect(screen.queryByRole('button', { name: /Runbooks/ })).toBeNull();
      expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
      expect(screen.queryByText(endpoint)).toBeNull();
      await waitFor(() => expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull());
    }
  });

  it.each([
    { focusSource: 'window', forbidden: true },
    { focusSource: 'window', forbidden: false },
    { focusSource: 'visibility', forbidden: true },
    { focusSource: 'visibility', forbidden: false },
  ] as const)('rechecks the inbox after identical immediate recovered listing on $focusSource (forbidden=$forbidden)', async ({ focusSource, forbidden }) => {
    const { query } = await openRecoveredGuide();
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    const copy = screen.getByRole('button', { name: t.requestGuideCopyAddress });
    let catalogReads = 0;
    let listingReads = 0;
    let inboxReads = 0;
    server.use(
      http.get('/api/catalog', () => { catalogReads++; return HttpResponse.json(catalog); }),
      http.get(listingPath, () => { listingReads++; return HttpResponse.json(listing); }),
      http.get(requestsPath, () => {
        inboxReads++;
        return forbidden ? new HttpResponse(null, { status: 403 }) : inbox([request('pending')]);
      }),
    );
    act(() => {
      if (focusSource === 'window') window.dispatchEvent(new Event('focus'));
      else { focusManager.setFocused(false); focusManager.setFocused(true); }
      // Old controls may still exist until React commits the new visit.
      copy.click();
    });
    expect(write).not.toHaveBeenCalled();
    await waitFor(() => expect(listingReads).toBeGreaterThan(0));
    await waitFor(() => expect(query.isFetching()).toBe(0));
    const inspector = within(screen.getByRole('region', { name: t.details }));
    expect(await inspector.findByText(forbidden ? t.listingRequestsUnavailable : t.listingRequestPending)).toBeVisible();
    expect(inboxReads).toBeGreaterThan(0);
    expect(inspector.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(inspector.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    expect(inspector.queryByText(endpoint)).toBeNull();
    expect(catalogReads).toBe(0);
    expect(screen.queryByRole('region', { name: t.results })).toBeNull();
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
        expect(hints.queryByText(t.afterDenial)).toBeNull();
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

  it('distinguishes scope sets within one app and resumes only the remaining approval after refresh', async () => {
    const ordinary = request('approved', { confirmation: 'confirmed', callbackNumber: 1 });
    const offline = request('approved', {
      id: '44a00000-2222-4111-a111-111111111111', version: '55a00000-2222-4111-a111-111111111111', confirmation: 'otherConfirmed',
      callbackNumber: 1, offlineAccess: true,
    });
    const network = vi.fn();
    server.events.on('request:start', ({ request }) => network(request.method));
    server.use(http.get(requestsPath, () => inbox([ordinary, offline])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    await hints.findByText(requests.otherRequestConfirmed);
    const ordinaryRow = within(hints.getByTitle(ordinary.id).closest('li')!);
    const offlineRow = within(hints.getByTitle(offline.id).closest('li')!);
    for (const row of [ordinaryRow, offlineRow]) {
      expect(row.getByText(requests.scopes)).toBeVisible();
      expect(row.getByText('korat:mcp')).toBeVisible();
    }
    expect(ordinaryRow.queryByText('offline_access')).toBeNull();
    expect(offlineRow.getByText('offline_access')).toBeVisible();
    expect(ordinaryRow.getByText(requests.confirmationRecorded)).toBeVisible();
    expect(offlineRow.getByText(requests.otherRequestConfirmed)).toBeVisible();
    expect(offlineRow.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
    expect(hints.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    await user.click(ordinaryRow.getByRole('button', { name: t.confirmedGuideTitle }));
    expect(ordinaryRow.getByText(t.confirmedAppRead)).toBeVisible();

    server.use(http.get(requestsPath, () => inbox([
      { ...offline, confirmation: 'returnToApp' },
      { ...ordinary, status: 'withdrawn', confirmation: null, version: revision },
    ])));
    const queue = within(screen.getByRole('region', { name: requests.sent }));
    await user.click(queue.getByRole('button', { name: requests.refresh }));
    const resume = await screen.findByRole('button', { name: t.resumeGuideTitle });
    const refreshed = within(screen.getByRole('region', { name: t.listingRequests }));
    const remainingRow = within(refreshed.getByTitle(offline.id).closest('li')!);
    const withdrawnRow = within(refreshed.getByTitle(ordinary.id).closest('li')!);
    expect(remainingRow.getByRole('button', { name: t.resumeGuideTitle })).toBe(resume);
    expect(resume).toHaveAttribute('aria-expanded', 'false');
    expect(resume).toHaveAccessibleDescription(/Requested scopes.*korat:mcp.*offline_access/);
    expect(refreshed.queryByText(t.confirmedAppRead)).toBeNull();
    expect(refreshed.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
    expect(withdrawnRow.getByText(requests.withdrawn)).toBeVisible();
    expect(withdrawnRow.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(withdrawnRow.getByText('korat:mcp')).toBeVisible();
    expect(remainingRow.getByText('offline_access')).toBeVisible();
    await user.click(resume);
    expect(remainingRow.getByText(t.resumeGuideReview)).toBeVisible();
    await user.click(remainingRow.getByText(t.codexWorkGuideTitle, { selector: 'summary' }));
    expect(remainingRow.getByText(t.codexWorkResumeSetup)).toBeVisible();
    expect(remainingRow.queryByText(/mcp_oauth_callback_port/)).toBeNull();
    expect(remainingRow.queryByRole('button', { name: t.codexProfileCopyComparison })).toBeNull();

    await user.click(remainingRow.getByRole('button', { name: t.viewListingRequest }));
    const expanded = document.querySelector<HTMLElement>('details[open][data-request-id]')!;
    expect(expanded).toHaveAttribute('data-request-id', offline.id);
    expect(expanded).toHaveTextContent('korat:mcp');
    expect(expanded).toHaveTextContent('offline_access');
    expect(within(expanded).getByText(requests.callbackNumber).nextElementSibling).toHaveTextContent(/^1$/);
    expect(network.mock.calls.length).toBeGreaterThan(0);
    expect(network.mock.calls.every(([method]) => method === 'GET')).toBe(true);
  });

  it.each([
    { label: 'different registrations', fields: { clientId: 'other-console' } },
    { label: 'repeated identical permissions', fields: { offlineAccess: false } },
    { label: 'another resource', fields: { resource: 'https://other.example.test/mcp' } },
    { label: 'a changed registration', fields: {}, registrationChanged: true },
  ])('omits scope rows for $label', async ({ fields, registrationChanged }) => {
    const ordinary = request('approved');
    const second = request('approved', {
      id: '44a00000-2222-4111-a111-111111111111', offlineAccess: true, ...fields,
    });
    server.use(http.get(requestsPath, () => inbox([ordinary, second], registrationChanged)));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    expect(await hints.findByTitle(ordinary.id)).toBeVisible();
    expect(hints.getByTitle(second.id)).toBeVisible();
    expect(hints.queryByText(requests.scopes)).toBeNull();
    expect(hints.queryByText('korat:mcp')).toBeNull();
    expect(hints.queryByText('offline_access')).toBeNull();
  });

  it.each(['pending', 'approved'] as const)('states the connection limit of each %s request in three languages', async status => {
    const ordinary = request(status);
    const renewable = request(status, { id: '44a00000-2222-4111-a111-111111111111', offlineAccess: true });
    const denied = request('denied', { id: '44a00000-3333-4111-a111-111111111111' });
    server.use(http.get(requestsPath, () => inbox([ordinary, renewable, denied])));
    const { user } = renderCatalog();
    const hints = await selectListing(user);
    const row = async (id: string) => (await hints.findByTitle(id)).closest('li')!;
    for (const locale of ['en', 'ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const messages = serviceRequestMessages[locale];
      expect(await row(ordinary.id)).toHaveTextContent(`${messages.connection} ${messages.connectionOnline}`);
      expect(await row(renewable.id)).toHaveTextContent(`${messages.connection} ${messages.connectionRenewable}`);
      expect(await row(denied.id)).not.toHaveTextContent(messages.connection);
    }
  });
});

describe('Sent request disclosures across automatic Catalog revalidation (#272)', () => {
  function detailsOf(row: ServiceRequestDto) {
    const queue = screen.getByRole('region', { name: requests.sent });
    return queue.querySelector<HTMLDetailsElement>(`details[data-request-id="${row.id}"]`);
  }

  async function openHistory() {
    const approved = request('approved', { callbackNumber: 2, offlineAccess: true });
    const prior = request('denied', {
      id: '44b00000-1111-4111-a111-111111111111', callbackNumber: 1,
      expiresAt: '2099-01-01T21:15:29Z',
    });
    const closed = request('denied', { id: '44c00000-1111-4111-a111-111111111111' });
    server.use(http.get(requestsPath, () => inbox([approved, prior, closed])));
    const { user, query } = renderCatalog();
    await selectListing(user);
    await waitFor(() => expect(query.isFetching()).toBe(0));
    await waitFor(() => expect(detailsOf(prior)).toBeInTheDocument());
    for (const row of [approved, prior]) {
      const details = detailsOf(row)!;
      const summary = details.querySelector('summary')!;
      await user.click(summary);
      summary.focus();
      expect(details.open).toBe(true);
    }
    expect(detailsOf(prior)?.querySelector('summary')).toHaveFocus();
    expect(detailsOf(closed)?.open).toBe(false);
    return { user, query, approved, prior, closed };
  }

  async function refreshHistory(query: QueryClient, response: () => Response, whileChecking?: () => void) {
    let release!: () => void;
    const held = new Promise<void>(resolve => { release = resolve; });
    let reads = 0;
    server.use(http.get(requestsPath, async () => {
      reads++;
      await held;
      return response();
    }));
    try {
      // Reproduce normal browser focus/visibility handling with the service listing selected.
      act(() => {
        focusManager.setFocused(false);
        window.dispatchEvent(new Event('focus'));
        focusManager.setFocused(true);
      });
      await waitFor(() => expect(reads).toBeGreaterThan(0));
      const queue = within(screen.getByRole('region', { name: requests.sent }));
      expect(await queue.findByText(requests.checking)).toBeVisible();
      expect(queue.queryByText(requests.callbackNumber)).toBeNull();
      expect(queue.queryByText(requests.expiresAt)).toBeNull();
      expect(queue.queryByRole('button', { name: requests.withdraw })).toBeNull();
      expect(queue.queryByRole('button', { name: requests.continueInstructions })).toBeNull();
      expect(queue.queryByText('offline_access')).toBeNull();
      expect(queue.queryByText('Release Console', { exact: false })).toBeNull();
      whileChecking?.();
    } finally {
      release();
    }
    await waitFor(() => expect(query.isFetching()).toBe(0));
  }

  it('updates the current attempt in both views without transferring it or resetting the selected summary', async () => {
    const confirmed = request('approved', { confirmation: 'confirmed' });
    const other = request('approved', { confirmation: 'confirmed', id: '44b00000-1111-4111-a111-111111111111' });
    const wrongResource = request('approved', { confirmation: 'confirmed', id: '44c00000-1111-4111-a111-111111111111',
      resource: 'https://other.example.test/mcp', connectionAttemptRecorded: true });
    server.use(http.get(requestsPath, () => inbox([confirmed, other, wrongResource])));
    const { query, user } = renderCatalog(true);
    const hints = await selectListing(user);
    const message = requests.employeeConnectionAttemptRecorded;
    await hints.findAllByText(requests.confirmationRecorded);
    expect(hints.queryByText(message)).toBeNull();
    await waitFor(() => expect(query.isFetching()).toBe(0));
    const initial = detailsOf(confirmed)!;
    const selected = initial.querySelector('summary')!;
    await user.click(selected);
    selected.focus();
    expect(initial.open).toBe(true);
    const attempted = { ...confirmed, connectionAttemptRecorded: true as const };
    await refreshHistory(query, () => inbox([attempted, other, wrongResource]), () => {
      expect(screen.queryByText(message)).toBeNull();
    });
    await waitFor(() => expect(within(detailsOf(confirmed)!).getByText(message)).toBeVisible());
    expect(detailsOf(confirmed)?.open).toBe(true);
    expect(detailsOf(confirmed)?.querySelector('summary')).toHaveFocus();
    for (const locale of ['en', 'ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const localized = serviceRequestMessages[locale].employeeConnectionAttemptRecorded;
      const listing = within(screen.getByRole('region', { name: catalogMessages[locale].listingRequests }));
      const queueRow = document.querySelector<HTMLDetailsElement>(`details[data-request-id="${confirmed.id}"]`)!;
      expect(within(queueRow).getByText(localized)).toBeVisible();
      expect(within(listing.getByTitle(confirmed.id).closest('li')!).getByText(localized)).toBeVisible();
      expect(listing.getAllByText(localized)).toHaveLength(1);
      act(() => setLanguage('en'));
    }
    const replacement = { ...confirmed, version: '55b00000-1111-4111-a111-111111111111' };
    await refreshHistory(query, () => inbox([replacement, other]), () => {
      expect(screen.queryByText(message)).toBeNull();
    });
    await waitFor(() => expect(detailsOf(replacement)).toBeInTheDocument());
    expect(screen.queryByText(message)).toBeNull();
  });

  it('restores both open requests and exact summary focus after an unchanged held refresh', async () => {
    const { query, approved, prior, closed } = await openHistory();
    const newcomer = request('denied', { id: '44d00000-1111-4111-a111-111111111111' });
    await refreshHistory(query, () => inbox([newcomer, closed, prior, approved]));
    await waitFor(() => expect(detailsOf(prior)?.open).toBe(true));
    expect(detailsOf(approved)?.open).toBe(true);
    expect(detailsOf(closed)?.open).toBe(false);
    expect(detailsOf(newcomer)?.open).toBe(false);
    expect(detailsOf(prior)?.querySelector('summary')).toHaveFocus();
    const denied = within(detailsOf(prior)!);
    expectAccessReviewTime(denied.getByText(requests.expiresAt).nextElementSibling?.querySelector('time'), prior.expiresAt);
    expect(denied.queryByRole('button', { name: requests.continueInstructions })).toBeNull();
    expect(within(detailsOf(approved)!).getByText('offline_access')).toBeVisible();
  });

  it.each([
    { scenario: 'changed version', fields: { version: '55b00000-1111-4111-a111-111111111111' } },
    { scenario: 'changed facts', fields: { callbackNumber: 3 } },
    { scenario: 'changed status', fields: { status: 'withdrawn' } },
    { scenario: 'changed confirmation', fields: { confirmation: 'confirmed' }, changeApproved: true },
    { scenario: 'removed', fields: null },
  ] satisfies { scenario: string; fields: Partial<ServiceRequestDto> | null; changeApproved?: boolean }[])(
    'does not transfer a disclosure choice or focus after $scenario', async ({ fields, changeApproved }) => {
      const { query, approved, prior, closed } = await openHistory();
      const changed = changeApproved ? approved : prior;
      const unchanged = changeApproved ? prior : approved;
      detailsOf(changed)!.querySelector('summary')!.focus();
      const rows = fields ? [closed, { ...changed, ...fields }, unchanged] : [closed, unchanged];
      await refreshHistory(query, () => inbox(rows));
      await waitFor(() => expect(detailsOf(unchanged)?.open).toBe(true));
      if (!fields) expect(detailsOf(changed)).toBeNull();
      else expect(detailsOf(changed)?.open).toBe(false);
      expect(detailsOf(closed)?.open).toBe(false);
      expect(document.activeElement?.closest('details')).toBeNull();
    },
  );

  it('closes a changed focused denial after an immediate automatic refresh', async () => {
    const { query, approved, prior, closed } = await openHistory();
    server.use(http.get(requestsPath, () => inbox([approved, { ...prior, callbackNumber: 23456 }, closed])));
    act(() => {
      focusManager.setFocused(false);
      window.dispatchEvent(new Event('focus'));
      focusManager.setFocused(true);
    });
    await waitFor(() => expect(within(detailsOf(prior)!).getByText(requests.callbackNumber).nextElementSibling?.textContent).toBe('23456'));
    await waitFor(() => expect(query.isFetching()).toBe(0));
    expect(detailsOf(prior)?.open).toBe(false);
    expect(document.activeElement?.closest('details')).toBeNull();
    expect(detailsOf(approved)?.open).toBe(true);
    expect(detailsOf(closed)?.open).toBe(false);
  });

  it('keeps unchanged choices and focus after immediate reordering and optional field normalization', async () => {
    const { user, query, approved, prior, closed } = await openHistory();
    await user.click(detailsOf(prior)!.querySelector('summary')!);
    const summary = detailsOf(closed)!.querySelector('summary')!;
    await user.click(summary);
    summary.focus();
    expect(detailsOf(prior)?.open).toBe(false);
    expect(detailsOf(closed)?.open).toBe(true);
    const { id, ...facts } = closed;
    server.use(http.get(requestsPath, () => inbox([
      { ...facts, callbackNumber: null, confirmation: null, id }, { ...prior, confirmation: null }, approved,
    ])));
    act(() => {
      focusManager.setFocused(false);
      window.dispatchEvent(new Event('focus'));
      focusManager.setFocused(true);
    });
    await waitFor(() => expect(screen.getByRole('region', { name: requests.sent }).querySelector('details')).toHaveAttribute('data-request-id', id));
    await waitFor(() => expect(query.isFetching()).toBe(0));
    expect(detailsOf(approved)?.open).toBe(true);
    expect(detailsOf(prior)?.open).toBe(false);
    expect(detailsOf(closed)?.open).toBe(true);
    expect(detailsOf(closed)?.querySelector('summary')).toHaveFocus();
  });

  it.each(['confirmation', 'withdrawal', 'registration', 'expiry'] as const)(
    'discards invalid disclosure choices when %s updates without a checking render', async scenario => {
      const { query, approved, prior, closed } = await openHistory();
      detailsOf(approved)!.querySelector('summary')!.focus();
      const key = serviceRequestsKey(employee);
      const next = scenario === 'confirmation' ? { ...approved, confirmation: 'confirmed' as const }
        : scenario === 'withdrawal' ? {
          ...approved, status: 'withdrawn' as const, version: '55b00000-1111-4111-a111-111111111111', confirmation: null,
        } : approved;
      if (scenario === 'expiry') vi.spyOn(Date, 'now').mockReturnValue(Date.parse(approved.expiresAt) + 1);
      act(() => {
        expect(query.getQueryState(key)?.fetchStatus).toBe('idle');
        query.setQueryData<ServiceRequestsDto>(key, {
          accountId: employee, sent: [next, prior, closed], received: [], registrationChanged: scenario === 'registration',
        });
        expect(query.getQueryState(key)?.fetchStatus).toBe('idle');
      });
      if (scenario === 'registration') {
        expect(await within(screen.getByRole('region', { name: requests.sent })).findByText(requests.registrationChanged)).toBeVisible();
      } else {
        const expected = scenario === 'confirmation' ? requests.confirmationRecorded
          : scenario === 'withdrawal' ? requests.withdrawn : requests.expired;
        await waitFor(() => expect(detailsOf(approved)?.querySelector('summary')).toHaveTextContent(expected));
      }
      expect(detailsOf(approved)?.open).toBe(false);
      expect(detailsOf(prior)?.open).toBe(scenario !== 'registration');
      expect(detailsOf(closed)?.open).toBe(false);
      expect(document.activeElement?.closest('details')).toBeNull();
    },
  );

  it.each(['expired', 'approved'] as const)('resets overdue history on a read in the same millisecond (status=%s)', async status => {
    vi.spyOn(Date, 'now').mockReturnValue(Date.now());
    const { user, query, approved, prior, closed } = await openHistory();
    const key = serviceRequestsKey(employee);
    const expired = { ...prior, status, expiresAt: '2020-01-01T00:00:00Z' };
    function replace(callbackNumber: number) {
      act(() => {
        query.setQueryData<ServiceRequestsDto>(key, {
          accountId: employee, sent: [approved, expired, { ...closed, callbackNumber }], received: [],
        });
      });
    }
    replace(100);
    await waitFor(() => expect(detailsOf(expired)?.querySelector('summary')).toHaveTextContent(requests.expired));
    const before = query.getQueryState(key)!;
    const summary = detailsOf(expired)!.querySelector('summary')!;
    await user.click(summary);
    summary.focus();
    expect(detailsOf(expired)?.open).toBe(true);
    replace(101);
    await waitFor(() => expect(within(detailsOf(closed)!).getByText(requests.callbackNumber).nextElementSibling?.textContent).toBe('101'));
    expect(query.getQueryState(key)?.dataUpdatedAt).toBe(before.dataUpdatedAt);
    expect(query.getQueryState(key)?.dataUpdateCount).toBe(before.dataUpdateCount + 1);
    expect(detailsOf(expired)?.open).toBe(false);
    expect(document.activeElement?.closest('details')).toBeNull();
    expect(detailsOf(approved)?.open).toBe(true);
  });

  it('restores exact summary focus independently of a manually closed disclosure', async () => {
    const { user, query, approved, prior, closed } = await openHistory();
    const summary = detailsOf(prior)!.querySelector('summary')!;
    await user.click(summary);
    summary.focus();
    expect(detailsOf(prior)?.open).toBe(false);
    await refreshHistory(query, () => inbox([approved, prior, closed]));
    await waitFor(() => expect(detailsOf(prior)?.querySelector('summary')).toHaveFocus());
    expect(detailsOf(prior)?.open).toBe(false);
    expect(detailsOf(approved)?.open).toBe(true);
    expect(detailsOf(closed)?.open).toBe(false);
  });

  it.each([false, true])('keeps a manually closed request closed and respects focus moved away (blurred=%s)', async blurred => {
    const { user, query, approved, prior, closed } = await openHistory();
    await user.click(detailsOf(approved)!.querySelector('summary')!);
    expect(detailsOf(approved)?.open).toBe(false);
    detailsOf(prior)!.querySelector('summary')!.focus();
    let refreshButton!: HTMLElement;
    await refreshHistory(query, () => inbox([approved, prior, closed]), () => {
      refreshButton = within(screen.getByRole('region', { name: requests.sent })).getByRole('button', { name: requests.refresh });
      refreshButton.focus();
      expect(refreshButton).toHaveFocus();
      if (blurred) refreshButton.blur();
    });
    await waitFor(() => expect(detailsOf(prior)?.open).toBe(true));
    expect(detailsOf(approved)?.open).toBe(false);
    expect(detailsOf(closed)?.open).toBe(false);
    expect(blurred ? document.body : refreshButton).toHaveFocus();
  });

  it.each(['wheel', 'touchmove', 'PageUp', 'Home', ' '] as const)('respects manual navigation during a held refresh (%s)', async gesture => {
    const { query, approved, prior, closed } = await openHistory();
    await refreshHistory(query, () => inbox([approved, prior, closed]), () => {
      expect(document.body).toHaveFocus();
      if (gesture === 'wheel') fireEvent.wheel(document.body, { deltaY: -200 });
      else if (gesture === 'touchmove') fireEvent.touchMove(document.body);
      else fireEvent.keyDown(document.body, { key: gesture });
    });
    await waitFor(() => expect(detailsOf(prior)?.open).toBe(true));
    expect(detailsOf(approved)?.open).toBe(true);
    expect(detailsOf(closed)?.open).toBe(false);
    expect(document.body).toHaveFocus();
  });

  it.each([
    'none', 'wheel', 'touchmove', 'PageUp', 'Home', 'End', 'Home then reselect', 'Home then prior summary', 'Home then another control',
    'Space', 'Enter', 'Home then Space', 'Home then Enter', 'Space then Home', 'Home then tab return', 'Home then refocus',
  ] as const)(
    'respects navigation after a different summary is chosen before the inbox check (%s)', async gesture => {
      const { query, approved, prior, closed } = await openHistory();
      let releaseCatalog!: () => void;
      let releaseInbox!: () => void;
      const catalogHeld = new Promise<void>(resolve => { releaseCatalog = resolve; });
      const inboxHeld = new Promise<void>(resolve => { releaseInbox = resolve; });
      let catalogReads = 0;
      let inboxReads = 0;
      const refreshButton = within(screen.getByRole('region', { name: requests.sent }))
        .getByRole('button', { name: requests.refresh });
      server.use(
        http.get('/api/catalog', async () => {
          catalogReads++;
          await catalogHeld;
          return HttpResponse.json(catalog);
        }),
        http.get(requestsPath, async () => {
          inboxReads++;
          await inboxHeld;
          return inbox([approved, prior, closed]);
        }),
      );
      try {
        const oldSummary = detailsOf(prior)!.querySelector('summary')!;
        act(() => {
          window.dispatchEvent(new Event('focus'));
          fireEvent.focusIn(oldSummary);
        });
        await waitFor(() => expect(catalogReads).toBeGreaterThan(0));
        expect(inboxReads).toBe(0);
        expect(oldSummary).toHaveFocus();
        const selected = detailsOf(approved)!.querySelector('summary')!;
        selected.focus();
        expect(selected).toHaveFocus();
        if (gesture === 'wheel') fireEvent.wheel(selected, { deltaY: -200 });
        else if (gesture === 'touchmove') fireEvent.touchMove(selected);
        else if (gesture.startsWith('Home')) fireEvent.keyDown(selected, { key: 'Home' });
        else if (gesture === 'PageUp' || gesture === 'End') fireEvent.keyDown(selected, { key: gesture });
        const activationKey = gesture.includes('Space') ? ' ' : gesture.includes('Enter') ? 'Enter' : undefined;
        if (activationKey) {
          // Model two native activations, closing and reopening the same disclosure.
          for (const open of [false, true]) {
            fireEvent.keyDown(selected, { key: activationKey });
            detailsOf(approved)!.open = open;
            fireEvent.keyUp(selected, { key: activationKey });
          }
        }
        if (gesture === 'Space then Home') fireEvent.keyDown(selected, { key: 'Home' });
        expect(selected).toHaveFocus();
        if (gesture === 'Home then reselect') fireEvent.pointerDown(selected);
        if (gesture === 'Home then prior summary') oldSummary.focus();
        if (gesture === 'Home then another control') refreshButton.focus();
        if (gesture === 'Home then refocus') {
          refreshButton.focus();
          selected.focus();
          expect(selected).toHaveFocus();
        }
        if (gesture === 'Home then tab return') {
          act(() => {
            document.dispatchEvent(new Event('visibilitychange'));
            window.dispatchEvent(new Event('focus'));
            fireEvent.focusIn(selected);
          });
          expect(selected).toHaveFocus();
        }
        expect(detailsOf(approved)?.open).toBe(true);
        expect(detailsOf(prior)?.open).toBe(true);
        expect(inboxReads).toBe(0);
        releaseCatalog();
        await waitFor(() => expect(inboxReads).toBeGreaterThan(0));
        const queue = within(screen.getByRole('region', { name: requests.sent }));
        expect(await queue.findByText(requests.checking)).toBeVisible();
        expect(selected).not.toBeInTheDocument();
        expect(gesture === 'Home then another control' ? refreshButton : document.body).toHaveFocus();
      } finally {
        releaseCatalog();
        releaseInbox();
      }
      await waitFor(() => expect(query.isFetching()).toBe(0));
      await waitFor(() => expect(detailsOf(approved)?.open).toBe(true));
      expect(detailsOf(prior)?.open).toBe(true);
      expect(detailsOf(closed)?.open).toBe(false);
      if (['none', 'Home then reselect', 'Space', 'Enter', 'Home then Space', 'Home then Enter', 'Home then refocus'].includes(gesture)) {
        expect(detailsOf(approved)?.querySelector('summary')).toHaveFocus();
      } else if (gesture === 'Home then prior summary') {
        expect(detailsOf(prior)?.querySelector('summary')).toHaveFocus();
      } else {
        expect(gesture === 'Home then another control' ? refreshButton : document.body).toHaveFocus();
      }
    },
  );

  it('discards previous choices after a registration change', async () => {
    const { query, approved, prior, closed } = await openHistory();
    await refreshHistory(query, () => inbox([approved, prior, closed], true));
    expect(await screen.findByText(requests.registrationChanged)).toBeVisible();
    expect(detailsOf(approved)?.open).toBe(false);
    expect(detailsOf(prior)?.open).toBe(false);
    expect(document.activeElement?.closest('details')).toBeNull();
    await refreshHistory(query, () => inbox([approved, prior, closed]));
    await waitFor(() => expect(detailsOf(prior)?.open).toBe(false));
    expect(detailsOf(approved)?.open).toBe(false);
    expect(document.activeElement?.closest('details')).toBeNull();
  });

  it('discards previous choices after an inbox error instead of restoring them on recovery', async () => {
    const { query, approved, prior, closed } = await openHistory();
    await refreshHistory(query, () => new HttpResponse(null, { status: 503 }));
    const queue = within(screen.getByRole('region', { name: requests.sent }));
    expect(await queue.findByText(requests.loadFailed)).toBeVisible();
    expect(detailsOf(approved)).toBeNull();
    expect(detailsOf(prior)).toBeNull();
    await refreshHistory(query, () => inbox([approved, prior, closed]));
    await waitFor(() => expect(detailsOf(prior)?.open).toBe(false));
    expect(detailsOf(approved)?.open).toBe(false);
    expect(document.activeElement?.closest('details')).toBeNull();
  });

  it('does not restore an approval that expired while the list was being checked', async () => {
    const { query, approved, prior, closed } = await openHistory();
    detailsOf(approved)!.querySelector('summary')!.focus();
    const clock = vi.spyOn(Date, 'now');
    await refreshHistory(query, () => inbox([approved, prior, closed]), () => {
      clock.mockReturnValue(Date.parse(approved.expiresAt) + 1);
    });
    await waitFor(() => expect(detailsOf(prior)?.open).toBe(true));
    expect(detailsOf(approved)?.open).toBe(false);
    expect(detailsOf(approved)?.querySelector('summary')).toHaveTextContent(requests.expired);
    expect(document.activeElement?.closest('details')).toBeNull();
  });

  it('discards previous choices when a held refresh loses its connection', async () => {
    const { query, approved, prior, closed } = await openHistory();
    try {
      await refreshHistory(query, () => inbox([approved, prior, closed]), () => {
        act(() => onlineManager.setOnline(false));
      });
      const queue = within(screen.getByRole('region', { name: requests.sent }));
      expect(await queue.findByText(requests.offline)).toBeVisible();
      expect(detailsOf(prior)).toBeNull();
    } finally {
      act(() => onlineManager.setOnline(true));
    }
    await waitFor(() => expect(detailsOf(prior)?.open).toBe(false));
    expect(detailsOf(approved)?.open).toBe(false);
    expect(document.activeElement?.closest('details')).toBeNull();
  });

  it('does not restore previous disclosures for a different authenticated account', async () => {
    const { query, approved, prior, closed } = await openHistory();
    // Even when another account returns colliding request references, its rows
    // must start closed and cannot inherit the prior account's keyboard focus.
    const otherRows = [approved, prior, closed].map(row => ({
      ...row, employeeId: owner, ownerId: employee, clientName: 'Another Release Console',
    }));
    server.use(
      http.get('/api/auth/me', () => HttpResponse.json({
        userId: owner, displayName: 'Another Employee', primaryEmail: 'other@example.test', providers: [], pendingEmailChange: null,
      })),
      http.get('/api/catalog', () => HttpResponse.json({ ...catalog, accountId: owner })),
      http.get(listingPath, () => HttpResponse.json({ ...listing, accountId: owner })),
      http.get(requestsPath, () => HttpResponse.json({ accountId: owner, sent: otherRows, received: [] })),
    );
    await act(async () => { await query.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
    await waitFor(() => expect(detailsOf(prior)?.querySelector('summary')).toHaveTextContent('Another Release Console'));
    expect(detailsOf(approved)?.open).toBe(false);
    expect(detailsOf(prior)?.open).toBe(false);
    expect(document.activeElement?.closest('details')).toBeNull();
  });
});

describe('Returning to service instructions from an own approved request', () => {
  const continueAction = 'How to continue';
  const failureNotice = requests.instructionsUnavailable;

  async function expectInstructionsWarning() {
    const warning = await screen.findByText(failureNotice);
    expect(warning).toBeVisible();
    // A listing failure normally focuses the service heading on the next frame.
    // A failed request shortcut needs to keep the explanation in focus instead.
    await settleFocusFrame();
    expect(warning).toHaveFocus();
  }

  async function openSentRequest(user: ReturnType<typeof userEvent.setup>, row: ServiceRequestDto, language: keyof typeof serviceRequestMessages = 'en') {
    const queue = await screen.findByRole('region', { name: serviceRequestMessages[language].sent });
    const details = await waitFor(() => {
      const matching = queue.querySelector<HTMLDetailsElement>(`details[data-request-id="${row.id}"]`);
      expect(matching).not.toBeNull();
      return matching!;
    });
    if (!details.open) await user.click(details.querySelector('summary')!);
    return within(details);
  }

  describe('View service from a confirmed request (#246)', () => {
    const viewService = { en: 'View service', ru: 'К сервису', es: 'Ver servicio' } as const;

    it.each((['en', 'ru', 'es'] as const).flatMap(language => [false, true].flatMap(mobile =>
      [false, true].map(afterDeadline => ({ language, mobile, afterDeadline })))))(
      'returns to the matching confirmed request despite repeated names and a filter ($language, mobile=$mobile, afterDeadline=$afterDeadline)',
      async ({ language, mobile, afterDeadline }) => {
        setLanguage(language);
        const messages = catalogMessages[language];
        const requestText = serviceRequestMessages[language];
        const target = request('approved', {
          confirmation: 'confirmed', callbackNumber: 2, offlineAccess: true,
          ...(afterDeadline && { accessUntilRevoked: true, expiresAt: new Date(Date.now() - 86_400_000).toISOString() }),
        });
        const sameService = request('approved', {
          id: '44b00000-1111-4111-a111-111111111111', confirmation: 'confirmed',
          clientId: 'unrelated-registration',
        });
        const anotherPublication = '33110001-1111-4111-a111-111111111111';
        const anotherEndpoint = 'https://unrelated.example.test/mcp';
        const anotherService = request('approved', {
          id: '44c00000-1111-4111-a111-111111111111', confirmation: 'confirmed',
          publicationId: anotherPublication, resource: anotherEndpoint,
        });
        server.use(
          http.get('/api/catalog', () => HttpResponse.json({
            ...catalog, shared: { status: 'ready', services: [{ ...summary, id: anotherPublication }, summary] },
          })),
          http.get(`/api/organization-sharing/services/${anotherPublication}/listing`, () =>
            HttpResponse.json({ ...listing, id: anotherPublication, requestEndpoint: anotherEndpoint })),
          http.get(requestsPath, () => inbox([anotherService, sameService, target])),
        );
        const network = vi.fn();
        server.events.on('request:start', ({ request }) => network(request.method, new URL(request.url).pathname));
        const { user, history } = renderCatalog(mobile);
        await user.type(await screen.findByRole('searchbox', { name: messages.search }), 'Unrelated search');
        expect(await screen.findByText(messages.noMatches)).toBeVisible();
        const row = await openSentRequest(user, target, language);
        expect(row.queryByRole('button', { name: requestText.continueInstructions })).toBeNull();
        expect(row.getByRole('button', { name: requestText.withdraw })).toBeEnabled();
        const action = row.getByRole('button', { name: viewService[language] });
        const clipboard = vi.spyOn(navigator.clipboard, 'writeText');
        network.mockClear();
        action.focus();
        await user.keyboard('{Enter}');

        const inspector = within(await screen.findByRole('region', { name: messages.listingRequests }));
        const exactRequest = within(inspector.getByTitle(target.id).closest('li')!);
        const back = exactRequest.getByRole('button', { name: messages.viewListingRequest });
        await waitFor(() => expect(back).toHaveFocus());
        expect(exactRequest.getByTitle(target.clientId)).toBeVisible();
        expect(exactRequest.getByText(messages.confirmedAppCheck)).toBeVisible();
        expect(exactRequest.getByText(messages.confirmedAppRead)).toBeVisible();
        expect(exactRequest.getByText(messages.confirmedAppRecovery)).toBeVisible();
        for (const text of [messages.confirmedAppCheck, messages.confirmedAppRead, messages.confirmedAppRecovery]) {
          expect(back).toHaveAccessibleDescription(expect.stringContaining(text));
        }
        expect(inspector.queryByTitle(sameService.id)).toBeNull();
        expect(inspector.queryByTitle(anotherService.id)).toBeNull();
        expect(inspector.queryByRole('button', { name: messages.confirmedGuideTitle })).toBeNull();
        expect(inspector.queryByRole('button', { name: messages.resumeGuideTitle })).toBeNull();
        expect(inspector.queryByRole('button', { name: messages.requestGuideCopyAddress })).toBeNull();
        expect(inspector.queryByText(endpoint)).toBeNull();
        expect(network.mock.calls).toEqual(expect.arrayContaining([
          ['GET', '/api/auth/me'], ['GET', '/api/catalog'], ['GET', listingPath], ['GET', requestsPath],
        ]));
        expect(network.mock.calls).not.toContainEqual(['GET', `/api/organization-sharing/services/${anotherPublication}/listing`]);
        await user.keyboard('{Enter}');
        const disclosure = document.querySelector<HTMLDetailsElement>(`details[data-request-id="${target.id}"]`)!;
        expect(disclosure.open).toBe(true);
        expect(disclosure.querySelector('summary')).toHaveFocus();
        expect(disclosure).toHaveTextContent('offline_access');
        expect(clipboard).not.toHaveBeenCalled();
        expect(network.mock.calls.every(([method]) => method === 'GET')).toBe(true);
        expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
        expect(history.location.href).toBe('/app/catalog');
      },
    );

    it.each(['confirmed', 'withdrawn'] as const)('rechecks the exact new request after reviewing the same app’s withdrawal (%s)', async status => {
      const original = request('approved', { submittedAt: new Date(Date.now() - 120_000).toISOString() });
      const withdrawn: ServiceRequestDto = {
        ...original, status: 'withdrawn', confirmation: null, withdrawalCheck: 'completed',
        version: '55b00000-1111-4111-a111-111111111111',
      };
      const replacement = request('approved', {
        id: '44b00000-1111-4111-a111-111111111111', version: '55c00000-1111-4111-a111-111111111111',
        confirmation: 'confirmed',
      });
      const namesake = request('approved', {
        id: '44c00000-1111-4111-a111-111111111111', version: '55d00000-1111-4111-a111-111111111111',
        confirmation: 'confirmed', clientId: 'another-registration',
      });
      let rows = [original, namesake];
      let lastRead: ServiceRequestDto[] = [];
      server.use(http.get(requestsPath, () => {
        lastRead = rows;
        return inbox(rows);
      }));
      const writes = vi.fn();
      server.events.on('request:start', ({ request }) => { if (request.method !== 'GET') writes(request.method); });
      const { user } = await openApprovedInstructions(original, false);
      const refresh = () => user.click(within(screen.getByRole('region', { name: requests.sent }))
        .getByRole('button', { name: requests.refresh }));

      const reviewWithdrawal = async (row: ServiceRequestDto) => {
        const review = await screen.findByRole('button', { name: t.reviewServiceRequests });
        const inspector = within(screen.getByRole('region', { name: t.listingRequests }));
        expect(inspector.getByText(t.requestStatusChanged)).toBeVisible();
        expect(inspector.queryByRole('listitem')).toBeNull();
        expect(inspector.queryByText(t.confirmedAppRead)).toBeNull();
        expect(inspector.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
        await user.click(review);
        expect(within((await inspector.findByTitle(row.id)).closest('li')!).getByText(requests.withdrawn)).toBeVisible();
        expect(inspector.queryByText(t.confirmedAppRead)).toBeNull();
        expect(inspector.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
      };
      const checkHistory = async (row: ServiceRequestDto) => {
        const prior = await openSentRequest(user, row);
        expect(prior.getByText(requests.withdrawalCompleted)).toBeVisible();
        expect(prior.queryByRole('button', { name: viewService.en })).toBeNull();
        expect(prior.queryByRole('button', { name: requests.continueInstructions })).toBeNull();
        expect(prior.queryByRole('button', { name: requests.withdraw })).toBeNull();
      };

      rows = [namesake, withdrawn];
      await refresh();
      await reviewWithdrawal(withdrawn);
      rows = [withdrawn, replacement, namesake];
      await refresh();
      const history = within(screen.getByRole('region', { name: t.listingRequests }));
      await history.findByTitle(replacement.id);
      expect(history.queryByText(t.confirmedAppRead)).toBeNull();
      const latest = await openSentRequest(user, replacement);

      // Change the inbox only once the new service lookup starts.
      const checked: ServiceRequestDto = status === 'confirmed' ? replacement : {
        ...replacement, status: 'withdrawn', confirmation: null, withdrawalCheck: 'completed',
        version: '55e00000-1111-4111-a111-111111111111',
      };
      const refreshed = [namesake, withdrawn, checked];
      server.use(http.get(listingPath, () => {
        rows = refreshed;
        return HttpResponse.json(listing);
      }, { once: true }));
      await user.click(latest.getByRole('button', { name: viewService.en }));
      if (status === 'confirmed') {
        await screen.findByText(t.confirmedAppRead);
        const inspector = within(screen.getByRole('region', { name: t.listingRequests }));
        const exact = within(inspector.getByTitle(replacement.id).closest('li')!);
        await waitFor(() => expect(exact.getByRole('button', { name: t.viewListingRequest })).toHaveFocus());
        expect(exact.getByText(t.confirmedAppRead)).toBeVisible();
        expect(inspector.queryByTitle(withdrawn.id)).toBeNull();
        expect(inspector.queryByTitle(namesake.id)).toBeNull();
        await user.keyboard('{Enter}');
        const current = document.querySelector<HTMLDetailsElement>(`details[data-request-id="${replacement.id}"]`)!;
        expect(current.open).toBe(true);
        expect(current.querySelector('summary')).toHaveFocus();
      } else {
        await reviewWithdrawal(checked);
        await checkHistory(checked);
      }
      // In both cases the service lookup must be followed by a fresh inbox read.
      expect(lastRead).toBe(refreshed);
      await checkHistory(withdrawn);
      const other = await openSentRequest(user, namesake);
      expect(other.getByRole('button', { name: viewService.en })).toBeEnabled();
      expect(writes).not.toHaveBeenCalled();
    });

    it('does not reopen an expired request between a clock tick and a return click', async () => {
      const start = Date.now();
      const clock = vi.spyOn(Date, 'now').mockReturnValue(start);
      const target = request('approved', { confirmation: 'confirmed', expiresAt: new Date(start + 60_000).toISOString() });
      server.use(http.get(requestsPath, () => inbox([target])));
      const { user } = renderCatalog();
      const row = await openSentRequest(user, target);
      await user.click(row.getByRole('button', { name: viewService.en }));
      const back = await screen.findByRole('button', { name: t.viewListingRequest });
      await waitFor(() => expect(back).toHaveFocus());
      const disclosure = document.querySelector<HTMLDetailsElement>(`details[data-request-id="${target.id}"]`)!;
      expect(disclosure.open).toBe(false);
      act(() => {
        clock.mockReturnValue(start + 60_000);
        back.click();
      });
      expect(disclosure.open).toBe(false);
      expect(disclosure.querySelector('summary')).not.toHaveFocus();
    });

    it('does not reopen a confirmed request after explicit withdrawal and stale reads', async () => {
      const target = request('approved', { confirmation: 'confirmed' });
      const withdraw = vi.fn(() => new HttpResponse(null, { status: 204 }));
      server.use(
        http.get(requestsPath, () => inbox([target])),
        http.post(`${requestsPath}/${target.id}/withdraw`, withdraw),
      );
      const { user } = renderCatalog();
      const row = await openSentRequest(user, target);
      await user.click(row.getByRole('button', { name: viewService.en }));
      const back = await screen.findByRole('button', { name: t.viewListingRequest });
      await waitFor(() => expect(back).toHaveFocus());
      const queue = await withdrawFromInstructions(user, target);
      expect(await queue.findByText(requests.requestWithdrawn)).toBeVisible();
      expect(await screen.findByText(failureNotice)).toBeVisible();
      const again = await openSentRequest(user, target);
      expect(again.queryByRole('button', { name: viewService.en })).toBeNull();
      expect(again.queryByRole('button', { name: requests.withdraw })).toBeNull();
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
      expect(withdraw).toHaveBeenCalledTimes(1);
    });

    it('withholds the shortcut when the account registration cannot be verified', async () => {
      const target = request('approved', { confirmation: 'confirmed' });
      server.use(http.get(requestsPath, () => inbox([target], true)));
      const { user } = renderCatalog();
      const row = await openSentRequest(user, target);
      expect(row.queryByRole('button', { name: viewService.en })).toBeNull();
    });

    it('drops a confirmed shortcut when the row changes during a delayed listing read', async () => {
      const target = request('approved', { confirmation: 'confirmed' });
      let current = target;
      let release!: () => void;
      let begin!: () => void;
      const pending = new Promise<void>(resolve => { release = resolve; });
      const started = new Promise<void>(resolve => { begin = resolve; });
      server.use(
        http.get(requestsPath, () => inbox([current])),
        http.get(listingPath, async () => {
          begin();
          await pending;
          return HttpResponse.json(listing);
        }),
      );
      const { user } = renderCatalog();
      const row = await openSentRequest(user, target);
      try {
        await user.click(row.getByRole('button', { name: viewService.en }));
        await started;
        current = { ...target, confirmation: 'returnToApp', version: '55c00000-1111-4111-a111-111111111111' };
      } finally {
        release();
      }
      await expectInstructionsWarning();
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      expect(screen.queryByText(t.confirmedAppRecovery)).toBeNull();
    });

    it.each(['version', 'decision', 'confirmation', 'deadline', 'expired', 'registration', 'revision', 'endpoint', 'account'] as const)(
      'rejects changed %s without opening another approval or a new guide', async change => {
        const target = request('approved', { confirmation: 'confirmed' });
        const unrelated = request('approved', { id: '44b00000-1111-4111-a111-111111111111' });
        let changed = false;
        server.use(
          http.get('/api/auth/me', () => HttpResponse.json({
            userId: changed && change === 'account' ? owner : employee,
            displayName: 'Synthetic Employee', primaryEmail: 'employee@example.test', providers: [], pendingEmailChange: null,
          })),
          http.get(listingPath, () => HttpResponse.json(changed && change === 'revision'
            ? { ...listing, revision: publicationId }
            : changed && change === 'endpoint' ? { ...listing, requestEndpoint: 'https://other.example.test/mcp' } : listing)),
          http.get(requestsPath, () => {
            if (!changed) return inbox([target, unrelated]);
            if (change === 'account') return HttpResponse.json({ accountId: owner, sent: [], received: [] });
            if (change === 'version') return inbox([{ ...target, version: unrelated.id }, unrelated]);
            if (change === 'decision') return inbox([{ ...target, status: 'withdrawn', confirmation: null }, unrelated]);
            if (change === 'confirmation') return inbox([{ ...target, confirmation: 'returnToApp' }, unrelated]);
            if (change === 'deadline') return inbox([{ ...target, expiresAt: new Date(Date.parse(target.expiresAt) + 60_000).toISOString() }, unrelated]);
            if (change === 'expired') return inbox([{ ...target, expiresAt: new Date(Date.now() - 1).toISOString() }, unrelated]);
            return inbox([target, unrelated], change === 'registration');
          }),
        );
        const { user } = renderCatalog();
        const row = await openSentRequest(user, target);
        changed = true;
        await user.click(row.getByRole('button', { name: viewService.en }));
        await expectInstructionsWarning();
        expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
        expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
        expect(screen.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
      },
    );
  });

  it.each([false, true])('focuses the exact request in the exact shared service despite a search (mobile=%s)', async mobile => {
    const otherPublication = '33110001-1111-4111-a111-111111111111';
    const otherListing = { ...listing, id: otherPublication, requestEndpoint: 'https://unrelated.example.test/mcp' };
    const otherServiceRequest = request('approved', {
      id: '44c00000-1111-4111-a111-111111111111', publicationId: otherPublication, resource: otherListing.requestEndpoint,
    });
    const first = request('approved');
    const target = request('approved', {
      id: '44b00000-1111-4111-a111-111111111111', clientId: 'other-release-console', callbackNumber: 2, offlineAccess: true,
    });
    server.use(
      http.get('/api/catalog', () => HttpResponse.json({
        ...catalog,
        owned: { ...catalog.owned, services: [{ id: 'personal-service', name: summary.name, mode: 'http', action: 'setup' }] },
        shared: { status: 'ready', services: [{ ...summary, id: otherPublication }, summary] },
      })),
      http.get(`/api/organization-sharing/services/${otherPublication}/listing`, () => HttpResponse.json(otherListing)),
      http.get(requestsPath, () => inbox([otherServiceRequest, first, target])),
    );
    const network = vi.fn();
    server.events.on('request:start', ({ request }) => network(request.method, new URL(request.url).pathname));
    const { user, history } = renderCatalog(mobile);
    const search = await screen.findByRole('searchbox', { name: t.search });
    await user.type(search, 'Unrelated search');
    expect(await screen.findByText(t.noMatches)).toBeVisible();
    const row = await openSentRequest(user, target);
    const action = row.getByRole('button', { name: continueAction });
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    network.mockClear();
    action.focus();
    await user.keyboard('{Enter}');

    const inspector = within(await screen.findByRole('region', { name: t.listingRequests }));
    const guides = await inspector.findAllByRole('button', { name: t.resumeGuideTitle });
    const guide = guides.find(button => button.getAttribute('aria-describedby')?.split(' ')
      .some(id => document.getElementById(id)?.querySelector(`code[title="${target.id}"]`)))!;
    expect(guide).toBeDefined();
    expect(guide).toHaveAttribute('aria-expanded', 'false');
    await waitFor(() => expect(guide).toHaveFocus());
    expect(within(guide.closest('li')!).getByTitle(target.clientId)).toBeVisible();
    expect(inspector.queryByText(endpoint)).toBeNull();
    expect(inspector.queryByText(otherListing.requestEndpoint)).toBeNull();
    expect(write).not.toHaveBeenCalled();
    expect(network.mock.calls).toEqual(expect.arrayContaining([
      ['GET', '/api/auth/me'], ['GET', '/api/catalog'], ['GET', listingPath], ['GET', requestsPath],
    ]));
    expect(network.mock.calls).not.toContainEqual(['GET', `/api/organization-sharing/services/${otherPublication}/listing`]);
    await user.keyboard('{Enter}');
    const focusedRow = within(guide.closest('li')!);
    expect(focusedRow.getByText(endpoint)).toBeVisible();
    expect(write).not.toHaveBeenCalled();
    await user.click(focusedRow.getByRole('button', { name: t.requestGuideCopyAddress }));
    expect(write).toHaveBeenCalledExactlyOnceWith(endpoint);
    await user.click(focusedRow.getByRole('button', { name: t.viewListingRequest }));
    const expanded = document.querySelector<HTMLDetailsElement>(`details[data-request-id="${target.id}"]`)!;
    expect(expanded.open).toBe(true);
    expect(expanded.querySelector('summary')).toHaveFocus();
    expect(expanded).toHaveTextContent('offline_access');
    expect(network.mock.calls.every(([method]) => method === 'GET')).toBe(true);
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
    expect(history.location.href).toBe('/app/catalog');
  });

  it('offers instructions only for the current approval awaiting app confirmation', async () => {
    const eligible = request('approved');
    const histories: Partial<ServiceRequestDto>[] = [
      { status: 'pending' }, { status: 'withdrawn' }, { status: 'denied' },
      { expiresAt: new Date(Date.now() - 60_000).toISOString() },
      { confirmation: 'confirmed' }, { confirmation: 'otherConfirmed' }, { confirmation: 'unavailable' },
    ];
    const rows = histories.map((fields, index) => request('approved', {
      id: `44a00000-1111-4111-a111-11111111111${index + 2}`, ...fields,
    }));
    server.use(http.get(requestsPath, () => inbox([eligible, ...rows])));
    const { user } = renderCatalog();
    const open = await openSentRequest(user, eligible);
    expect(open.getByRole('button', { name: continueAction })).toBeEnabled();
    expect(open.getByRole('button', { name: requests.withdraw })).toBeEnabled();
    for (const historical of rows) {
      const row = await openSentRequest(user, historical);
      expect(row.queryByRole('button', { name: continueAction })).toBeNull();
      if (historical.confirmation === 'confirmed') {
        expect(row.getByRole('button', { name: 'View service' })).toBeEnabled();
      } else {
        expect(row.queryByRole('button', { name: 'View service' })).toBeNull();
      }
    }
    expect(open.queryByRole('button', { name: 'View service' })).toBeNull();
  });

  it.each(['new version', 'another approval', 'registration changed', 'expired', 'changed app'] as const)(
    'refuses stale navigation when the inbox changes during the listing read (%s)', async change => {
      const now = Date.now();
      const clock = vi.spyOn(Date, 'now').mockReturnValue(now);
      const target = request('approved', { expiresAt: new Date(now + 60_000).toISOString() });
      const newer = request('approved', { id: '44b00000-1111-4111-a111-111111111111' });
      const nextVersion = '55b00000-1111-4111-a111-111111111111';
      let latestRows = [target];
      let registrationChanged = false;
      let release!: () => void;
      let begin!: () => void;
      const pending = new Promise<void>(resolve => { release = resolve; });
      const started = new Promise<void>(resolve => { begin = resolve; });
      server.use(http.get(requestsPath, () => inbox(latestRows, registrationChanged)),
        http.get(listingPath, async () => {
          begin();
          await pending;
          return HttpResponse.json(listing);
        }));
      const network = vi.fn();
      server.events.on('request:start', ({ request }) => network(request.method));
      const { user } = renderCatalog();
      try {
        const row = await openSentRequest(user, target);
        await user.click(row.getByRole('button', { name: continueAction }));
        await started;
        expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
        if (change === 'new version') latestRows = [{ ...target, version: nextVersion }];
        if (change === 'another approval') latestRows = [{ ...target, status: 'withdrawn', version: nextVersion }, newer];
        if (change === 'registration changed') registrationChanged = true;
        if (change === 'expired') clock.mockReturnValue(now + 61_000);
        if (change === 'changed app') latestRows = [{ ...target, clientId: 'replacement-registration' }];
      } finally {
        release();
      }
      await expectInstructionsWarning();
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
      expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
      expect(screen.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
      expect(network.mock.calls.every(([method]) => method === 'GET')).toBe(true);
      expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
    },
  );

  it.each(['missing', 'ambiguous', 'changed revision', 'temporary failure'] as const)(
    'requires a new successful check after a %s publication', async change => {
      const target = request('approved');
      let changed = false;
      server.use(
        http.get(requestsPath, () => inbox([target])),
        http.get('/api/catalog', () => {
          if (changed && change === 'missing') return HttpResponse.json({
            ...catalog, shared: { status: 'ready', services: [] },
            owned: { ...catalog.owned, services: [{ id: 'personal-service', name: summary.name, mode: 'http', action: 'setup' }] },
          });
          if (changed && change === 'ambiguous') return HttpResponse.json({
            ...catalog, shared: { status: 'ready', services: [summary, { ...summary, id: publicationId.toUpperCase() }] },
          });
          return HttpResponse.json(catalog);
        }),
        http.get(listingPath, () => changed && change === 'temporary failure' ? new HttpResponse(null, { status: 503 })
          : HttpResponse.json(changed && change === 'changed revision' ? { ...listing, revision: publicationId } : listing)),
      );
      const { user } = renderCatalog();
      const row = await openSentRequest(user, target);
      changed = true;
      await user.click(row.getByRole('button', { name: continueAction }));
      await expectInstructionsWarning();
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      expect(screen.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
      expect(screen.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
      changed = false;
      // Try the exact same approval again once the publication can be verified.
      if (change === 'temporary failure') {
        await user.click(screen.getByRole('button', { name: t.listingRetry }));
      } else {
        const retry = await openSentRequest(user, target);
        await user.click(retry.getByRole('button', { name: continueAction }));
      }
      const guide = await screen.findByRole('button', { name: t.resumeGuideTitle });
      await waitFor(() => expect(guide).toHaveFocus());
      expect(guide).toHaveAttribute('aria-expanded', 'false');
      expect(screen.queryByText(failureNotice)).toBeNull();
    },
  );

  it('withholds instructions and asks for sign-in when permission to read the publication changes', async () => {
    const target = request('approved');
    server.use(http.get(requestsPath, () => inbox([target])),
      http.get(listingPath, () => new HttpResponse(null, { status: 403 })));
    const { user } = renderCatalog();
    const row = await openSentRequest(user, target);
    await user.click(row.getByRole('button', { name: continueAction }));
    expect(await screen.findByText(failureNotice)).toBeVisible();
    expect(await screen.findByRole('link', { name: t.continueSso })).toBeVisible();
    expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(screen.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
  });

  it('never carries an approval into a different employee account', async () => {
    const target = request('approved');
    let accountId = employee;
    server.use(
      http.get('/api/auth/me', () => HttpResponse.json({
        userId: accountId, displayName: 'Synthetic Employee', primaryEmail: 'employee@example.test',
        providers: [], pendingEmailChange: null,
      })),
      http.get('/api/catalog', () => HttpResponse.json({ ...catalog, accountId })),
      http.get(requestsPath, () => accountId === employee ? inbox([target])
        : HttpResponse.json({ accountId, sent: [], received: [] })),
    );
    const listingReads = vi.fn();
    server.use(http.get(listingPath, () => { listingReads(); return HttpResponse.json({ ...listing, accountId }); }));
    const { user } = renderCatalog();
    const row = await openSentRequest(user, target);
    accountId = owner;
    await user.click(row.getByRole('button', { name: continueAction }));
    expect(await screen.findByText(requests.empty)).toBeVisible();
    expect(await screen.findByText(failureNotice)).toBeVisible();
    expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(screen.queryByRole('button', { name: continueAction })).toBeNull();
    expect(listingReads).not.toHaveBeenCalled();
  });

  it.each([true, false])('ignores a superseded listing read even if it returns %s', async success => {
    const target = request('approved');
    const another = { ...summary, id: '33110001-1111-4111-a111-111111111111', name: 'Different runbook' };
    let release!: () => void;
    let begin!: () => void;
    let finish!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    const started = new Promise<void>(resolve => { begin = resolve; });
    const finished = new Promise<void>(resolve => { finish = resolve; });
    server.use(
      http.get('/api/catalog', () => HttpResponse.json({ ...catalog, shared: { status: 'ready', services: [summary, another] } })),
      http.get(requestsPath, () => inbox([target])),
      http.get(listingPath, async () => {
        begin();
        await pending;
        finish();
        return success ? HttpResponse.json(listing) : new HttpResponse(null, { status: 503 });
      }),
      http.get(`/api/organization-sharing/services/${another.id}/listing`, () => HttpResponse.json({
        ...listing, ...another,
      })),
    );
    const { user } = renderCatalog();
    try {
      const row = await openSentRequest(user, target);
      await user.click(row.getByRole('button', { name: continueAction }));
      await started;
      const shared = await screen.findByRole('region', { name: t.shared });
      await user.click(within(shared).getByRole('button', { name: /Different runbook/ }));
      const guide = await screen.findByRole('button', { name: t.requestGuideTitle });
      await user.click(guide);
      expect(screen.getByRole('heading', { name: another.name })).toBeVisible();
      expect(within(screen.getByRole('region', { name: t.listingRequests })).getByText(endpoint)).toBeVisible();
      await act(async () => {
        release();
        await finished;
        await new Promise<void>(resolve => window.requestAnimationFrame(() => resolve()));
      });
      expect(guide).toHaveAttribute('aria-expanded', 'true');
      expect(screen.getByRole('heading', { name: another.name })).toBeVisible();
      expect(within(screen.getByRole('region', { name: t.listingRequests })).getByText(endpoint)).toBeVisible();
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      expect(screen.queryByText(failureNotice)).toBeNull();
      expect(screen.queryByRole('button', { name: t.listingRetry })).toBeNull();
    } finally {
      release();
    }
  });

  it('discards an in-flight navigation on disconnect and waits for a deliberate retry', async () => {
    const target = request('approved');
    let release!: () => void;
    let begin!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    const started = new Promise<void>(resolve => { begin = resolve; });
    server.use(http.get(requestsPath, () => inbox([target])), http.get(listingPath, async () => {
      begin();
      await pending;
      return HttpResponse.json(listing);
    }));
    const { user } = renderCatalog();
    try {
      const row = await openSentRequest(user, target);
      await user.click(row.getByRole('button', { name: continueAction }));
      await started;
      act(() => onlineManager.setOnline(false));
      expect(await screen.findByText(failureNotice)).toBeVisible();
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      release();
      act(() => onlineManager.setOnline(true));
      const retry = await openSentRequest(user, target);
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      await user.click(retry.getByRole('button', { name: continueAction }));
      const guide = await screen.findByRole('button', { name: t.resumeGuideTitle });
      await waitFor(() => expect(guide).toHaveFocus());
      expect(guide).toHaveAttribute('aria-expanded', 'false');
    } finally {
      release();
      act(() => onlineManager.setOnline(true));
    }
  });

  it('withholds an old selected approval after an independent inbox refresh reveals a competing decision', async () => {
    const target = request('approved');
    const newer = request('approved', { id: '44b00000-1111-4111-a111-111111111111' });
    let rows = [target];
    server.use(http.get(requestsPath, () => inbox(rows)));
    const { user, query } = renderCatalog();
    const row = await openSentRequest(user, target);
    await user.click(row.getByRole('button', { name: continueAction }));
    const guide = await screen.findByRole('button', { name: t.resumeGuideTitle });
    await waitFor(() => expect(guide).toHaveFocus());
    await user.keyboard('{Enter}');
    expect(within(guide.closest('li')!).getByText(endpoint)).toBeVisible();
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    rows = [{ ...target, status: 'withdrawn' }, newer];
    await act(async () => { await query.invalidateQueries({ queryKey: ['member-service-requests', employee] }); });
    expect(await screen.findByText(failureNotice)).toBeVisible();
    expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(screen.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    expect(write).not.toHaveBeenCalled();
    const fresh = await openSentRequest(user, newer);
    await user.click(fresh.getByRole('button', { name: continueAction }));
    const newGuide = await screen.findByRole('button', { name: t.resumeGuideTitle });
    await waitFor(() => expect(newGuide).toHaveFocus());
    expect(newGuide).toHaveAttribute('aria-expanded', 'false');
    expect(within(newGuide.closest('li')!).getByTitle(newer.id)).toBeVisible();
  });

  async function openApprovedInstructions(target: ServiceRequestDto, mobile: boolean, language: keyof typeof catalogMessages = 'en') {
    const { user, history, query } = renderCatalog(mobile);
    const row = await openSentRequest(user, target, language);
    await user.click(row.getByRole('button', { name: serviceRequestMessages[language].continueInstructions }));
    const guide = await screen.findByRole('button', { name: catalogMessages[language].resumeGuideTitle });
    await waitFor(() => expect(guide).toHaveFocus());
    return { user, guide, history, query };
  }

  async function settleFocusFrame() {
    await act(async () => {
      await new Promise<void>(resolve => window.requestAnimationFrame(() => resolve()));
    });
  }

  async function withdrawFromInstructions(user: ReturnType<typeof userEvent.setup>, target: ServiceRequestDto,
    language: keyof typeof catalogMessages = 'en') {
    const messages = catalogMessages[language];
    const requestText = serviceRequestMessages[language];
    await user.click(screen.getByRole('button', { name: messages.viewListingRequest }));
    const queue = within(screen.getByRole('region', { name: requestText.sent }));
    const disclosure = document.querySelector<HTMLDetailsElement>(`details[data-request-id="${target.id}"]`)!;
    expect(disclosure.open).toBe(true);
    expect(disclosure.querySelector('summary')).toHaveFocus();
    const action = within(disclosure).getByRole('button', { name: requestText.withdraw });
    action.focus();
    await user.keyboard('{Enter}');
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: requestText.withdraw }));
    return queue;
  }

  it.each((['en', 'ru', 'es'] as const).flatMap(language => [false, true].map(mobile => ({ language, mobile }))))(
    'offers a fresh request after self-withdrawal via the shortcut ($language, mobile=$mobile)', async ({ language, mobile }) => {
      setLanguage(language);
      const messages = catalogMessages[language];
      const requestText = serviceRequestMessages[language];
      const approved = request('approved');
      let row = approved;
      let reads = 0;
      const withdraw = vi.fn(() => {
        row = { ...approved, status: 'withdrawn', confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
        return new HttpResponse(null, { status: 204 });
      });
      server.use(http.get(requestsPath, () => { reads++; return inbox([row]); }),
        http.post(`${requestsPath}/${approved.id}/withdraw`, withdraw));
      const network = vi.fn();
      server.events.on('request:start', ({ request }) => network(request.method, new URL(request.url).pathname));
      const { user } = await openApprovedInstructions(approved, mobile, language);
      await user.keyboard('{Enter}');
      const queue = await withdrawFromInstructions(user, approved, language);
      expect(await queue.findByText(requestText.requestWithdrawn)).toBeVisible();
      expect(await queue.findByText(requestText.withdrawn)).toBeVisible();
      const guide = await screen.findByRole('button', { name: messages.newRequestGuideTitle });
      expect(guide).toHaveAttribute('aria-expanded', 'false');
      const before = reads;
      const refresh = queue.getByRole('button', { name: requestText.refresh });
      refresh.focus();
      await user.keyboard('{Enter}');
      await waitFor(() => expect(reads).toBeGreaterThan(before));
      expect(await queue.findByText(requestText.withdrawn)).toBeVisible();
      expect(await screen.findByRole('button', { name: messages.newRequestGuideTitle })).toBeVisible();
      await settleFocusFrame();
      expect(refresh).toHaveFocus();
      expect(screen.queryByText(requestText.instructionsUnavailable)).toBeNull();
      expect(screen.queryByRole('button', { name: messages.resumeGuideTitle })).toBeNull();
      if (mobile) await user.keyboard('{Escape}');
      const shared = within(await screen.findByRole('region', { name: messages.shared }));
      await user.click(shared.getByRole('button', { name: /Runbooks/ }));
      const fresh = await screen.findByRole('button', { name: messages.newRequestGuideTitle });
      expect(fresh).toHaveAttribute('aria-expanded', 'false');
      expect(screen.queryByText(requestText.instructionsUnavailable)).toBeNull();
      expect(withdraw).toHaveBeenCalledTimes(1);
      expect(network.mock.calls.filter(([method]) => method !== 'GET')).toEqual([['POST', `${requestsPath}/${approved.id}/withdraw`]]);
    },
  );

  it.each(['failed POST', 'still approved', 'unchanged version', 'changed registration', 'changed identity', 'missing row', 'changed account'] as const)(
    'preserves unavailable instructions when withdrawal is unverified (%s)', async scenario => {
      const approved = request('approved');
      let posted = false;
      let reads = 0;
      const withdrawn = { ...approved, status: 'withdrawn' as const, confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
      const withdraw = vi.fn(() => {
        posted = true;
        return new HttpResponse(null, { status: scenario === 'failed POST' ? 500 : 204 });
      });
      server.use(http.get(requestsPath, () => {
        reads++;
        if (!posted || scenario === 'still approved') return inbox([approved]);
        if (scenario === 'missing row') return inbox([]);
        if (scenario === 'changed account') return HttpResponse.json({ accountId: owner, sent: [], received: [] });
        return inbox([{ ...withdrawn,
          version: scenario === 'unchanged version' ? approved.version : withdrawn.version,
          clientId: scenario === 'changed identity' ? 'changed-registration' : withdrawn.clientId,
        }], scenario === 'changed registration');
      }), http.post(`${requestsPath}/${approved.id}/withdraw`, withdraw));
      const { user } = await openApprovedInstructions(approved, false);
      const queue = await withdrawFromInstructions(user, approved);
      expect(await screen.findByText(failureNotice)).toBeVisible();
      expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      const before = reads;
      await user.click(queue.getByRole('button', { name: requests.refresh }));
      await waitFor(() => expect(reads).toBeGreaterThan(before));
      expect(await screen.findByText(failureNotice)).toBeVisible();
      expect(screen.queryByRole('button', { name: t.reviewServiceRequests })).toBeNull();
      expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
      expect(withdraw).toHaveBeenCalledTimes(1);
    },
  );

  it.each(['retry before reply', 'retry after reply', 'catalog sign-in required'] as const)(
    'keeps a local withdrawal separate from an external change across %s', async scenario => {
      const target = request('approved');
      let row = target;
      let interrupt = false;
      let release!: () => void;
      const pending = new Promise<void>(resolve => { release = resolve; });
      const withdraw = vi.fn(async () => {
        await pending;
        row = { ...target, status: 'withdrawn', confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
        return new HttpResponse(null, { status: 500 });
      });
      const signIn = scenario === 'catalog sign-in required';
      server.use(
        http.get(requestsPath, () => inbox([row])),
        http.get('/api/catalog', () => interrupt && signIn ? new HttpResponse(null, { status: 401 }) : HttpResponse.json(catalog)),
        http.get(listingPath, () => interrupt && !signIn ? new HttpResponse(null, { status: 503 }) : HttpResponse.json(listing)),
        http.post(`${requestsPath}/${target.id}/withdraw`, withdraw),
      );
      const { user, query } = await openApprovedInstructions(target, false);
      await withdrawFromInstructions(user, target);
      try {
        await waitFor(() => expect(withdraw).toHaveBeenCalledOnce());
        interrupt = true;
        act(() => { window.dispatchEvent(new Event('focus')); });
        if (signIn) {
          await screen.findByText(t.authRequired);
          expect(screen.queryByRole('region', { name: requests.sent })).toBeNull();
        } else {
          await screen.findByRole('button', { name: t.listingRetry });
        }
        interrupt = false;
        if (scenario === 'retry before reply') {
          await user.click(screen.getByRole('button', { name: t.listingRetry }));
          await screen.findByRole('heading', { name: listing.name });
        }
        release();
        if (signIn) {
          await waitFor(() => expect(query.getQueryData(['employee-withdrawal', employee])).toEqual({ phase: 'writeFailed' }));
          await user.click(screen.getByRole('button', { name: t.refresh }));
        }
        const sent = within(await screen.findByRole('region', { name: requests.sent }));
        await sent.findByText(requests.writeFailed);
        await user.click(sent.getByRole('button', { name: requests.refresh }));
        await sent.findByText(requests.withdrawn);
        if (scenario === 'retry after reply') {
          await user.click(screen.getByRole('button', { name: t.listingRetry }));
          await screen.findByRole('heading', { name: listing.name });
        }
        const panel = within(await screen.findByRole('region', { name: t.listingRequests }));
        expect(await panel.findByText(failureNotice)).toBeVisible();
        expect(panel.queryByRole('button')).toBeNull();
        expect(withdraw).toHaveBeenCalledOnce();
      } finally {
        release();
      }
    },
  );

  it.each([
    { status: 'confirmed', reviewed: false, stale: 'returnToApp' },
    { status: 'confirmed', reviewed: true, stale: 'returnToApp' },
    { status: 'withdrawn', reviewed: false, stale: 'returnToApp' },
    { status: 'withdrawn', reviewed: true, stale: 'returnToApp' },
    { status: 'withdrawn', reviewed: false, stale: 'confirmed' },
    { status: 'withdrawn', reviewed: true, stale: 'confirmed' },
  ] as const)('keeps $stale closed after $status (reviewed=$reviewed)', async ({ status, reviewed, stale }) => {
    const target = request('approved');
    let row = target;
    server.use(http.get(requestsPath, () => inbox([row])));
    const { user, query } = await openApprovedInstructions(target, false);
    const refresh = () => act(async () => { await query.invalidateQueries({ queryKey: serviceRequestsKey(employee) }); });
    row = status === 'confirmed' ? { ...target, confirmation: 'confirmed' }
      : { ...target, status: 'withdrawn', confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
    await refresh();
    const review = await screen.findByRole('button', { name: t.reviewServiceRequests });
    if (reviewed) {
      await user.click(review);
      expect(screen.getByRole('heading', { name: t.listingRequests })).toHaveFocus();
    }
    row = { ...target, confirmation: stale };
    await refresh();
    const panel = within(await screen.findByRole('region', { name: t.listingRequests }));
    expect(await panel.findByText(failureNotice)).toBeVisible();
    expect(panel.queryByRole('button')).toBeNull();
  });

  it('keeps a failed withdrawal with its request when a newer row arrives first', async () => {
    const target = request('approved');
    const newer = request('pending', { id: '44c00000-1111-4111-a111-111111111111' });
    let rows = [target];
    const withdraw = vi.fn(() => new HttpResponse(null, { status: 500 }));
    server.use(http.get(requestsPath, () => inbox(rows)), http.post(`${requestsPath}/${target.id}/withdraw`, withdraw));
    const { user } = await openApprovedInstructions(target, false);
    const queue = await withdrawFromInstructions(user, target);
    await queue.findByText(requests.writeFailed);
    rows = [newer, target];
    await user.click(queue.getByRole('button', { name: requests.refresh }));
    const disclosure = await openSentRequest(user, target);
    rows = [newer, { ...target, status: 'withdrawn', confirmation: null, version: '55b00000-1111-4111-a111-111111111111' }];
    await user.click(disclosure.getByRole('button', { name: continueAction }));
    await queue.findByText(requests.withdrawn);
    const panel = within(await screen.findByRole('region', { name: t.listingRequests }));
    expect(await panel.findByText(failureNotice)).toBeVisible();
    expect(panel.queryByRole('button')).toBeNull();
    expect(withdraw).toHaveBeenCalledOnce();
  });

  it.each(['expired', 'confirmed', 'withdrawn'] as const)('remembers %s from the sent inbox while the listing is unavailable', async change => {
    const start = Date.now();
    const clock = vi.spyOn(Date, 'now').mockReturnValue(start);
    const target = request('approved', { expiresAt: new Date(start + 60_000).toISOString() });
    let row = target;
    let failed = false;
    server.use(http.get(requestsPath, () => inbox([row])),
      http.get(listingPath, () => failed ? new HttpResponse(null, { status: 503 }) : HttpResponse.json(listing)));
    const { user } = await openApprovedInstructions(target, false);
    failed = true;
    clock.mockReturnValue(start + 30_000);
    act(() => { window.dispatchEvent(new Event('focus')); });
    await screen.findByRole('button', { name: t.listingRetry });
    clock.mockReturnValue(start + (change === 'expired' ? 61_000 : 35_000));
    row = change === 'confirmed' ? { ...target, confirmation: 'confirmed' } : {
      ...target, status: change, confirmation: null,
      version: change === 'withdrawn' ? '55b00000-1111-4111-a111-111111111111' : target.version,
    };
    const sent = within(screen.getByRole('region', { name: requests.sent }));
    await user.click(sent.getByRole('button', { name: requests.refresh }));
    await sent.findByText(change === 'confirmed' ? requests.confirmationRecorded : requests[change]);
    const retry = await screen.findByRole('button', { name: t.listingRetry });
    failed = false;
    if (change !== 'expired') row = target; // The next inbox read lags behind.
    await user.click(retry);
    const panel = within(await screen.findByRole('region', { name: t.listingRequests }));
    if (change === 'expired') {
      await user.click(await panel.findByRole('button', { name: t.reviewServiceRequests }));
      expect(panel.getByText(requests.expired)).toBeVisible();
    } else {
      expect(await panel.findByText(failureNotice)).toBeVisible();
      expect(panel.queryByRole('button')).toBeNull();
    }
  });

  it('rechecks an expired shortcut after a temporary listing error', async () => {
    const start = Date.now();
    const clock = vi.spyOn(Date, 'now').mockReturnValue(start);
    const target = request('approved', { expiresAt: new Date(start + 60_000).toISOString() });
    let row = target;
    let failed = false;
    const read = vi.fn(() => failed ? new HttpResponse(null, { status: 503 }) : HttpResponse.json(listing));
    server.use(http.get(requestsPath, () => inbox([row])), http.get(listingPath, read));
    const { user, query } = await openApprovedInstructions(target, false);
    row = { ...target, status: 'expired', confirmation: null };
    clock.mockReturnValue(start + 61_000);
    await act(async () => { await query.invalidateQueries({ queryKey: serviceRequestsKey(employee) }); });
    await screen.findByRole('button', { name: t.reviewServiceRequests });
    failed = true;
    act(() => { window.dispatchEvent(new Event('focus')); });
    const retry = await screen.findByRole('button', { name: t.listingRetry });
    const before = read.mock.calls.length;
    failed = false;
    await user.click(retry);
    await user.click(await screen.findByRole('button', { name: t.reviewServiceRequests }));
    expect(read.mock.calls.length).toBeGreaterThan(before);
    const panel = within(screen.getByRole('region', { name: t.listingRequests }));
    expect(panel.getByText(requests.expired)).toBeVisible();
    expect(panel.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(panel.getByRole('button', { name: t.newRequestGuideTitle })).toHaveAttribute('aria-expanded', 'false');
  });

  it('after POST 204 and a 503 on the detail read, retrying should show new guidance', async () => {
    const target = request('approved');
    let row = target;
    let shouldFail = false;
    const withdraw = vi.fn(() => {
      row = { ...target, status: 'withdrawn', confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
      shouldFail = true;
      return new HttpResponse(null, { status: 204 });
    });
    server.use(http.get(requestsPath, () => inbox([row])),
      http.get(listingPath, () => shouldFail ? new HttpResponse(null, { status: 503 }) : HttpResponse.json(listing)),
      http.post(`${requestsPath}/${target.id}/withdraw`, withdraw));
    const { user } = await openApprovedInstructions(target, false);
    const queue = await withdrawFromInstructions(user, target);
    expect(await queue.findByText(requests.withdrawn)).toBeVisible();
    const retry = await screen.findByRole('button', { name: t.listingRetry });
    shouldFail = false;
    await user.click(retry);
    expect(await screen.findByRole('heading', {name: listing.name})).toBeVisible();
    expect(await queue.findByText(requests.withdrawn)).toBeVisible();
    await settleFocusFrame();
    expect(withdraw).toHaveBeenCalledTimes(1);
    const panel=within(await screen.findByRole('region', {name: t.listingRequests}));
    expect(await panel.findByRole('button', { name: t.newRequestGuideTitle })).toBeVisible();
  });

  it('repeated shortcut should not resume approval known to be withdrawn after POST 204 and stale reads', async () => {
    const target = request('approved');
    const row = target;
    const withdraw = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(requestsPath, () => inbox([row])), http.post(`${requestsPath}/${target.id}/withdraw`, withdraw));
    const { user } = await openApprovedInstructions(target, false);
    const queue = await withdrawFromInstructions(user, target);
    expect(await queue.findByText(requests.requestWithdrawn)).toBeVisible();
    expect(await screen.findByText(failureNotice)).toBeVisible();
    const again = await openSentRequest(user, target);
    expect(again.queryByRole('button', { name: continueAction })).toBeNull();
    expect(again.queryByRole('button', { name: requests.withdraw })).toBeNull();
    await waitFor(() => expect(screen.queryByText(failureNotice) || screen.queryByRole('button', {name: t.resumeGuideTitle})).not.toBeNull());
    await settleFocusFrame();
    const resume = screen.queryByRole('button', { name: t.resumeGuideTitle });
    expect(withdraw).toHaveBeenCalledTimes(1);
    expect(resume).toBeNull();
  });

  it.each([
    { status: 'confirmed', neighbour: 'pending', mobile: false },
    { status: 'withdrawn', neighbour: 'denied', mobile: true },
    { status: 'withdrawn', neighbour: 'approved', mobile: false },
    { status: 'withdrawn', neighbour: 'expired', mobile: false },
    { status: 'expired', neighbour: 'withdrawn', mobile: true },
  ] as const)('reviews the exact service after an external $status beside $neighbour (mobile=$mobile)', async ({ status, neighbour, mobile }) => {
    const now = Date.now();
    const clock = vi.spyOn(Date, 'now').mockReturnValue(now);
    const target = request('approved', { expiresAt: new Date(now + 60_000).toISOString() });
    const other = request('withdrawn', {
      id: '44b00000-1111-4111-a111-111111111111', publicationId: '33110001-1111-4111-a111-111111111111',
    });
    const adjacent = request(neighbour, { id: '44c00000-1111-4111-a111-111111111111' });
    let rows = [target, other, adjacent];
    const get = vi.fn(() => inbox(rows));
    server.use(http.get(requestsPath, get));
    const network = vi.fn();
    server.events.on('request:start', ({ request: req }) => network(req.method));
    const { user, guide, query, history } = await openApprovedInstructions(target, mobile);
    const write = vi.spyOn(navigator.clipboard, 'writeText');
    await user.click(guide);
    expect(within(guide.closest('li')!).getByText(endpoint)).toBeVisible();
    const before = get.mock.calls.length;
    if (status === 'expired') clock.mockReturnValue(now + 61_000);
    rows = [{
      ...target,
      status: status === 'confirmed' ? 'approved' : status,
      confirmation: status === 'confirmed' ? 'confirmed' : null,
      version: status === 'withdrawn' ? '55b00000-1111-4111-a111-111111111111' : target.version,
    }, other, adjacent];
    await act(async () => { await query.invalidateQueries({ queryKey: serviceRequestsKey(employee) }); });
    expect(get.mock.calls.length).toBeGreaterThan(before);
    const warning = await screen.findByText(t.requestStatusChanged);
    expect(warning.closest('[role="alert"]')).not.toBeNull();
    expect(screen.queryByText(failureNotice)).toBeNull();
    const review = screen.getByRole('button', { name: t.reviewServiceRequests });
    await settleFocusFrame();
    expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    expect(screen.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    const closed = within(screen.getByRole('region', { name: t.listingRequests }));
    expect(closed.queryByTitle(adjacent.id)).toBeNull();
    expect(closed.queryByTitle(target.id)).toBeNull();

    if (mobile) {
      review.focus();
      await user.keyboard('{Enter}');
    } else {
      await user.click(review);
    }
    const panel = within(await screen.findByRole('region', { name: t.listingRequests }));
    await waitFor(() => expect(panel.getByRole('heading', { name: t.listingRequests })).toHaveFocus());
    expect(panel.getByTitle(target.id)).toBeVisible();
    expect(panel.getByTitle(adjacent.id)).toBeVisible();
    expect(panel.queryByTitle(other.id)).toBeNull();
    const adjacentRow = within(panel.getByTitle(adjacent.id).closest('li')!);
    expect(adjacentRow.getByText(requests[neighbour])).toBeVisible();
    if (neighbour === 'denied') expect(panel.getByText(t.afterDenial)).toBeVisible();
    const targetRow = within(panel.getByTitle(target.id).closest('li')!);
    expect(targetRow.getByText(status === 'confirmed' ? requests.confirmationRecorded : requests[status])).toBeVisible();
    if (neighbour === 'approved') {
      const resume = panel.getByRole('button', { name: t.resumeGuideTitle });
      expect(resume).toHaveAttribute('aria-expanded', 'false');
      expect(resume.closest('li')).toContainElement(panel.getByTitle(adjacent.id));
    } else {
      expect(panel.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    }
    if (neighbour === 'expired' || neighbour === 'withdrawn') {
      expect(panel.getByRole('button', { name: t.newRequestGuideTitle })).toHaveAttribute('aria-expanded', 'false');
    } else {
      expect(panel.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    }
    expect(screen.queryByText(t.requestStatusChanged)).toBeNull();
    expect(panel.queryByRole('button', { name: t.requestGuideTitle })).toBeNull();
    expect(panel.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    expect(panel.queryByText(endpoint)).toBeNull();
    expect(write).not.toHaveBeenCalled();
    expect(network.mock.calls.every(([method]) => method === 'GET')).toBe(true);
    expect(window.sessionStorage.getItem('korat:catalog-return')).toBeNull();
    expect(history.location.href).toBe('/app/catalog');
  });

  it('withdrawal by another person with fresh version offers review instead of local withdrawal guidance', async () => {
    const target = request('approved');
    let row = target;
    server.use(http.get(requestsPath, () => inbox([row])));
    const { user } = await openApprovedInstructions(target, false);
    row = { ...target, status: 'withdrawn', confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
    const queue = within(screen.getByRole('region', { name: requests.sent }));
    await user.click(queue.getByRole('button', { name: requests.refresh }));
    expect(await queue.findByText(requests.withdrawn)).toBeVisible();
    expect(await screen.findByText(t.requestStatusChanged)).toBeVisible();
    expect(screen.queryByText(failureNotice)).toBeNull();
    expect(screen.getByRole('button', { name: t.reviewServiceRequests })).toBeVisible();
    expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
  });

  it.each([
    { label: 'unchanged withdrawal version', changed: { status: 'withdrawn', confirmation: null } },
    { label: 'confirmation with new version', changed: { confirmation: 'confirmed', version: '55b00000-1111-4111-a111-111111111111' } },
    { label: 'expired before original deadline', changed: { status: 'expired', confirmation: null } },
    { label: 'same id with changed app', changed: { confirmation: 'confirmed', clientId: 'different-registration' } },
    { label: 'changed revision', changed: { confirmation: 'confirmed', revision: publicationId } },
    { label: 'changed deadline', changed: { confirmation: 'confirmed', expiresAt: new Date(Date.now() + 120_000).toISOString() } },
    { label: 'other request confirmed', changed: { confirmation: 'otherConfirmed' } },
    { label: 'unconfirmed withdrawal', changed: { status: 'withdrawn', confirmation: 'returnToApp', version: '55b00000-1111-4111-a111-111111111111' } },
  ] as const)('retains the old verification failure for $label after the shortcut is open', async ({ changed }) => {
    const target = request('approved');
    let row = target;
    server.use(http.get(requestsPath, () => inbox([row])));
    const { user, guide, query } = await openApprovedInstructions(target, false);
    await user.click(guide);
    row = { ...target, ...changed };
    await act(async () => { await query.invalidateQueries({ queryKey: serviceRequestsKey(employee) }); });
    expect(await screen.findByText(failureNotice)).toBeVisible();
    expect(screen.queryByText(t.requestStatusChanged)).toBeNull();
    expect(screen.queryByRole('button', { name: t.reviewServiceRequests })).toBeNull();
    expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    expect(screen.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
  });

  it('explains a completed withdrawal only after the employee opens the updated request history', async () => {
    const target = request('approved');
    const peer = request('approved', {
      id: '44b00000-1111-4111-a111-111111111111', clientId: 'other-release-console', confirmation: 'confirmed',
    });
    let rows = [target, peer];
    server.use(http.get(requestsPath, () => inbox(rows)));
    const { user, query } = await openApprovedInstructions(target, false);
    rows = [peer, { ...target, status: 'withdrawn', confirmation: null, withdrawalCheck: 'completed',
      version: '55b00000-1111-4111-a111-111111111111' }];
    await act(async () => { await query.invalidateQueries({ queryKey: serviceRequestsKey(employee) }); });
    const review = await screen.findByRole('button', { name: t.reviewServiceRequests });
    expect(screen.queryByText(t.requestAgainInApp)).toBeNull();
    await user.click(review);
    const history = within(screen.getByRole('region', { name: t.listingRequests }));
    const old = within((await history.findByTitle(target.id)).closest('li')!);
    expect(old.getByText(requests.withdrawalCompleted)).toBeVisible();
    expect(old.getByText(t.requestAgainInApp)).toBeVisible();
    expect(history.queryByRole('button', { name: t.confirmedGuideTitle })).toBeNull();
    expect(history.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
  });

  it('does not open service history when review is clicked while a subsequent inbox refresh starts', async () => {
    const target = request('approved');
    let row = target;
    server.use(http.get(requestsPath, () => inbox([row])));
    const { query } = await openApprovedInstructions(target, false);
    row = { ...target, confirmation: 'confirmed' };
    await act(async () => { await query.invalidateQueries({ queryKey: serviceRequestsKey(employee) }); });
    const review = await screen.findByRole('button', { name: t.reviewServiceRequests });
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(http.get(requestsPath, async () => {
      await pending;
      return inbox([{ ...row, clientId: 'different-registration' }]);
    }));
    let refreshing!: Promise<void>;
    try {
      act(() => {
        refreshing = query.invalidateQueries({ queryKey: serviceRequestsKey(employee) });
        review.click();
      });
      const panel = screen.queryByRole('region', { name: t.listingRequests });
      expect(panel && within(panel).queryByTitle(target.id)).toBeNull();
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    } finally {
      release();
      await act(async () => { await refreshing; });
    }
    expect(await screen.findByText(failureNotice)).toBeVisible();
    expect(screen.queryByRole('button', { name: t.reviewServiceRequests })).toBeNull();
    const panel = screen.queryByRole('region', { name: t.listingRequests });
    expect(panel && within(panel).queryByTitle(target.id)).toBeNull();
  });

  it.each(['reselect', 'repeat POST', 'changed approved version', 'after verification and later stale read'] as const)('repeated operations after withdrawal (%s)', async mode => {
    const target = request('approved');
    let row = target;
    const withdraw = vi.fn(() => {
      if (mode === 'after verification and later stale read') row = { ...target, status: 'withdrawn', confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
      if (mode === 'changed approved version') row = { ...target, version: '55b00000-1111-4111-a111-111111111111' };
      return new HttpResponse(null, { status: 204 });
    });
    server.use(http.get(requestsPath, () => inbox([row])), http.post(`${requestsPath}/${target.id}/withdraw`, withdraw));
    const { user } = await openApprovedInstructions(target, false);
    const queue = await withdrawFromInstructions(user, target);
    expect(await queue.findByText(requests.requestWithdrawn)).toBeVisible();
    if (mode === 'after verification and later stale read') {
      expect(await screen.findByRole('button', { name: t.newRequestGuideTitle })).toBeVisible();
      row = target;
      await user.click(queue.getByRole('button', {name: requests.refresh}));
      await queue.findByText(requests.approved);
    } else {
      expect(await screen.findByText(failureNotice)).toBeVisible();
      if (mode === 'reselect') {
        await selectListing(user);
      } else {
        const again = await openSentRequest(user, target);
        expect(again.queryByRole('button', { name: requests.withdraw })).toBeNull();
      }
    }
    await settleFocusFrame();
    expect(withdraw).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    expect(screen.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    const again = await openSentRequest(user, target);
    expect(again.queryByRole('button', { name: continueAction })).toBeNull();
    expect(again.queryByRole('button', { name: requests.withdraw })).toBeNull();
  });

  it.each(['leaving Catalog', 'temporary account read failure'] as const)('remembers the acknowledged withdrawal during %s while the POST is pending', async scenario => {
    const target = request('approved');
    const neighbour = request('approved', { id: '44b00000-1111-4111-a111-111111111111', clientId: 'second-release-console' });
    let release!: () => void;
    let begin!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    const started = new Promise<void>(resolve => { begin = resolve; });
    let accountAvailable = true;
    const withdraw = vi.fn(async () => {
      begin();
      await pending;
      return new HttpResponse(null, { status: 204 });
    });
    server.use(http.get('/api/auth/me', () => accountAvailable ? HttpResponse.json({
      userId: employee, displayName: 'Synthetic Employee', primaryEmail: 'employee@example.test',
      providers: [], pendingEmailChange: null,
    }) : new HttpResponse(null, { status: 503 })),
    http.get(requestsPath, () => inbox([target, neighbour])), http.post(`${requestsPath}/${target.id}/withdraw`, withdraw));
    const { user, history, query } = await openApprovedInstructions(target, false);
    try {
      await withdrawFromInstructions(user, target);
      await started;
      if (scenario === 'leaving Catalog') {
        act(() => { history.push('/app/sessions'); });
        await waitFor(() => expect(screen.queryByRole('heading', { name: t.heading })).toBeNull());
      } else {
        accountAvailable = false;
        await act(async () => { await query.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
        expect(query.getQueryState(queryKeys.auth.me())?.status).toBe('error');
      }
      release();
      await waitFor(() => expect(query.getQueryData(withdrawalReceiptsKey(employee))).toEqual([target]));
      if (scenario === 'leaving Catalog') act(() => { history.push('/app/catalog'); });
      else {
        accountAvailable = true;
        await act(async () => { await query.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
      }
      const old = await openSentRequest(user, target);
      expect(old.queryByRole('button', { name: continueAction })).toBeNull();
      expect(old.queryByRole('button', { name: requests.withdraw })).toBeNull();
      const inspector = await selectListing(user);
      const guides = await inspector.findAllByRole('button', { name: t.resumeGuideTitle });
      expect(guides).toHaveLength(1);
      expect(within(guides[0].closest('li')!).getByTitle(neighbour.id)).toBeVisible();
      const other = await openSentRequest(user, neighbour);
      expect(other.getByRole('button', { name: requests.withdraw })).toBeEnabled();
      await user.click(other.getByRole('button', { name: continueAction }));
      const resume = await screen.findByRole('button', { name: t.resumeGuideTitle });
      expect(within(resume.closest('li')!).getByTitle(neighbour.id)).toBeVisible();
      expect(withdraw).toHaveBeenCalledTimes(1);
    } finally {
      release();
    }
  });

  it('does not use the first employee’s withdrawal acknowledgement for the next employee', async () => {
    const target = request('approved');
    const other = request('approved', { employeeId: owner, ownerId: employee });
    let currentAccount = employee;
    const withdraw = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get('/api/auth/me', () => HttpResponse.json({
      userId: currentAccount, displayName: 'Synthetic Employee', primaryEmail: 'employee@example.test',
      providers: [], pendingEmailChange: null,
    })), http.get('/api/catalog', () => HttpResponse.json({ ...catalog, accountId: currentAccount })),
    http.get(listingPath, () => HttpResponse.json({ ...listing, accountId: currentAccount })),
    http.get(requestsPath, () => HttpResponse.json({
      accountId: currentAccount, sent: [currentAccount === employee ? target : other], received: [], registrationChanged: false,
    })), http.post(`${requestsPath}/${target.id}/withdraw`, withdraw));
    const { user, query } = await openApprovedInstructions(target, false);
    const queue = await withdrawFromInstructions(user, target);
    expect(await queue.findByText(requests.requestWithdrawn)).toBeVisible();
    expect(await screen.findByText(failureNotice)).toBeVisible();
    currentAccount = owner;
    await act(async () => { await query.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
    await waitFor(() => expect(screen.getByText(requests.sent)).toBeVisible());
    const next = await openSentRequest(user, other);
    expect(next.getByRole('button', { name: requests.withdraw })).toBeEnabled();
    await user.click(next.getByRole('button', { name: continueAction }));
    expect(await screen.findByRole('button', { name: t.resumeGuideTitle })).toBeVisible();
    expect(withdraw).toHaveBeenCalledTimes(1);
  });

  it('waits for a later authoritative withdrawal after a successful write and stale first reads', async () => {
    const target = request('approved');
    let visible = target;
    const withdraw = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(requestsPath, () => inbox([visible])), http.post(`${requestsPath}/${target.id}/withdraw`, withdraw));
    const { user } = await openApprovedInstructions(target, false);
    const queue = await withdrawFromInstructions(user, target);
    expect(await queue.findByText(requests.requestWithdrawn)).toBeVisible();
    expect(await screen.findByText(failureNotice)).toBeVisible();
    expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    visible = { ...target, status: 'withdrawn', confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
    await user.click(queue.getByRole('button', { name: requests.refresh }));
    expect(await screen.findByRole('button', { name: t.newRequestGuideTitle })).toBeVisible();
    expect(screen.queryByText(failureNotice)).toBeNull();
    expect(withdraw).toHaveBeenCalledTimes(1);
  });

  it.each(['changed revision', 'missing publication'] as const)(
    'revalidates a publication that changes while withdrawal is being recorded (%s)', async scenario => {
      const approved = request('approved');
      let posted = false;
      const withdrawn = { ...approved, status: 'withdrawn' as const, confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
      server.use(http.get(requestsPath, () => inbox([posted ? withdrawn : approved])),
        http.get('/api/catalog', () => HttpResponse.json(posted && scenario === 'missing publication'
          ? { ...catalog, shared: { status: 'ready', services: [] } } : catalog)),
        http.get(listingPath, () => {
          if (!posted) return HttpResponse.json(listing);
          return scenario === 'missing publication' ? new HttpResponse(null, { status: 404 })
            : HttpResponse.json({ ...listing, revision: '33110000-1111-4111-a111-333333333334' });
        }),
        http.post(`${requestsPath}/${approved.id}/withdraw`, () => {
          posted = true;
          return new HttpResponse(null, { status: 204 });
        }));
      const { user } = await openApprovedInstructions(approved, false);
      const queue = await withdrawFromInstructions(user, approved);
      expect(await queue.findByText(requests.requestWithdrawn)).toBeVisible();
      expect(await screen.findByText(failureNotice)).toBeVisible();
      expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
    },
  );

  it('clears the old shortcut without silently selecting a different approval for the same service', async () => {
    const target = request('approved');
    const other = request('approved', { id: '44b00000-1111-4111-a111-111111111111', clientId: 'second-release-console' });
    let row = target;
    server.use(http.get(requestsPath, () => inbox([row, other])),
      http.post(`${requestsPath}/${target.id}/withdraw`, () => {
        row = { ...target, status: 'withdrawn', confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
        return new HttpResponse(null, { status: 204 });
      }));
    const { user } = await openApprovedInstructions(target, false);
    const queue = await withdrawFromInstructions(user, target);
    expect(await queue.findByText(requests.withdrawn)).toBeVisible();
    const inspector = within(await screen.findByRole('region', { name: t.listingRequests }));
    const remaining = await inspector.findByRole('button', { name: t.resumeGuideTitle });
    expect(remaining).toHaveAttribute('aria-expanded', 'false');
    expect(remaining).not.toHaveFocus();
    expect(within(remaining.closest('li')!).getByTitle(other.id)).toBeVisible();
    expect(inspector.getByTitle(target.id)).toBeVisible();
    expect(inspector.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
    const again = await openSentRequest(user, other);
    await user.click(again.getByRole('button', { name: continueAction }));
    await waitFor(() => expect(screen.getByRole('button', { name: t.resumeGuideTitle })).toHaveFocus());
  });

  it('keeps the employee’s newer selection when an earlier withdrawal finishes', async () => {
    const target = request('approved');
    const another = { ...summary, id: '33110001-1111-4111-a111-111111111111', name: 'Another publication' };
    let row = target;
    let release!: () => void;
    let begin!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    const started = new Promise<void>(resolve => { begin = resolve; });
    server.use(http.get('/api/catalog', () => HttpResponse.json({ ...catalog, shared: { status: 'ready', services: [summary, another] } })),
      http.get(`/api/organization-sharing/services/${another.id}/listing`, () => HttpResponse.json({ ...listing, ...another })),
      http.get(requestsPath, () => inbox([row])),
      http.post(`${requestsPath}/${target.id}/withdraw`, async () => {
        begin();
        await pending;
        row = { ...target, status: 'withdrawn', confirmation: null, version: '55b00000-1111-4111-a111-111111111111' };
        return new HttpResponse(null, { status: 204 });
      }));
    const { user } = await openApprovedInstructions(target, false);
    try {
      const queue = await withdrawFromInstructions(user, target);
      await started;
      const shared = within(await screen.findByRole('region', { name: t.shared }));
      await user.click(shared.getByRole('button', { name: /Another publication/ }));
      expect(await screen.findByRole('heading', { name: another.name })).toBeVisible();
      release();
      expect(await screen.findByRole('button', { name: t.requestGuideTitle })).toBeVisible();
      expect(await queue.findByText(requests.withdrawn)).toBeVisible();
      expect(screen.getByRole('heading', { name: another.name })).toBeVisible();
      expect(screen.queryByRole('button', { name: t.newRequestGuideTitle })).toBeNull();
      expect(screen.queryByText(failureNotice)).toBeNull();
      await selectListing(user);
      expect(await screen.findByRole('button', { name: t.newRequestGuideTitle })).toBeVisible();
    } finally {
      release();
    }
  });

  it.each(['Back', 'Escape'])('returns focus to mobile results after leaving instructions via %s', async action => {
    const target = request('approved');
    server.use(http.get(requestsPath, () => inbox([target])));
    const { user } = await openApprovedInstructions(target, true);
    if (action === 'Back') await user.click(screen.getByRole('button', { name: t.backToResults }));
    else await user.keyboard('{Escape}');
    await settleFocusFrame();
    const results = await screen.findByRole('region', { name: t.results });
    expect(results).toContainElement(document.activeElement as HTMLElement);
  });

  it('treats filtering out a verified approval as a search, without reporting a verification failure', async () => {
    const target = request('approved');
    server.use(http.get(requestsPath, () => inbox([target])));
    const { user } = await openApprovedInstructions(target, false);
    const search = screen.getByRole('searchbox', { name: t.search });
    await user.type(search, 'Unrelated search');
    expect(await screen.findByText(t.noMatches)).toBeVisible();
    await settleFocusFrame();
    expect(search).toHaveFocus();
    expect(screen.queryByText(failureNotice)).toBeNull();
  });

  it('keeps keyboard focus in search when a delayed listing resolves after the slash shortcut', async () => {
    const target = request('approved');
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(http.get(requestsPath, () => inbox([target])), http.get(listingPath, async () => {
      await pending;
      return HttpResponse.json(listing);
    }));
    const { user } = renderCatalog();
    const row = await openSentRequest(user, target);
    await user.click(row.getByRole('button', { name: continueAction }));
    try {
      await screen.findByText(t.listingChecking);
      await user.keyboard('/');
      await settleFocusFrame();
      expect(screen.getByRole('searchbox', { name: t.search })).toHaveFocus();
    } finally {
      release();
    }
    await screen.findByRole('button', { name: t.resumeGuideTitle });
    await settleFocusFrame();
    expect(screen.getByRole('searchbox', { name: t.search })).toHaveFocus();
  });

  it('clears a stale verification notice after the employee follows its Refresh requests instruction', async () => {
    const target = request('approved');
    let missing = false;
    server.use(
      http.get(requestsPath, () => inbox([target])),
      http.get('/api/catalog', () => HttpResponse.json(missing
        ? { ...catalog, shared: { status: 'ready', services: [] } } : catalog)),
    );
    const { user } = renderCatalog();
    const row = await openSentRequest(user, target);
    missing = true;
    await user.click(row.getByRole('button', { name: continueAction }));
    await screen.findByText(failureNotice);
    missing = false;
    const queue = screen.getByRole('region', { name: requests.sent });
    await user.click(within(queue).getByRole('button', { name: requests.refresh }));
    await openSentRequest(user, target);
    await settleFocusFrame();
    expect(screen.queryByText(failureNotice)).toBeNull();
  });

  it('reopens the right approval when compact app and request references both collide', async () => {
    const first = request('approved', { clientId: '11111111-employee-22222222' });
    const next = { ...first, id: '44a00000-1111-4111-aaa1-111111111111', clientId: '11111111-otherapp-22222222' };
    server.use(http.get(requestsPath, () => inbox([first, next])));
    const { user, guide } = await openApprovedInstructions(first, false);
    expect(guide.closest('li')).toHaveTextContent(first.clientId);
    expect(guide.closest('li')).toHaveTextContent(first.id);
    await user.click(guide);
    const row = await openSentRequest(user, next);
    await user.click(row.getByRole('button', { name: continueAction }));
    const second = await screen.findByRole('button', { name: t.resumeGuideTitle });
    await waitFor(() => expect(second).toHaveFocus());
    expect(second.closest('li')).toHaveTextContent(next.id);
    expect(second.closest('li')).toHaveTextContent(next.clientId);
    expect(second).toHaveAttribute('aria-expanded', 'false');
  });

  it.each(['missing', 'ambiguous', 'mode changed', 'sign in', 'forbidden', 'missing on retry'] as const)(
    'never reuses an exact retry from a prior visit when the new catalog reports %s', async reason => {
      const target = request('approved');
      let badCatalog = false;
      let listingReads = 0;
      server.use(
        http.get(requestsPath, () => inbox([target])),
        http.get('/api/catalog', () => {
          if (!badCatalog) return HttpResponse.json(catalog);
          if (reason === 'forbidden') return new HttpResponse(null, { status: 403 });
          const services = reason === 'ambiguous' ? [summary, { ...summary, id: publicationId.toUpperCase() }]
            : reason === 'mode changed' ? [{ ...summary, mode: 'localProfile' }] : [];
          return HttpResponse.json({ ...catalog, shared: { status: reason === 'sign in' ? 'signIn' : 'ready', services } });
        }),
        http.get(listingPath, () => ++listingReads === 1
          ? new HttpResponse(null, { status: 503 }) : HttpResponse.json(listing)),
      );
      const { user } = renderCatalog();
      const row = await openSentRequest(user, target);
      await user.click(row.getByRole('button', { name: continueAction }));
      await screen.findByRole('button', { name: t.listingRetry });
      badCatalog = true;
      if (reason === 'missing on retry') {
        await user.click(screen.getByRole('button', { name: t.listingRetry }));
      } else {
        const retry = await openSentRequest(user, target);
        await user.click(retry.getByRole('button', { name: continueAction }));
      }
      await screen.findByText(failureNotice);
      expect(screen.queryByRole('button', { name: t.listingRetry })).toBeNull();
      expect(listingReads).toBe(1);
      expect(screen.queryByRole('button', { name: t.resumeGuideTitle })).toBeNull();
      expect(screen.queryByRole('button', { name: t.requestGuideCopyAddress })).toBeNull();
    },
  );

  it('keeps a withdrawal confirmation open when a slower instructions lookup finishes', async () => {
    const target = request('approved');
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(http.get(requestsPath, () => inbox([target])), http.get(listingPath, async () => {
      await pending;
      return HttpResponse.json(listing);
    }));
    const writes = vi.fn();
    server.events.on('request:start', ({ request: req }) => { if (req.method !== 'GET') writes(req.method); });
    const { user } = renderCatalog();
    const row = await openSentRequest(user, target);
    await user.click(row.getByRole('button', { name: continueAction }));
    try {
      await screen.findByText(t.listingChecking);
      const again = await openSentRequest(user, target);
      await user.click(again.getByRole('button', { name: requests.withdraw }));
      await screen.findByRole('dialog');
    } finally {
      release();
    }
    await waitFor(() => expect(screen.queryByText(t.listingChecking)).toBeNull());
    await settleFocusFrame();
    const decision = screen.getByRole('dialog');
    expect(within(decision).getByRole('button', { name: requests.withdraw })).toBeEnabled();
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(writes).not.toHaveBeenCalled();
  });
});
