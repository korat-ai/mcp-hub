import { focusManager, onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage, type Locale } from '@/i18n';
import { publicationMessages } from '@/i18n/publication';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { serviceRequestsKey, withdrawalReceiptsKey } from '@/account/serviceRequests';
import { queryKeys } from '@/lib/queryKeys';
import { api } from '@/lib/api';
import { routeTree } from '@/routeTree.gen';
import type { ServiceRequestDto, ServiceRequestsDto } from '@/types/api';
import { expectAccessReviewTime } from '../expectAccessReviewTime';
import { server } from '../setup';

const employee = '11000000-1111-4111-a111-111111111111';
const owner = '22000000-1111-4111-a111-111111111111';
const otherAccount = '33000000-1111-4111-a111-111111111111';
const serviceName = 'Runbooks';
const endpoint = '/api/organization-sharing/service-requests';
const receivedHeading = 'Service access requests';
const sentHeading = 'Your service requests';
const approvalSaved = 'Request approved.';
const employeeNextStep = 'Start the connection again in the same app, then select and confirm this service.';
const ownerNextStep = 'The employee needs to start the connection again in the same app, then select and confirm this service.';
const confirmationRecorded = 'Confirmation for this service was recorded.';
const confirmedAppCheck = 'Check whether the service works in that app. If it does, you don’t need a new request.';
const otherRequestConfirmed = 'Another request for this service is already confirmed in this app. It won’t be replaced automatically.';
const confirmationUnavailable = 'This request can’t be confirmed in the app yet.';
const employeeConfirmationUnavailable = `${confirmationUnavailable} Ask your administrator to check the app registration and exact return address.`;
const ownerSourceCheck = /Source version/;

function request(overrides: Partial<ServiceRequestDto> = {}): ServiceRequestDto {
  const now = Date.now();
  return {
    id: '44000000-1111-4111-a111-111111111111',
    version: '55000000-1111-4111-a111-111111111111',
    status: 'pending',
    employeeId: employee,
    employeeName: 'Sam Example',
    ownerId: owner,
    ownerName: 'Alex Example',
    clientId: 'registered-synthetic-app',
    clientName: 'Synthetic Console',
    organizationName: 'Release Engineering',
    spaceName: 'Team Operations',
    publicationId: '66000000-1111-4111-a111-111111111111',
    revision: '77000000-1111-4111-a111-111111111111',
    name: serviceName,
    mode: 'anonymousHttp',
    approvedAt: '2026-07-14T13:12:13.1234567+00:00',
    resource: 'https://example.test/mcp/team-operations',
    offlineAccess: false,
    submittedAt: new Date(now - 60_000).toISOString(),
    expiresAt: new Date(now + 86_340_000).toISOString(),
    ...overrides,
  };
}

type Call = { id: string; action: string; body: unknown; csrf: string | null };

function renderRequests(role: 'sent' | 'received', entries = [request()], retryAccount = false) {
  let accountId = role === 'sent' ? employee : owner;
  const response: ServiceRequestsDto = {
    accountId, sent: role === 'sent' ? entries : [], received: role === 'received' ? entries : [],
  };
  const reads = vi.fn((): Response | Promise<Response> => HttpResponse.json(response));
  const calls: Call[] = [];
  const statuses = { approve: 'approved', deny: 'denied', withdraw: 'withdrawn', revoke: 'withdrawn' } as const;
  const decision = vi.fn((id: string, action: string): Response | Promise<Response> => {
    response[role] = response[role].map(row => row.id === id ? {
      ...row, status: statuses[action as keyof typeof statuses],
    } : row);
    return new HttpResponse(null, { status: 204 });
  });
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: accountId, primaryEmail: 'fixture@example.test', displayName: null,
      providers: [], pendingEmailChange: null,
    })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get('/api/catalog', () => HttpResponse.json({ error: 'no_default_space' }, { status: 403 })),
    http.get('/api/grants', () => new HttpResponse(null, { status: 503 })),
    http.get(endpoint, () => reads()),
    http.post(`${endpoint}/:id/:action`, async ({ params, request }) => {
      const id = String(params.id);
      const action = String(params.action);
      calls.push({ id, action, body: await request.json(), csrf: request.headers.get('X-XSRF-TOKEN') });
      return decision(id, action);
    }),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: retryAccount ? 1 : false, retryDelay: 0 } } });
  const history = createMemoryHistory({ initialEntries: [role === 'sent' ? '/app/catalog' : '/app/grants'] });
  const router = createRouter({ routeTree, history, basepath: '/app' });
  const user = userEvent.setup();
  vi.stubGlobal('matchMedia', (media: string) => ({ matches: false, media, addEventListener: vi.fn(), removeEventListener: vi.fn() }));
  render(
    <QueryClientProvider client={client}>
      <ThemeProvider><RouterProvider router={router} /></ThemeProvider>
    </QueryClientProvider>,
  );
  return { user, response, calls, reads, decision, router, client, changeAccount: (id: string) => { accountId = id; } };
}

async function summary(heading: string, id: string) {
  const pane = await screen.findByRole('region', { name: heading });
  const element = pane.querySelector<HTMLElement>(`[data-request-id="${id}"] > summary`);
  if (!element) throw new Error('Missing request summary');
  return element;
}

async function openDialog(fixture: ReturnType<typeof renderRequests>, id: string, heading: string, action: string) {
  const disclosure = await summary(heading, id);
  await fixture.user.click(disclosure);
  await fixture.user.click(within(disclosure.parentElement!).getByRole('button', { name: action }));
  return screen.findByRole('dialog');
}

function expectRequestTimes(view: ReturnType<typeof within>, row: ServiceRequestDto, locale: Locale) {
  for (const key of ['approvedAt', 'submittedAt', 'expiresAt'] as const) {
    const label = key === 'approvedAt' ? 'reviewedAt' : key;
    const time = view.getByText(serviceRequestMessages[locale][label]).nextElementSibling?.querySelector('time');
    expectAccessReviewTime(time, row[key], locale);
  }
}

function deferred() {
  let release!: () => void;
  const pending = new Promise<void>(resolve => { release = resolve; });
  return { pending, release };
}

async function holdWithdrawal() {
  const row = request({ status: 'approved', confirmation: 'returnToApp' });
  const fixture = renderRequests('sent', [row]);
  const dialog = within(await openDialog(fixture, row.id, sentHeading, 'Withdraw request'));
  const post = deferred();
  fixture.decision.mockImplementationOnce(async () => {
    await post.pending;
    // Leave the original approval in the first read after the acknowledgement.
    return new HttpResponse(null, { status: 204 });
  });
  await fixture.user.click(dialog.getByRole('button', { name: 'Withdraw request' }));
  await waitFor(() => expect(fixture.calls).toMatchObject([{ id: row.id, action: 'withdraw',
    body: { accountId: employee, version: row.version } }]));
  return { ...fixture, row, post };
}

async function holdOwnerDecision(status = 204) {
  const row = request();
  const fixture = renderRequests('received', [row]);
  server.use(http.get('/api/grants', () => HttpResponse.json([])));
  const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Deny'));
  const post = deferred();
  fixture.decision.mockImplementationOnce(async () => {
    await post.pending;
    if (status === 204) fixture.response.received = [{ ...row, status: 'denied' }];
    return new HttpResponse(null, { status });
  });
  await fixture.user.click(dialog.getByRole('button', { name: 'Deny' }));
  await waitFor(() => expect(fixture.calls).toMatchObject([{ id: row.id, action: 'deny', body: { accountId: owner, version: row.version } }]));
  return { ...fixture, row, post };
}

async function revisitRequests(user: ReturnType<typeof userEvent.setup>) {
  const nav = within(screen.getByRole('navigation', { name: 'Main' }));
  await user.click(nav.getByRole('link', { name: 'Activity' }));
  await waitFor(() => expect(screen.queryByRole('region', { name: receivedHeading })).toBeNull());
  await user.click(nav.getByRole('link', { name: 'Access' }));
  return within(await screen.findByRole('region', { name: receivedHeading }));
}

afterEach(() => {
  act(() => focusManager.setFocused(undefined));
  act(() => setLanguage('auto'));
  onlineManager.setOnline(true);
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  document.cookie = '__Host-XSRF-TOKEN=; Max-Age=0; path=/; Secure';
});

describe('employee registration references', () => {
  const t = serviceRequestMessages.en;
  const approved = request({ status: 'approved', confirmation: 'returnToApp',
    clientId: 'synthetic-registration-A', resource: 'https://localhost/mcp' });
  const historical = request({ ...approved, id: '44000000-1111-4111-a111-111111111112',
    status: 'withdrawn', confirmation: null, clientId: 'synthetic-registration-a', clientName: 'Synthetic  Console' });

  it.each([false, true])('continues the selected registration after reordering (both can continue = %s)', async both => {
    const other = both ? request({ ...historical, status: 'approved', confirmation: 'returnToApp' }) : historical;
    const fixture = renderRequests('sent', both ? [approved, other] : [other, approved]);
    const listing = { id: approved.publicationId, name: approved.name, spaceName: approved.spaceName, mode: approved.mode };
    server.use(
      http.get('/api/catalog', () => HttpResponse.json({ accountId: employee,
        owned: { spaceId: 'private-space', spaceName: 'Personal Space', services: [] },
        shared: { status: 'ready', services: [listing] },
      })),
      http.get(`/api/organization-sharing/services/${approved.publicationId}/listing`, () => HttpResponse.json({
        ...listing, accountId: employee, organizationName: approved.organizationName, revision: approved.revision,
        approvedAt: approved.approvedAt, requestEndpoint: approved.resource,
      })),
    );
    const card = await summary(sentHeading, approved.id);
    expect(card.parentElement).not.toHaveAttribute('open');
    expect(card).toHaveTextContent(employeeNextStep);
    expect(within(card).getByText(approved.clientId)).toBeVisible();
    expect(within(card).queryByText(other.clientId)).toBeNull();
    expect(card).toHaveTextContent(t.client);
    const checkOther = async () => {
      const sibling = await summary(sentHeading, other.id);
      expect(within(sibling).queryByText(approved.clientId)).toBeNull();
      if (both) expect(within(sibling).getByText(other.clientId)).toBeVisible();
      else expect(sibling).not.toHaveTextContent(t.client);
    };
    await checkOther();

    fixture.response.sent = both ? [other, approved] : [approved, other];
    await fixture.user.click(screen.getByRole('button', { name: t.refresh }));
    expect(await summary(sentHeading, approved.id)).toHaveTextContent(approved.clientId);
    await checkOther();
    const reordered = await summary(sentHeading, approved.id);
    const previous = both ? (await summary(sentHeading, other.id)).closest('li') : null;
    expect(reordered.closest('li')?.previousElementSibling).toBe(previous);
    await fixture.user.click(within(reordered).getByText(approved.clientId));
    await fixture.user.click(within(reordered.parentElement!).getByRole('button', { name: t.continueInstructions }));
    const guide = await screen.findByRole('button', { name: 'Resume in this app' });
    await waitFor(() => expect(guide).toHaveFocus());
    expect(within(guide.closest('li')!).getByTitle(approved.clientId)).toBeVisible();
    expect(within(guide.closest('li')!).queryByTitle(other.clientId)).toBeNull();
    expect(fixture.calls).toEqual([]);
  });

  it('withholds the sent registration reference for other statuses and changed or stale guidance', async () => {
    const cases: Partial<ServiceRequestDto>[] = [
      { status: 'pending' }, { status: 'withdrawn' }, { confirmation: 'confirmed' },
      { confirmation: 'unavailable' }, { confirmation: 'otherConfirmed' }, { confirmation: undefined },
      { withdrawalCheck: 'completed' }, { expiresAt: new Date(Date.now() - 1_000).toISOString() },
    ];
    const rows = cases.map((fields, index) => request({ ...approved,
      id: `44000000-1111-4111-a111-11111111112${index}`, ...fields }));
    const fixture = renderRequests('sent', [approved, historical, ...rows]);
    for (const row of [historical, ...rows]) {
      expect(await summary(sentHeading, row.id)).not.toHaveTextContent(t.client);
    }
    expect(await summary(sentHeading, approved.id)).toHaveTextContent(t.client);
    fixture.response.registrationChanged = true;
    await fixture.user.click(screen.getByRole('button', { name: t.refresh }));
    expect(await screen.findByText(t.registrationChanged)).toBeVisible();
    expect(await summary(sentHeading, approved.id)).not.toHaveTextContent(t.client);
    expect(await summary(sentHeading, approved.id)).not.toHaveTextContent(employeeNextStep);
    fixture.response.registrationChanged = false;
    await fixture.user.click(screen.getByRole('button', { name: t.refresh }));
    expect(await summary(sentHeading, approved.id)).toHaveTextContent(t.client);
    await act(async () => {
      fixture.client.setQueryData(withdrawalReceiptsKey(employee), [approved]);
    });
    expect(await summary(sentHeading, approved.id)).not.toHaveTextContent(t.client);
    expect(fixture.calls).toEqual([]);
  });

  it('removes a stale return instruction even if there is only one application', async () => {
    const fixture = renderRequests('sent', [approved]);
    const card = await summary(sentHeading, approved.id);
    expect(card).toHaveTextContent(employeeNextStep);
    expect(card).not.toHaveTextContent(t.client);
    await fixture.user.click(card);
    expect(within(card.parentElement!).getByRole('button', { name: t.continueInstructions })).toBeEnabled();

    fixture.response.registrationChanged = true;
    await fixture.user.click(screen.getByRole('button', { name: t.refresh }));
    expect(await screen.findByText(t.registrationChanged)).toBeVisible();
    const changed = await summary(sentHeading, approved.id);
    expect(changed).not.toHaveTextContent(employeeNextStep);
    await fixture.user.click(changed);
    expect(within(changed.parentElement!).queryByText(t.continueInstructions)).toBeNull();

    fixture.response.registrationChanged = false;
    await fixture.user.click(screen.getByRole('button', { name: t.refresh }));
    expect(await screen.findByText(employeeNextStep)).toBeVisible();
    expect(fixture.calls).toEqual([]);
  });

  it('does not label duplicate requests for the same registration or distinct app names', async () => {
    const sameRegistration = { ...historical, clientId: approved.clientId };
    const distinctName = { ...historical, id: '44000000-1111-4111-a111-111111111113', clientName: 'Different Console' };
    const fixture = renderRequests('sent', [approved, sameRegistration, distinctName]);
    const card = await summary(sentHeading, approved.id);
    expect(card).toHaveTextContent(employeeNextStep);
    expect(card).not.toHaveTextContent(t.client);
    expect(fixture.calls).toEqual([]);
  });
});

describe('Space owner approval revocation', () => {
  const ownerAction = serviceRequestMessages.en.revoke;
  const newerVersion = '55000000-1111-4111-a111-111111111122';
  const approved = (overrides: Partial<ServiceRequestDto> = {}) => request({
    status: 'approved', confirmation: 'confirmed', canRevokeApproval: true, ...overrides,
  });
  const revoked = (row: ServiceRequestDto): ServiceRequestDto => ({ ...row, status: 'withdrawn', version: newerVersion,
    confirmation: null, canRevokeApproval: undefined, withdrawalCheck: 'pending' });

  it('identifies same-named registrations in collapsed approvals and revokes only the selected registration', async () => {
    document.cookie = '__Host-XSRF-TOKEN=synthetic-owner; path=/; Secure';
    const t = serviceRequestMessages.en;
    const first = approved({ employeeName: 'Anna Example', clientId: `${'synthetic-registration-'.repeat(4)}A` });
    const selected = approved({
      ...first, id: '44000000-1111-4111-a111-111111111112', version: '55000000-1111-4111-a111-111111111113',
      clientId: `${'synthetic-registration-'.repeat(4)}a`,
    });
    const fixture = renderRequests('received', [first, selected]);
    for (const row of [first, selected]) {
      const disclosure = await summary(receivedHeading, row.id);
      expect(disclosure.parentElement).not.toHaveAttribute('open');
      expect(disclosure).toHaveTextContent(t.client);
      expect(within(disclosure).getByText(row.clientId)).toBeVisible();
      expect(disclosure).not.toHaveTextContent(row === first ? selected.clientId : first.clientId);
      expect(disclosure).toHaveTextContent(row.id);
    }

    fixture.response.received = [selected, first];
    await fixture.user.click(screen.getByRole('button', { name: t.refresh }));
    const pane = await screen.findByRole('region', { name: receivedHeading });
    const disclosures = () => [...pane.querySelectorAll<HTMLElement>('details[data-request-id] > summary')];
    await waitFor(() => expect(disclosures()[0]?.parentElement).toHaveAttribute('data-request-id', selected.id));
    const matches = disclosures().filter(item => within(item).queryByText(selected.clientId) !== null);
    expect(matches).toHaveLength(1);
    const disclosure = matches[0];
    expect(disclosure.parentElement).not.toHaveAttribute('open');
    await fixture.user.click(disclosure);
    await fixture.user.click(within(disclosure.parentElement!).getByRole('button', { name: ownerAction }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText(selected.clientId)).toBeVisible();
    expect(dialog.queryByText(first.clientId)).toBeNull();
    expect(fixture.calls).toEqual([]);
    fixture.decision.mockImplementationOnce(() => {
      fixture.response.received = [first, revoked(selected)];
      return new HttpResponse(null, { status: 204 });
    });
    await fixture.user.click(dialog.getByRole('button', { name: ownerAction }));
    expect(await screen.findByText(t.approvalRevoked)).toBeVisible();
    expect(await summary(receivedHeading, first.id)).toHaveTextContent(t.approved);
    expect(await summary(receivedHeading, selected.id)).toHaveTextContent(t.withdrawn);
    expect(fixture.calls).toEqual([{
      id: selected.id, action: 'revoke', body: { accountId: owner, version: selected.version }, csrf: 'synthetic-owner',
    }]);
  });

  it('compares the original registration shown during a stale owner confirmation with the other displayed app', async () => {
    const selected = approved();
    const peer = approved({ id: '44000000-1111-4111-a111-111111111112', clientId: 'another-registration' });
    const fixture = renderRequests('received', [selected, peer]);
    const dialog = await openDialog(fixture, selected.id, receivedHeading, ownerAction);
    fixture.decision.mockImplementationOnce(() => {
      // A mismatched terminal read must not hide the distinction between the two original registrations.
      fixture.response.received = [peer, { ...revoked(selected), clientId: peer.clientId }];
      return new HttpResponse(null, { status: 204 });
    });
    await fixture.user.click(within(dialog).getByRole('button', { name: ownerAction }));
    expect(await screen.findByText(serviceRequestMessages.en.approvalRevoked)).toBeVisible();
    const original = await summary(receivedHeading, selected.id);
    expect(original).toHaveTextContent(serviceRequestMessages.en.revocationAwaitingRead);
    expect(original).toHaveTextContent(selected.clientId);
    expect(original).not.toHaveTextContent(peer.clientId);
    expect(await summary(receivedHeading, peer.id)).toHaveTextContent(peer.clientId);
    expect(fixture.calls).toHaveLength(1);
  });

  it('keeps the original publication visible if the owner receives a mismatched revocation response', async () => {
    const selected = approved({ organizationName: 'Release · Operations', spaceName: 'Team' });
    const peer = approved({
      id: '44000000-1111-4111-a111-111111111112', publicationId: '66000000-1111-4111-a111-111111111112',
      organizationName: 'Release', spaceName: 'Operations · Team',
    });
    const fixture = renderRequests('received', [selected, peer]);
    const dialog = await openDialog(fixture, selected.id, receivedHeading, ownerAction);
    expect(within(dialog).getByText(selected.publicationId)).toBeVisible();
    fixture.decision.mockImplementationOnce(() => {
      fixture.response.received = [peer, { ...revoked(selected), name: 'Replacement', publicationId: peer.publicationId }];
      return new HttpResponse(null, { status: 204 });
    });
    await fixture.user.click(within(dialog).getByRole('button', { name: ownerAction }));
    expect(await screen.findByText(serviceRequestMessages.en.approvalRevoked)).toBeVisible();
    const original = await summary(receivedHeading, selected.id);
    expect(original).toHaveTextContent(serviceRequestMessages.en.revocationAwaitingRead);
    expect(original).toHaveTextContent(selected.name);
    expect(original).not.toHaveTextContent('Replacement');
    expect(original).toHaveTextContent(selected.publicationId);
    expect(original).not.toHaveTextContent(peer.publicationId);
    const other = await summary(receivedHeading, peer.id);
    expect(other).toHaveTextContent(peer.publicationId);
    expect(other).toHaveTextContent(serviceRequestMessages.en.approved);
    expect(fixture.calls.map(call => call.id)).toEqual([selected.id]);
  });

  it('recognizes visually matching application names and equivalent employee account IDs', async () => {
    const first = approved({ clientName: 'Synthetic José\u200b' });
    const second = approved({
      ...first, id: '44000000-1111-4111-a111-111111111112', employeeId: employee.replaceAll('-', ''),
      clientName: ' Synthetic  Jose\u0301 ', clientId: 'second-registration',
    });
    renderRequests('received', [first, second]);
    for (const row of [first, second]) {
      const disclosure = await summary(receivedHeading, row.id);
      expect(disclosure).toHaveTextContent(serviceRequestMessages.en.client);
      expect(within(disclosure).getByText(row.clientId)).toBeVisible();
    }
  });

  it.each([
    {},
    { employeeId: otherAccount, employeeName: 'Other Employee', clientId: 'second-registration' },
    { clientName: 'Other Application', clientId: 'second-registration' },
  ])('omits registration IDs where collapsed approvals need no app disambiguation (%j)', async fields => {
    const first = approved();
    const second = approved({ ...first, id: '44000000-1111-4111-a111-111111111112', ...fields });
    renderRequests('received', [first, second]);
    for (const row of [first, second]) {
      const disclosure = await summary(receivedHeading, row.id);
      expect(disclosure).not.toHaveTextContent(serviceRequestMessages.en.client);
      expect(disclosure).not.toHaveTextContent(row.clientId);
      if (first.clientName === second.clientName) expect(disclosure).toHaveTextContent(row.id);
    }
  });

  it('leaves the employee’s sent summaries unchanged when app names match', async () => {
    const first = approved();
    const second = approved({ ...first, id: '44000000-1111-4111-a111-111111111112', clientId: 'another-registration' });
    renderRequests('sent', [first, second]);
    for (const row of [first, second]) {
      const disclosure = await summary(sentHeading, row.id);
      expect(disclosure).toHaveTextContent(row.id);
      expect(disclosure).not.toHaveTextContent(row.clientId);
    }
  });

  it('confirms exactly one same-named approval by keyboard, localizes its scope, and reads its withdrawal check separately', async () => {
    document.cookie = '__Host-XSRF-TOKEN=synthetic-owner; path=/; Secure';
    const first = approved();
    const selected = approved({ id: '44000000-1111-4111-a111-111111111112', employeeId: otherAccount, offlineAccess: true, callbackNumber: 2 });
    const fixture = renderRequests('received', [first, selected]);
    const disclosure = await summary(receivedHeading, selected.id);
    act(() => disclosure.focus());
    await fixture.user.keyboard('{Enter}');
    const button = within(disclosure.parentElement!).getByRole('button', { name: ownerAction });
    act(() => button.focus());
    await fixture.user.keyboard('{Enter}');
    const modal = await screen.findByRole('dialog');
    const confirm = within(modal).getByRole('button', { name: ownerAction });
    expect(within(modal).getByText(selected.id)).toBeVisible();
    expect(within(modal).getByText(selected.employeeId)).toBeVisible();
    expect(within(modal).queryByText(first.employeeId)).toBeNull();
    expect(within(modal).getByText(selected.clientId)).toBeVisible();
    expect(within(modal).getByText('korat:mcp')).toBeVisible();
    expect(within(modal).getByText('offline_access')).toBeVisible();
    expect(within(modal).getByText(selected.resource)).toBeVisible();
    expect(within(modal).getByText(selected.revision)).toBeVisible();
    act(() => confirm.focus());
    for (const locale of ['en', 'ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const t = serviceRequestMessages[locale];
      expect(modal).toHaveAccessibleName(t.revokeTitle.replace('{service}', selected.name));
      expect(modal).toHaveAccessibleDescription(t.revokeHint);
      expect(within(modal).getByRole('button', { name: t.revoke })).toHaveFocus();
      expectRequestTimes(within(modal), selected, locale);
    }
    fixture.decision.mockImplementationOnce(() => {
      fixture.response.received = [first, revoked(selected)];
      return new HttpResponse(null, { status: 204 });
    });
    await fixture.user.keyboard('{Enter}');
    expect(await screen.findByText(serviceRequestMessages.es.approvalRevoked)).toBeVisible();
    act(() => setLanguage('en'));
    expect(await summary(receivedHeading, first.id)).toHaveTextContent('Approved');
    const result = await summary(receivedHeading, selected.id);
    expect(result).toHaveTextContent(serviceRequestMessages.en.withdrawn);
    await fixture.user.click(result);
    expect(within(result.parentElement!).getByText(serviceRequestMessages.en.withdrawalPending)).toBeVisible();
    expect(within(result.parentElement!).queryByRole('button', { name: ownerAction })).toBeNull();
    expect(fixture.calls).toEqual([{ id: selected.id, action: 'revoke', body: { accountId: owner, version: selected.version }, csrf: 'synthetic-owner' }]);
  });

  it('explains how long each same-named app stays connected before the owner decides', async () => {
    const ordinary = request();
    const renewable = request({
      id: '44000000-1111-4111-a111-111111111112', version: '55000000-1111-4111-a111-111111111112', offlineAccess: true,
    });
    const fixture = renderRequests('received', [ordinary, renewable]);
    const rows = [
      { row: ordinary, limit: 'connectionOnline', next: 'connectionOnlineNext' },
      { row: renewable, limit: 'connectionRenewable', next: 'connectionRenewableNext' },
    ] as const;
    for (const { row, limit, next } of rows) {
      const disclosure = await summary(receivedHeading, row.id);
      const other = limit === 'connectionOnline' ? 'connectionRenewable' : 'connectionOnline';
      for (const locale of ['en', 'ru', 'es'] as const) {
        act(() => setLanguage(locale));
        const t = serviceRequestMessages[locale];
        expect(disclosure).toHaveTextContent(`${t.connection}: ${t[limit]}`);
        expect(disclosure).not.toHaveTextContent(t[other]);
      }
      act(() => setLanguage('en'));
      act(() => disclosure.focus());
      await fixture.user.keyboard('{Enter}');
      const approve = within(disclosure.parentElement!).getByRole('button', { name: 'Approve' });
      act(() => approve.focus());
      await fixture.user.keyboard('{Enter}');
      const modal = await screen.findByRole('dialog');
      for (const locale of ['en', 'ru', 'es'] as const) {
        act(() => setLanguage(locale));
        const t = serviceRequestMessages[locale];
        const view = within(modal);
        expect(view.getByText(t.connection).nextElementSibling).toHaveTextContent(`${t[limit]} ${t[next]}`);
        expect(modal).not.toHaveTextContent(t[other]);
        expect(view.getByText(t.requestReference).nextElementSibling).toHaveTextContent(row.id);
        expect(view.getByText(t.client).nextElementSibling).toHaveTextContent(row.clientId);
        expect(view.getByText(t.revision).nextElementSibling).toHaveTextContent(row.revision);
      }
      act(() => setLanguage('en'));
      await fixture.user.keyboard('{Escape}');
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    }
    expect(fixture.calls).toEqual([]);
  });

  it('keeps the connection limit inside the card when same-named requests ask for the same mode', async () => {
    const first = request({ offlineAccess: true });
    const second = request({ id: '44000000-1111-4111-a111-111111111112', offlineAccess: true });
    renderRequests('sent', [first, second]);
    const t = serviceRequestMessages.en;
    for (const row of [first, second]) {
      const disclosure = await summary(sentHeading, row.id);
      expect(disclosure).not.toHaveTextContent(t.connectionRenewable);
      expect(disclosure.parentElement).toHaveTextContent(t.connectionRenewable);
      expect(disclosure.parentElement).not.toHaveTextContent(t.connectionOnline);
    }
  });

  it('opens and focuses the exact revoked request after reordering, without another read or decision', async () => {
    const selected = approved();
    const otherService = approved({ id: '44000000-1111-4111-a111-111111111112', name: 'Release notes',
      publicationId: '66000000-1111-4111-a111-111111111112' });
    const otherEmployee = approved({ id: '44000000-1111-4111-a111-111111111113', employeeId: otherAccount,
      publicationId: '66000000-1111-4111-a111-111111111113' });
    const namesake = approved({ id: '44000000-1111-4111-a111-111111111115', organizationName: 'Another team',
      publicationId: '66000000-1111-4111-a111-111111111115' });
    const replacement = approved({ id: '44000000-1111-4111-a111-111111111114', confirmation: 'returnToApp' });
    const fixture = renderRequests('received', [otherService, selected, otherEmployee, namesake]);
    const dialog = within(await openDialog(fixture, selected.id, receivedHeading, ownerAction));
    fixture.decision.mockImplementationOnce(() => {
      fixture.response.received = [replacement, otherEmployee, namesake, otherService, revoked(selected)];
      return new HttpResponse(null, { status: 204 });
    });
    await fixture.user.click(dialog.getByRole('button', { name: ownerAction }));
    const queue = within(await screen.findByRole('region', { name: receivedHeading }));
    expect(await queue.findByText(serviceRequestMessages.en.approvalRevoked)).toBeVisible();
    const result = await summary(receivedHeading, selected.id);
    expect(result).toHaveTextContent(serviceRequestMessages.en.withdrawn);
    const link = await queue.findByRole('button', { name: 'View request' });
    expect(link).toHaveAccessibleDescription(serviceRequestMessages.en.approvalRevoked);
    const reads = fixture.reads.mock.calls.length;
    await fixture.user.click(link);
    expect(result.parentElement).toHaveAttribute('open');
    expect(result).toHaveFocus();
    expect(within(result.parentElement!).getByText(serviceRequestMessages.en.withdrawalPending)).toBeVisible();
    for (const row of [replacement, otherService, otherEmployee, namesake]) {
      const other = await summary(receivedHeading, row.id);
      expect(other).toHaveTextContent('Approved');
      expect(other.parentElement).not.toHaveAttribute('open');
    }
    expect(fixture.calls).toMatchObject([{ id: selected.id, action: 'revoke' }]);
    expect(fixture.reads).toHaveBeenCalledTimes(reads);

    // The original disappears on a later read. The replacement even has the
    // same employee, publication and client, but cannot inherit the shortcut.
    const read = deferred();
    fixture.reads.mockImplementationOnce(async () => {
      await read.pending;
      return HttpResponse.json({ ...fixture.response, received: [replacement, otherEmployee] });
    });
    try {
      act(() => { focusManager.setFocused(false); focusManager.setFocused(true); });
      await waitFor(() => expect(fixture.reads).toHaveBeenCalledTimes(reads + 1));
      expect(await queue.findByText(serviceRequestMessages.en.checking)).toBeVisible();
      expect(queue.queryByRole('button', { name: 'View request' })).toBeNull();
    } finally {
      await act(async () => read.release());
    }
    expect(await queue.findByText(ownerNextStep)).toBeVisible();
    expect(queue.getByText(serviceRequestMessages.en.approvalRevoked)).toBeVisible();
    expect(queue.queryByRole('button', { name: 'View request' })).toBeNull();
    expect(queue.queryByText(serviceRequestMessages.en.withdrawn)).toBeNull();

    await fixture.user.click(queue.getByRole('button', { name: serviceRequestMessages.en.refresh }));
    await waitFor(() => expect(queue.queryByText(serviceRequestMessages.en.approvalRevoked)).toBeNull());
    expect(await queue.findByText(serviceRequestMessages.en.withdrawn)).toBeVisible();
    expect(queue.queryByRole('button', { name: 'View request' })).toBeNull();
    expect(fixture.calls).toHaveLength(1);
  });

  it.each([
    ['missing request', null],
    ['different employee', { employeeId: otherAccount }],
    ['different owner', { ownerId: otherAccount }],
    ['different publication', { publicationId: '66000000-1111-4111-a111-111111111112' }],
    ['previous approval', { status: 'approved', confirmation: 'confirmed' }],
    ['unchanged version', { version: '55000000-1111-4111-a111-111111111111' }],
  ] as const)('offers no request shortcut after a revocation with a %s', async (_, change) => {
    const selected = approved();
    const fixture = renderRequests('received', [selected]);
    const dialog = within(await openDialog(fixture, selected.id, receivedHeading, ownerAction));
    fixture.decision.mockImplementationOnce(() => {
      fixture.response.received = change ? [{ ...revoked(selected), ...change }] : [];
      return new HttpResponse(null, { status: 204 });
    });
    await fixture.user.click(dialog.getByRole('button', { name: ownerAction }));
    const queue = within(await screen.findByRole('region', { name: receivedHeading }));
    expect(await queue.findByText(serviceRequestMessages.en.approvalRevoked)).toBeVisible();
    expect(queue.queryByRole('button', { name: 'View request' })).toBeNull();
    expect(fixture.calls).toHaveLength(1);
  });

  it('never redirects a subsequent decision result to a previous revocation', async () => {
    const selected = approved();
    const next = approved({ id: '44000000-1111-4111-a111-111111111112' });
    const pending = request({ id: '44000000-1111-4111-a111-111111111113' });
    const fixture = renderRequests('received', [selected, next, pending]);
    const firstDialog = within(await openDialog(fixture, selected.id, receivedHeading, ownerAction));
    fixture.decision.mockImplementationOnce(() => {
      fixture.response.received = [revoked(selected), next, pending];
      return new HttpResponse(null, { status: 204 });
    });
    await fixture.user.click(firstDialog.getByRole('button', { name: ownerAction }));
    const queue = within(await screen.findByRole('region', { name: receivedHeading }));
    expect(await queue.findByRole('button', { name: 'View request' })).toBeVisible();

    const secondDialog = within(await openDialog(fixture, next.id, receivedHeading, ownerAction));
    fixture.decision.mockImplementationOnce(() => new HttpResponse(null, { status: 204 }));
    await fixture.user.click(secondDialog.getByRole('button', { name: ownerAction }));
    expect(await queue.findByText(serviceRequestMessages.en.approvalRevoked)).toBeVisible();
    expect(queue.queryByRole('button', { name: 'View request' })).toBeNull();

    const thirdDialog = within(await openDialog(fixture, pending.id, receivedHeading, 'Deny'));
    await fixture.user.click(thirdDialog.getByRole('button', { name: 'Deny' }));
    expect(await queue.findByText(serviceRequestMessages.en.requestDenied)).toBeVisible();
    expect(queue.queryByRole('button', { name: 'View request' })).toBeNull();
    expect(fixture.calls).toMatchObject([
      { id: selected.id, action: 'revoke' },
      { id: next.id, action: 'revoke' },
      { id: pending.id, action: 'deny' },
    ]);
  });

  it('fails closed for missing, malformed and stale capability fields', async () => {
    const positive = approved({ confirmation: 'returnToApp' });
    const unsuitable = [
      { canRevokeApproval: undefined }, { canRevokeApproval: null }, { canRevokeApproval: false }, { canRevokeApproval: 'true' },
      { status: 'pending' }, { status: 'denied' }, { status: 'withdrawn' }, { status: 'expired' },
      { expiresAt: new Date(Date.now() - 1_000).toISOString() }, { withdrawalCheck: 'pending' },
    ].map((fields, index) => ({ ...positive, id: `44000000-1111-4111-a111-${111111111120 + index}`, ...fields })) as ServiceRequestDto[];
    const fixture = renderRequests('received', [positive, ...unsuitable]);
    for (const row of [positive, ...unsuitable]) {
      const disclosure = await summary(receivedHeading, row.id);
      await fixture.user.click(disclosure);
      expect(Boolean(within(disclosure.parentElement!).queryByRole('button', { name: ownerAction }))).toBe(row === positive);
    }
    expect(fixture.calls).toEqual([]);
  });

  it('keeps employee withdrawal distinct even if a sent request incorrectly advertises the owner capability', async () => {
    const row = approved();
    const fixture = renderRequests('sent', [row]);
    const disclosure = await summary(sentHeading, row.id);
    await fixture.user.click(disclosure);
    expect(within(disclosure.parentElement!).queryByRole('button', { name: ownerAction })).toBeNull();
    expect(within(disclosure.parentElement!).getByRole('button', { name: serviceRequestMessages.en.withdraw })).toBeVisible();
    expect(fixture.calls).toEqual([]);
  });

  it.each([
    { version: newerVersion }, { canRevokeApproval: undefined }, { offlineAccess: true }, { clientId: 'changed-app' },
    { publicationId: '66000000-1111-4111-a111-111111111112' },
    { employeeId: otherAccount }, { employeeName: 'Sam Renamed' }, { spaceName: 'Operations Renamed' },
    { confirmation: 'returnToApp' }, { status: 'withdrawn' }, { expiresAt: new Date(Date.now() - 1_000).toISOString() },
  ] satisfies Partial<ServiceRequestDto>[])('revalidates the selected approval before posting (%j)', async fields => {
    const row = approved();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, ownerAction));
    fixture.response.received = [{ ...row, ...fields }];
    await fixture.user.click(dialog.getByRole('button', { name: ownerAction }));
    expect(await screen.findByText(serviceRequestMessages.en.changed)).toBeVisible();
    expect(fixture.calls).toEqual([]);
  });

  it('holds an acknowledged revocation against a delayed approval or a substituted result until the original terminal read', async () => {
    const row = approved({ connectionAttemptRecorded: true });
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, ownerAction));
    fixture.decision.mockImplementationOnce(() => new HttpResponse(null, { status: 204 }));
    await fixture.user.click(dialog.getByRole('button', { name: ownerAction }));
    expect(await screen.findByText(serviceRequestMessages.en.approvalRevoked)).toBeVisible();
    let result = await summary(receivedHeading, row.id);
    expect(result).toHaveTextContent(serviceRequestMessages.en.revocationAwaitingRead);
    expect(result).not.toHaveTextContent('Approved');
    expect(result).not.toHaveTextContent(confirmationRecorded);
    await fixture.user.click(result);
    expect(within(result.parentElement!).queryByRole('button', { name: ownerAction })).toBeNull();
    fixture.response.received = [{ ...revoked(row), employeeId: otherAccount, employeeName: 'Substitute' }];
    await fixture.user.click(screen.getByRole('button', { name: serviceRequestMessages.en.refresh }));
    result = await summary(receivedHeading, row.id);
    expect(result).toHaveTextContent(serviceRequestMessages.en.revocationAwaitingRead);
    expect(result).not.toHaveTextContent('Substitute');
    expect(result).not.toHaveTextContent('Withdrawn');
    fixture.response.received = [
      { ...revoked(row), employeeName: 'Sam Renamed', spaceName: 'Operations Renamed' },
      approved({ id: '44000000-1111-4111-a111-111111111113' }),
    ];
    await fixture.user.click(screen.getByRole('button', { name: serviceRequestMessages.en.refresh }));
    result = await waitFor(async () => {
      const current = await summary(receivedHeading, row.id);
      expect(current).toHaveTextContent('Withdrawn');
      expect(current).toHaveTextContent('Sam Renamed');
      expect(current).toHaveTextContent('Operations Renamed');
      return current;
    });
    await fixture.user.click(result);
    expect(within(result.parentElement!).getByText(serviceRequestMessages.en.withdrawalPending)).toBeVisible();
    expect(fixture.calls).toHaveLength(1);
  });

  it('hides an approval after an unknown POST result and reconciles only by a fresh read', async () => {
    const row = approved();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, ownerAction));
    fixture.decision.mockImplementationOnce(() => {
      fixture.response.received = [{ ...revoked(row), employeeId: otherAccount, employeeName: 'Substitute' }];
      return HttpResponse.error();
    });
    await fixture.user.click(dialog.getByRole('button', { name: ownerAction }));
    const queue = within(await screen.findByRole('region', { name: receivedHeading }));
    expect(await queue.findByText(serviceRequestMessages.en.writeFailed)).toBeVisible();
    expect(queue.queryByText('Approved')).toBeNull();
    expect(queue.queryByText(serviceRequestMessages.en.approvalRevoked)).toBeNull();
    expect(queue.queryByRole('button', { name: 'View request' })).toBeNull();
    expect(fixture.calls).toHaveLength(1);
    expect(fixture.reads).toHaveBeenCalledTimes(2);
    await fixture.user.click(queue.getByRole('button', { name: serviceRequestMessages.en.refresh }));
    let result = await summary(receivedHeading, row.id);
    expect(result).toHaveTextContent(serviceRequestMessages.en.revocationAwaitingRead);
    expect(result).not.toHaveTextContent('Substitute');
    expect(result).not.toHaveTextContent('Withdrawn');
    fixture.response.received = [{ ...revoked(row), employeeName: 'Sam Renamed', spaceName: 'Operations Renamed' }];
    await fixture.user.click(queue.getByRole('button', { name: serviceRequestMessages.en.refresh }));
    result = await waitFor(async () => {
      const current = await summary(receivedHeading, row.id);
      expect(current).toHaveTextContent('Withdrawn');
      expect(current).toHaveTextContent('Sam Renamed');
      expect(current).toHaveTextContent('Operations Renamed');
      return current;
    });
    await fixture.user.click(result);
    expect(within(result.parentElement!).getByText(serviceRequestMessages.en.withdrawalPending)).toBeVisible();
    expect(fixture.calls).toHaveLength(1);
    expect(fixture.reads).toHaveBeenCalledTimes(4);
    expect(queue.queryByText(serviceRequestMessages.en.approvalRevoked)).toBeNull();
  });
});

describe('recorded connection attempt in the request inbox', () => {
  it.each(['sent', 'received'] as const)('shows only positive evidence for the exact confirmed %s request in all languages', async role => {
    const positive = request({ status: 'approved', confirmation: 'confirmed', connectionAttemptRecorded: true });
    const cases = [
      { connectionAttemptRecorded: undefined }, { connectionAttemptRecorded: null },
      { connectionAttemptRecorded: false }, { connectionAttemptRecorded: 'true' },
      { status: 'pending' }, { status: 'denied' }, { status: 'withdrawn' }, { status: 'expired' },
      { expiresAt: new Date(Date.now() - 1_000).toISOString() },
      { confirmation: 'returnToApp' }, { confirmation: 'otherConfirmed' }, { confirmation: 'unavailable' },
      { confirmation: null }, { withdrawalCheck: 'pending' },
    ];
    const heading = role === 'sent' ? sentHeading : receivedHeading;
    const messageKey = role === 'sent' ? 'employeeConnectionAttemptRecorded' : 'ownerConnectionAttemptRecorded';
    const fixture = renderRequests(role, [positive]);
    const others = cases.map((fields, index) => ({
      ...positive, id: `44000000-1111-4111-a111-${String(111111111120 + index)}`, ...fields,
    }));
    // Include unknown field values as a future or malformed server response.
    fixture.reads.mockImplementation(() => HttpResponse.json({ ...fixture.response, [role]: [positive, ...others] }));
    const card = await summary(heading, positive.id);
    expect(within(card).getByText(confirmationRecorded)).toBeVisible();
    for (const locale of ['en', 'ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const messages = serviceRequestMessages[locale];
      expect(within(card).getByText(messages[messageKey])).toBeVisible();
      expect(screen.getAllByText(messages[messageKey])).toHaveLength(1);
      expect(within(card).getByText(messages.confirmationRecorded)).toBeVisible();
    }
    expect(fixture.calls).toEqual([]);
  });

  it.each(['sent', 'received'] as const)('hides %s evidence while checking, on registration change, and for a replaced approval', async role => {
    const row = request({ status: 'approved', confirmation: 'confirmed', connectionAttemptRecorded: true });
    const fixture = renderRequests(role, [row]);
    const heading = role === 'sent' ? sentHeading : receivedHeading;
    const message = serviceRequestMessages.en[role === 'sent' ? 'employeeConnectionAttemptRecorded' : 'ownerConnectionAttemptRecorded'];
    expect(within(await summary(heading, row.id)).getByText(message)).toBeVisible();
    const held = deferred();
    fixture.reads.mockImplementation(async () => {
      await held.pending;
      return HttpResponse.json(fixture.response);
    });
    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    expect(await screen.findByText('Checking service requests…')).toBeVisible();
    expect(screen.queryByText(message)).toBeNull();
    fixture.response.registrationChanged = true;
    held.release();
    expect(await summary(heading, row.id)).toHaveTextContent('Approved');
    expect(screen.queryByText(message)).toBeNull();
    fixture.response.registrationChanged = false;
    fixture.response[role] = [{ ...row, version: '55000000-1111-4111-a111-111111111112', connectionAttemptRecorded: undefined }];
    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    expect(await summary(heading, row.id)).toHaveTextContent(confirmationRecorded);
    expect(screen.queryByText(message)).toBeNull();
    fixture.response[role] = [{ ...row, [role === 'sent' ? 'employeeId' : 'ownerId']: otherAccount }];
    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    expect(await screen.findByText('Could not verify service requests. Refresh to check again.')).toBeVisible();
    expect(screen.queryByText(message)).toBeNull();
    expect(fixture.calls).toEqual([]);
  });

  it('requires a new inbox read before showing a cached owner attempt on return to Access', async () => {
    const row = request({ status: 'approved', confirmation: 'confirmed', connectionAttemptRecorded: true });
    const fixture = renderRequests('received', [row]);
    const message = serviceRequestMessages.en.ownerConnectionAttemptRecorded;
    expect(within(await summary(receivedHeading, row.id)).getByText(message)).toBeVisible();
    const navigation = within(screen.getByRole('navigation', { name: 'Main' }));
    await fixture.user.click(navigation.getByRole('link', { name: 'Activity' }));
    await waitFor(() => expect(screen.queryByRole('region', { name: receivedHeading })).toBeNull());
    fixture.client.setQueryData(serviceRequestsKey(owner), { ...fixture.response });
    fixture.response.received = [{ ...row, connectionAttemptRecorded: undefined }];
    const held = deferred();
    fixture.reads.mockImplementation(async () => {
      await held.pending;
      return HttpResponse.json(fixture.response);
    });
    await fixture.user.click(navigation.getByRole('link', { name: 'Access' }));
    await waitFor(() => expect(fixture.client.isFetching({ queryKey: serviceRequestsKey(owner) })).toBeGreaterThan(0));
    expect(fixture.client.getQueryData<ServiceRequestsDto>(serviceRequestsKey(owner))?.received[0].connectionAttemptRecorded).toBe(true);
    expect(screen.queryByText(message)).toBeNull();
    held.release();
    expect(await summary(receivedHeading, row.id)).toHaveTextContent(confirmationRecorded);
    expect(screen.queryByText(message)).toBeNull();
  });

  it('removes recorded evidence as the request deadline passes without another inbox read', async () => {
    const row = request({ status: 'approved', confirmation: 'confirmed', connectionAttemptRecorded: true });
    const fixture = renderRequests('sent', [row]);
    const message = serviceRequestMessages.en.employeeConnectionAttemptRecorded;
    const card = await summary(sentHeading, row.id);
    expect(within(card).getByText(message)).toBeVisible();
    const reads = fixture.reads.mock.calls.length;
    vi.spyOn(Date, 'now').mockReturnValue(Date.parse(row.expiresAt));
    await waitFor(() => expect(card).toHaveTextContent('Expired'), { timeout: 2_000 });
    expect(screen.queryByText(message)).toBeNull();
    expect(fixture.reads).toHaveBeenCalledTimes(reads);
  });

  it.each([
    ['sent', sentHeading, 'Withdraw request'], ['received', receivedHeading, 'Revoke approval'],
  ] as const)('keeps a %s access confirmed until revoked after the request deadline', async (role, heading, action) => {
    const expiresAt = new Date(Date.now() + 3_600_000).toISOString();
    const lasting = request({ status: 'approved', confirmation: 'confirmed', accessUntilRevoked: true,
      connectionAttemptRecorded: true, canRevokeApproval: true, expiresAt });
    const dated = request({ id: '44000000-1111-4111-a111-111111111112', name: 'Release notes', status: 'approved',
      confirmation: 'confirmed', canRevokeApproval: true, expiresAt });
    const fixture = renderRequests(role, [lasting, dated]);
    const row = await summary(heading, lasting.id);
    const earlier = await summary(heading, dated.id);
    await fixture.user.click(row);
    const card = within(row.parentElement!);
    for (const locale of ['ru', 'es', 'en'] as const) {
      act(() => setLanguage(locale));
      const label = card.getByText(serviceRequestMessages[locale].expiresAt).nextElementSibling!;
      expect(label).toHaveTextContent(serviceRequestMessages[locale].accessUntilRevoked);
      expect(label.querySelector('time')).toBeNull();
    }

    vi.spyOn(Date, 'now').mockReturnValue(Date.parse(expiresAt) + 30 * 86_400_000);
    await waitFor(() => expect(earlier).toHaveTextContent('Expired'), { timeout: 2_000 });
    expect(row).not.toHaveTextContent('Expired');
    expect(row).toHaveTextContent(confirmationRecorded);
    expect(card.getByRole('button', { name: action })).toBeVisible();
  });

  it('ignores an unlimited access flag on a request that is not approved', async () => {
    const row = request({ accessUntilRevoked: true });
    renderRequests('sent', [row]);
    const card = await summary(sentHeading, row.id);
    vi.spyOn(Date, 'now').mockReturnValue(Date.parse(row.expiresAt));
    await waitFor(() => expect(card).toHaveTextContent('Expired'), { timeout: 2_000 });
  });

  it('suppresses the sent attempt after withdrawal even if the inbox returns the old approval', async () => {
    const row = request({ status: 'approved', confirmation: 'confirmed', connectionAttemptRecorded: true });
    const fixture = renderRequests('sent', [row]);
    const message = serviceRequestMessages.en.employeeConnectionAttemptRecorded;
    expect(within(await summary(sentHeading, row.id)).getByText(message)).toBeVisible();
    fixture.decision.mockImplementation(() => new HttpResponse(null, { status: 204 }));
    const dialog = within(await openDialog(fixture, row.id, sentHeading, 'Withdraw request'));
    await fixture.user.click(dialog.getByRole('button', { name: 'Withdraw request' }));
    expect(await screen.findByText('Request withdrawn.')).toBeVisible();
    expect(await screen.findByText(serviceRequestMessages.en.changed)).toBeVisible();
    expect(screen.queryByText(message)).toBeNull();
    fixture.response.sent = [{ ...row, status: 'withdrawn', version: '55000000-1111-4111-a111-111111111112',
      confirmation: null, withdrawalCheck: 'completed' }];
    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    const closed = await summary(sentHeading, row.id);
    expect(closed).toHaveTextContent('Withdrawn');
    expect(screen.queryByText(message)).toBeNull();
    await fixture.user.click(closed);
    expect(within(closed.parentElement!).getByText(serviceRequestMessages.en.withdrawalCompleted)).toBeVisible();
  });
});

describe('withdrawal check in the original request details', () => {
  it.each(['sent', 'received'] as const)('shows each check independently in the %s history across languages', async role => {
    const checks = ['no_grants', 'pending', 'incomplete', 'completed'] as const;
    const messages = ['withdrawalNoGrants', 'withdrawalPending', 'withdrawalIncomplete', 'withdrawalCompleted'] as const;
    const rows = checks.map((withdrawalCheck, index) => request({
      id: `44000000-1111-4111-a111-11111111111${index}`, status: 'withdrawn', withdrawalCheck,
    }));
    const later = request({ id: '44000000-1111-4111-a111-111111111119', status: 'approved' });
    const fixture = renderRequests(role, [...rows, later]);
    const heading = role === 'sent' ? sentHeading : receivedHeading;
    for (const [index, row] of rows.entries()) {
      const disclosure = await summary(heading, row.id);
      const details = within(disclosure.parentElement!);
      expect(disclosure).toHaveTextContent('Withdrawn');
      expect(disclosure).not.toHaveTextContent('Check after withdrawal');
      expect(details.getByText('Check after withdrawal')).not.toBeVisible();
      await fixture.user.click(disclosure);
      for (const locale of ['en', 'ru', 'es'] as const) {
        act(() => setLanguage(locale));
        const text = serviceRequestMessages[locale];
        expect(details.getByText(text.withdrawalCheck)).toBeVisible();
        expect(details.getByText(text[messages[index]])).toBeVisible();
        expect(disclosure).toHaveTextContent(text.withdrawn);
      }
      act(() => setLanguage('en'));
    }
    const laterSummary = await summary(heading, later.id);
    await fixture.user.click(laterSummary);
    expect(within(laterSummary.parentElement!).queryByText('Check after withdrawal')).toBeNull();
    expect(fixture.calls).toEqual([]);
  });

  it.each(['sent', 'received'] as const)('ignores old or contradictory %s responses without hiding request history', async role => {
    const cases: Partial<ServiceRequestDto>[] = [
      { status: 'withdrawn' },
      { status: 'withdrawn', withdrawalCheck: 'unknown' },
      { status: 'withdrawn', withdrawalCheck: 'constructor' },
      { status: 'withdrawn', withdrawalCheck: 'completed', confirmation: 'confirmed' },
      { status: 'approved', withdrawalCheck: 'completed' },
      { status: 'approved', withdrawalCheck: 'completed', confirmation: 'returnToApp' },
      { status: 'approved', withdrawalCheck: 'pending', confirmation: 'confirmed' },
    ];
    const rows = cases.map((fields, index) => request({
      id: `44000000-1111-4111-a111-11111111111${index}`, ...fields,
    }));
    const fixture = renderRequests(role, rows);
    for (const row of rows) {
      const disclosure = await summary(role === 'sent' ? sentHeading : receivedHeading, row.id);
      await fixture.user.click(disclosure);
      const details = within(disclosure.parentElement!);
      expect(details.queryByText('Check after withdrawal')).toBeNull();
      expect(details.queryByText(serviceRequestMessages.en.employeeReturnToApp)).toBeNull();
      expect(details.queryByText(serviceRequestMessages.en.ownerReturnToApp)).toBeNull();
      expect(details.queryByText(serviceRequestMessages.en.confirmationRecorded)).toBeNull();
    }
    expect(fixture.calls).toEqual([]);
  });

  it.each(['sent', 'received'] as const)('does not reuse a %s check after switching accounts', async role => {
    const row = request({ status: 'withdrawn', withdrawalCheck: 'completed' });
    const fixture = renderRequests(role, [row]);
    const heading = role === 'sent' ? sentHeading : receivedHeading;
    await fixture.user.click(await summary(heading, row.id));
    expect(screen.getByText('Hub has completed its check for this request. The app may still have responses it already received.')).toBeVisible();
    fixture.changeAccount(otherAccount);
    fixture.response.accountId = otherAccount;
    fixture.response[role] = [request({
      ...row, [role === 'sent' ? 'employeeId' : 'ownerId']: otherAccount,
      withdrawalCheck: undefined,
    })];
    await act(() => fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
    const disclosure = await summary(heading, row.id);
    await fixture.user.click(disclosure);
    expect(screen.queryByText('Check after withdrawal')).toBeNull();
    expect(fixture.calls).toEqual([]);
  });

  it('suppresses conflicting receipt evidence for the sent request', async () => {
    const row = request({ status: 'approved' });
    const withdrawn = { ...row, status: 'withdrawn' as const, withdrawalCheck: 'completed' };
    const fixture = renderRequests('sent', [withdrawn]);
    await act(async () => {
      fixture.client.setQueryData(withdrawalReceiptsKey(employee), [row]);
    });
    const disclosure = await summary(sentHeading, withdrawn.id);
    await fixture.user.click(disclosure);
    expect(disclosure).toHaveTextContent('Withdrawn');
    expect(screen.queryByText('Check after withdrawal')).toBeNull();
  });

  it.each(['sent', 'received'] as const)('hides %s results during refresh and when registration or inbox verification fails', async role => {
    const row = request({ status: 'withdrawn', withdrawalCheck: 'completed' });
    const fixture = renderRequests(role, [row]);
    const heading = role === 'sent' ? sentHeading : receivedHeading;
    const disclosure = await summary(heading, row.id);
    await fixture.user.click(disclosure);
    expect(screen.getByText('Hub has completed its check for this request. The app may still have responses it already received.')).toBeVisible();
    const read = deferred();
    fixture.reads.mockImplementation(async () => {
      await read.pending;
      return HttpResponse.json(fixture.response);
    });
    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    expect(await screen.findByText('Checking service requests…')).toBeVisible();
    expect(screen.queryByText('Check after withdrawal')).toBeNull();
    fixture.response.registrationChanged = true;
    read.release();
    await fixture.user.click(await summary(heading, row.id));
    expect(screen.queryByText('Check after withdrawal')).toBeNull();
    fixture.reads.mockImplementation(() => new HttpResponse(null, { status: 503 }));
    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    expect(await screen.findByText('Could not verify service requests. Refresh to check again.')).toBeVisible();
    expect(screen.queryByText('Check after withdrawal')).toBeNull();
    expect(fixture.calls).toEqual([]);
  });
});

describe('employee and owner service requests', () => {
  it.each(['sent', 'received'] as const)('distinguishes visually identical %s publications before opening a request', async role => {
    const first = request({ name: 'Release Rollback', organizationName: 'José' });
    const second = request({
      ...first, id: '44000000-1111-4111-a111-111111111112', publicationId: '66000000-1111-4111-a111-111111111112',
      name: 'Release  Rollback', organizationName: 'Jose\u0301', spaceName: 'Team\u200e Operations', clientName: 'Synthetic  Console',
    });
    const other = request({
      ...first, id: '44000000-1111-4111-a111-111111111113', spaceName: 'Another Space',
    });
    const fixture = renderRequests(role, [first, other, second]);
    const heading = role === 'sent' ? sentHeading : receivedHeading;
    for (const row of [first, second]) {
      const item = await summary(heading, row.id);
      expect(item.parentElement).not.toHaveAttribute('open');
      expect(within(item).getByText(row.id)).toBeVisible();
      expect(item).toHaveTextContent(serviceRequestMessages.en.publication);
      expect(within(item).getByText(row.publicationId)).toBeVisible();
      expect(item).not.toHaveTextContent(row === first ? second.publicationId : first.publicationId);
      expect(item).not.toHaveTextContent(row.clientId);
    }
    const distinct = await summary(heading, other.id);
    expect(distinct).not.toHaveTextContent(other.id);
    expect(distinct).not.toHaveTextContent(other.publicationId);
    fixture.response[role] = [{ ...second, publicationId: first.publicationId }, first];
    await fixture.user.click(screen.getByRole('button', { name: serviceRequestMessages.en.refresh }));
    await waitFor(() => {
      const pane = screen.getByRole('region', { name: heading });
      expect(Array.from(pane.querySelectorAll('[data-request-id]'), item => item.getAttribute('data-request-id')))
        .toEqual([second.id, first.id]);
    });
    for (const row of [first, second]) {
      const item = await summary(heading, row.id);
      expect(item).toHaveTextContent(row.id);
      expect(item).not.toHaveTextContent(serviceRequestMessages.en.publication);
    }
    expect(fixture.calls).toEqual([]);
  });

  it.each([
    ['sent', sentHeading, false],
    ['sent', sentHeading, true],
    ['received', receivedHeading, false],
    ['received', receivedHeading, true],
  ] as const)('reveals the complete %s request reference in expanded facts (%s, same-name entries: %s)', async (role, heading, repeated) => {
    const first = request({ callbackNumber: 1 });
    const second = request({
      id: '44000000-1111-4111-a111-111111111112',
      publicationId: '66000000-1111-4111-a111-111111111112',
      callbackNumber: 2,
    });
    const rows = repeated ? [second, first] : [first];
    const fixture = renderRequests(role, rows);
    const pane = await screen.findByRole('region', { name: heading });
    expect(Array.from(pane.querySelectorAll('[data-request-id]'), element => element.getAttribute('data-request-id')))
      .toEqual(rows.map(row => row.id));
    for (const row of rows) {
      const disclosure = await summary(heading, row.id);
      const details = disclosure.parentElement!;
      expect(details).not.toHaveAttribute('open');
      if (repeated) {
        expect(disclosure).toHaveTextContent(row.id);
        expect(disclosure).toHaveTextContent(row.publicationId);
      } else {
        expect(disclosure).not.toHaveTextContent(row.id);
        expect(disclosure).not.toHaveTextContent(row.publicationId);
      }
      await fixture.user.click(disclosure);
      expect(details).toHaveAttribute('open');
      const facts = within(details.querySelector('dl')!);
      for (const locale of ['en', 'ru', 'es'] as const) {
        act(() => setLanguage(locale));
        const labels = serviceRequestMessages[locale];
        const reference = facts.getByText(labels.requestReference, { selector: 'dt' }).nextElementSibling;
        expect(reference).toBeVisible();
        expect(reference?.querySelector('code')?.textContent).toBe(row.id);
        expect(reference?.querySelector('code')).toHaveClass('wrap-anywhere');
        expect(facts.getByText(labels.publication, { selector: 'dt' }).nextElementSibling).toHaveTextContent(row.publicationId);
        expect(facts.getByText(labels.callbackNumber, { selector: 'dt' }).nextElementSibling).toHaveTextContent(String(row.callbackNumber));
        expect(facts.getByText(labels.client, { selector: 'dt' }).nextElementSibling).toHaveTextContent(row.clientId);
        expectRequestTimes(facts, row, locale);
      }
      expect(screen.queryByRole('dialog')).toBeNull();
      await fixture.user.click(disclosure);
      expect(details).not.toHaveAttribute('open');
      act(() => setLanguage('en'));
    }
    expect(fixture.calls).toEqual([]);
  });

  it('scopes empty personal grants next to a confirmed employee request and links to sharing', async () => {
    const row = request({ status: 'approved', confirmation: 'confirmed' });
    const fixture = renderRequests('received', [row]);
    server.use(
      http.get('/api/grants', () => HttpResponse.json([])),
      http.get('/api/organization-sharing', () => HttpResponse.json({
        accountId: owner, organizations: [], ownedSpaces: [], sent: [], received: [],
      })),
    );

    expect(await screen.findByText(confirmationRecorded)).toBeVisible();
    expect(await screen.findByText('No personal permissions yet')).toBeVisible();
    expect(screen.queryByText('No permissions yet')).not.toBeInTheDocument();
    for (const [language, personal, hint, link] of [
      ['en', 'No personal permissions yet', /personal Space.*approve a request/,
        'Manage employee access in Team sharing'],
      ['ru', 'Личных разрешений пока нет', /личного Пространства.*одобрите заявку/,
        'Управлять доступом сотрудника в разделе «Общий доступ»'],
      ['es', 'Aún no hay permisos personales', /Espacio personal.*apruebes una solicitud/,
        'Administrar el acceso del empleado en Acceso del equipo'],
    ] as const) {
      act(() => setLanguage(language));
      expect(screen.getByText(personal)).toBeVisible();
      expect(screen.getByText(hint)).toBeVisible();
      expect(screen.getByRole('link', { name: link })).toHaveAttribute('href', '/app/account/sharing');
    }
    act(() => setLanguage('en'));
    await fixture.user.click(screen.getByRole('link', { name: 'Manage employee access in Team sharing' }));
    expect(fixture.router.history.location.pathname).toBe('/app/account/sharing');
    expect(await screen.findByRole('heading', { name: 'Team sharing' })).toBeVisible();
  });

  it.each([403, 404])('preserves the personal permissions empty state without organizational access (%i)', async (status) => {
    const fixture = renderRequests('received', []);
    fixture.reads.mockReturnValue(new HttpResponse(null, { status }));
    server.use(http.get('/api/grants', () => HttpResponse.json([])));
    expect(await screen.findByText('No personal permissions yet')).toBeVisible();
    await waitFor(() => expect(fixture.reads).toHaveBeenCalledOnce());
    if (status === 403) {
      expect(await screen.findByRole('link', { name: 'Continue with work sign-in' })).toBeVisible();
    } else {
      expect(screen.queryByRole('region', { name: receivedHeading })).not.toBeInTheDocument();
    }
    expect(screen.queryByRole('link', { name: 'Manage employee access in Team sharing' })).not.toBeInTheDocument();
  });

  it('lets the owner retry the initial account read without losing the personal grants', async () => {
    const row = request();
    const fixture = renderRequests('received', [row], true);
    const account = vi.fn()
      .mockReturnValueOnce(new HttpResponse(null, { status: 503 }))
      .mockReturnValueOnce(new HttpResponse(null, { status: 503 }))
      .mockImplementation(() => HttpResponse.json({
        userId: owner, primaryEmail: 'fixture@example.test', displayName: null,
        providers: [], pendingEmailChange: null,
      }));
    const grants = vi.fn(() => HttpResponse.json([{
      id: 'personal-grant', consumerId: 'personal-app', mcpServerId: 'personal-server',
      agentName: 'Personal App', serverName: 'Personal Server',
      status: 'Active', approvedAt: '2026-07-14T13:12:13Z', revokedAt: null,
    }]));
    server.use(http.get('/api/auth/me', account), http.get('/api/grants', grants));

    const personal = await screen.findByRole('link', { name: 'Personal App' });
    await waitFor(() => expect(account).toHaveBeenCalledTimes(2));
    const note = await screen.findByText('Could not check your account for service requests.');
    expect(note).toHaveRole('alert');
    expect(screen.queryByText(row.name)).not.toBeInTheDocument();
    expect(fixture.reads).not.toHaveBeenCalled();

    act(() => setLanguage('ru'));
    expect(screen.getByRole('button', { name: 'Повторить проверку учётной записи' })).toBeVisible();
    act(() => setLanguage('es'));
    expect(screen.getByRole('button', { name: 'Volver a verificar la cuenta' })).toBeVisible();
    act(() => setLanguage('en'));
    await fixture.user.click(screen.getByRole('button', { name: 'Retry account check' }));
    expect(await summary(receivedHeading, row.id)).toHaveTextContent(row.name);
    expect(screen.getByRole('link', { name: 'Personal App' })).toBe(personal);
    expect(account).toHaveBeenCalledTimes(3);
    expect(grants).toHaveBeenCalledOnce();
  });

  it('holds a withdrawal across Activity and back to Catalog, then honors its receipt on a stale read', async () => {
    const { user, row, post, reads, calls, client, response } = await holdWithdrawal();
    const result = deferred();
    try {
      const nav = within(screen.getByRole('navigation', { name: 'Main' }));
      await user.click(nav.getByRole('link', { name: 'Activity' }));
      await waitFor(() => expect(screen.queryByRole('region', { name: sentHeading })).toBeNull());
      await user.click(nav.getByRole('link', { name: 'Catalog' }));
      const sent = within(await screen.findByRole('region', { name: sentHeading }));
      expect(sent.queryByText(row.name)).toBeNull();
      const refresh = sent.getByRole('button', { name: 'Refresh requests' });
      expect(refresh).toHaveAttribute('aria-disabled', 'true');
      await user.click(refresh);
      expect(reads).toHaveBeenCalledTimes(2);
      reads.mockImplementationOnce(async () => {
        await result.pending;
        return HttpResponse.json(response);
      });
      await act(async () => post.release());
      await waitFor(() => expect(reads).toHaveBeenCalledTimes(3));
      expect(client.getQueryData(withdrawalReceiptsKey(employee))).toEqual([row]);
      expect(refresh).toHaveAttribute('aria-disabled', 'true');
      await act(async () => result.release());
      await user.click(await sent.findByText(row.name));
      expect(sent.queryByRole('button', { name: 'Withdraw request' })).toBeNull();
      expect(sent.queryByRole('button', { name: 'How to continue' })).toBeNull();
      expect(refresh).toHaveAttribute('aria-disabled', 'false');
      expect(reads).toHaveBeenCalledTimes(3);
      expect(calls).toHaveLength(1);
    } finally {
      post.release();
      result.release();
    }
  });

  it('keeps received decisions independent of the same account’s pending withdrawal', async () => {
    const fixture = await holdWithdrawal();
    const { user, calls, post, response } = fixture;
    const received = request({ id: 'aa000000-1111-4111-a111-111111111111', ownerId: employee, employeeId: otherAccount });
    response.received = [received];
    server.use(http.get('/api/grants', () => HttpResponse.json([])));
    try {
      const nav = within(screen.getByRole('navigation', { name: 'Main' }));
      await user.click(nav.getByRole('link', { name: 'Access' }));
      const dialog = within(await openDialog(fixture, received.id, receivedHeading, 'Deny'));
      fixture.decision.mockImplementationOnce(() => {
        response.received = [{ ...received, status: 'denied' }];
        return new HttpResponse(null, { status: 204 });
      });
      await user.click(dialog.getByRole('button', { name: 'Deny' }));
      expect(await screen.findByText('Denied')).toBeVisible();
      await user.click(nav.getByRole('link', { name: 'Catalog' }));
      expect(await screen.findByText('Checking and saving your decision…')).toBeVisible();
      await act(async () => post.release());
      expect(await screen.findByText(/this request changed/i)).toBeVisible();
      expect(calls.map(call => call.action)).toEqual(['withdraw', 'deny']);
    } finally {
      post.release();
    }
  });

  it('credits a late withdrawal only to the original employee while another account is active', async () => {
    const { changeAccount, response, client, user, post, row, calls } = await holdWithdrawal();
    async function switchTo(next: ServiceRequestDto) {
      changeAccount(next.employeeId);
      response.accountId = next.employeeId;
      response.sent = [next];
      await act(() => client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
      await user.click(await screen.findByText(next.name));
    }
    try {
      await switchTo({ ...row, employeeId: otherAccount, name: 'Other service' });
      expect(screen.getByRole('button', { name: 'Withdraw request' })).toBeEnabled();
      await act(async () => post.release());
      await waitFor(() => expect(client.getQueryData(withdrawalReceiptsKey(employee))).toEqual([row]));
      expect(client.getQueryData(withdrawalReceiptsKey(otherAccount))).toEqual([]);
      expect(screen.getByRole('button', { name: 'Withdraw request' })).toBeEnabled();
      await switchTo(row);
      expect(screen.queryByRole('button', { name: 'Withdraw request' })).toBeNull();
      expect(screen.queryByRole('button', { name: 'How to continue' })).toBeNull();
      expect(calls).toHaveLength(1);
    } finally {
      post.release();
    }
  });

  it('rejects a withdrawal receipt from before sign-out even when the employee signs in again', async () => {
    const updates = vi.spyOn(api.organizationSharing.serviceRequests, 'update');
    const { user, router, client, post, row } = await holdWithdrawal();
    try {
      server.use(http.post('/api/auth/signout', () => new HttpResponse(null, { status: 204 })));
      await user.click(screen.getByRole('button', { name: 'Sign out' }));
      await waitFor(() => expect(router.state.location.pathname).toBe('/signin'));
      await act(() => router.navigate({ to: '/catalog' }));
      await user.click(await screen.findByText(row.name));
      await act(async () => {
        post.release();
        await updates.mock.results[0].value;
      });
      expect(client.getQueryData(withdrawalReceiptsKey(employee))).toEqual([]);
      expect(screen.getByRole('button', { name: 'Withdraw request' })).toBeEnabled();
    } finally {
      post.release();
    }
  });

  it.each(['pending', 'approved'] as const)('withdraws a %s employee request even when ordinary catalog is denied', async (status) => {
    document.cookie = '__Host-XSRF-TOKEN=synthetic-csrf; path=/; Secure';
    const row = request({ status, offlineAccess: true, mode: 'localProfile' });
    const fixture = renderRequests('sent', [row]);
    const disclosure = await summary(sentHeading, row.id);
    await fixture.user.click(disclosure);
    const card = within(disclosure.parentElement!);
    expectRequestTimes(card, row, 'en');
    await fixture.user.click(card.getByRole('button', { name: 'Withdraw request' }));
    const dialog = within(await screen.findByRole('dialog'));

    expect(dialog.getByText(row.employeeName!)).toBeVisible();
    expect(dialog.getByText(row.ownerName!)).toBeVisible();
    expect(dialog.getByText(row.clientId)).toBeVisible();
    expect(dialog.getByText(row.organizationName)).toBeVisible();
    expect(dialog.getByText(row.spaceName)).toBeVisible();
    expect(dialog.getByText(row.publicationId)).toBeVisible();
    expect(dialog.getByText(row.revision)).toBeVisible();
    expect(dialog.getByText(row.resource)).toBeVisible();
    expect(dialog.getByText('Local execution through the publisher')).toBeVisible();
    expect(dialog.getByText('korat:mcp')).toBeVisible();
    expect(dialog.getByText('offline_access')).toBeVisible();
    expectRequestTimes(dialog, row, 'en');
    expect(fixture.calls).toEqual([]);

    await fixture.user.click(dialog.getByRole('button', { name: 'Withdraw request' }));
    expect(await screen.findByText('Request withdrawn.')).toBeVisible();
    expect(await summary(sentHeading, row.id)).toHaveTextContent('Withdrawn');
    expect(screen.getByText('Personal catalog unavailable. This account has no personal Space.')).toBeVisible();
    expect(screen.queryByRole('link', { name: 'Sign in' })).toBeNull();
    expect(fixture.calls).toEqual([{ id: row.id, action: 'withdraw',
      body: { accountId: employee, version: row.version }, csrf: 'synthetic-csrf' }]);
    expect(screen.queryByRole('button', { name: 'Withdraw request' })).toBeNull();
  });

  it('shows different employees for the same service without opening their requests', async () => {
    const first = request();
    const second = request({
      id: '44000000-1111-4111-a111-111111111112',
      employeeId: otherAccount,
      employeeName: 'ليلى Laila — ' + 'ДлинноеИмя'.repeat(12),
    });
    const fixture = renderRequests('received', [first, second]);
    for (const row of [first, second]) {
      const disclosure = await summary(receivedHeading, row.id);
      expect(disclosure.parentElement).not.toHaveAttribute('open');
      expect(disclosure).toHaveTextContent('Employee:');
      const name = within(disclosure).getByText(row.employeeName!);
      expect(name.tagName).toBe('BDI');
      expect(name).toHaveClass('wrap-anywhere');
      expect(name.textContent).toBe(row.employeeName);
      expect(disclosure).toHaveTextContent(row.id);
      expect(disclosure).not.toHaveTextContent(row.employeeId);
    }
    expect(fixture.calls).toEqual([]);
    expect(fixture.reads).toHaveBeenCalledOnce();
  });

  it('shows a single named requester but preserves its more detailed identity in the card', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const disclosure = await summary(receivedHeading, row.id);
    expect(disclosure).toHaveTextContent('Employee: Sam Example');
    expect(disclosure).not.toHaveTextContent(row.employeeId);
    expect(disclosure).not.toHaveTextContent(row.id);
    await fixture.user.click(disclosure);
    const employeeFact = within(disclosure.parentElement!).getByText('Employee', { selector: 'dt' }).nextElementSibling;
    expect(employeeFact).toHaveTextContent(row.employeeName!);
    expect(employeeFact).toHaveTextContent(row.employeeId);
  });

  it.each([null, '\u200b', '\u200d', '\u200e', '\u2067\u2069', '\u034f', '\u{e0100}'])('shows the exact employee ID when the visible name is unavailable (%j)', async (employeeName) => {
    const row = request({ employeeName });
    renderRequests('received', [row]);
    const disclosure = await summary(receivedHeading, row.id);
    expect(disclosure).toHaveTextContent('Employee:');
    expect(disclosure.querySelector('bdi:not([dir])')).toBeNull();
    expect(disclosure.querySelector('bdi[dir="ltr"]')).toHaveTextContent(row.employeeId);
    expect(disclosure).not.toHaveTextContent(row.id);
  });

  it.each(['\u200d', '\u200e', '\u2067\u2069', '\u{e0100}'])('preserves names with default-ignorable characters and disambiguates their visible matches (%j)', async (invisible) => {
    const first = request();
    const second = request({
      id: '44000000-1111-4111-a111-111111111112',
      employeeId: otherAccount, employeeName: `${first.employeeName}${invisible}`,
    });
    renderRequests('received', [first, second]);
    for (const row of [first, second]) {
      const disclosure = await summary(receivedHeading, row.id);
      expect(disclosure.querySelector('bdi:not([dir])')?.textContent).toBe(row.employeeName);
      expect(disclosure.querySelector('bdi[dir="ltr"]')).toHaveTextContent(row.employeeId);
      expect(disclosure).toHaveTextContent(row.id);
    }
  });

  it('distinguishes a visible name that matches another employee’s fallback ID', async () => {
    const unnamed = request({ employeeName: '\u200e\u200d' });
    const named = request({
      id: '44000000-1111-4111-a111-111111111112',
      employeeId: otherAccount, employeeName: `${unnamed.employeeId}\u200e`,
    });
    renderRequests('received', [unnamed, named]);
    const unnamedDisclosure = await summary(receivedHeading, unnamed.id);
    expect(unnamedDisclosure.querySelector('bdi:not([dir])')).toBeNull();
    expect(unnamedDisclosure.querySelector('bdi[dir="ltr"]')).toHaveTextContent(unnamed.employeeId);
    const namedDisclosure = await summary(receivedHeading, named.id);
    expect(namedDisclosure.querySelector('bdi:not([dir])')?.textContent).toBe(named.employeeName);
    expect(namedDisclosure.querySelector('bdi[dir="ltr"]')).toHaveTextContent(named.employeeId);
    expect(namedDisclosure).toHaveTextContent(named.id);
  });

  it('distinguishes visually matching names, while repeated requests by one account keep just the name', async () => {
    const first = request({ employeeName: 'Sam José\u200b' });
    const second = request({
      id: '44000000-1111-4111-a111-111111111112', employeeId: otherAccount, employeeName: ' Sam  Jose\u0301 ',
    });
    const third = request({
      id: '44000000-1111-4111-a111-111111111113', employeeName: 'Another Name',
    });
    const fourth = request({
      ...third, id: '44000000-1111-4111-a111-111111111114', employeeId: employee.replaceAll('-', ''),
    });
    renderRequests('received', [first, second, third, fourth]);

    for (const row of [first, second]) {
      const disclosure = await summary(receivedHeading, row.id);
      expect(disclosure.querySelector('bdi:not([dir])')?.textContent).toBe(row.employeeName);
      expect(disclosure.querySelector('bdi[dir="ltr"]')).toHaveTextContent(row.employeeId);
      expect(disclosure).toHaveTextContent(row.id);
    }
    for (const row of [third, fourth]) {
      const disclosure = await summary(receivedHeading, row.id);
      expect(disclosure).toHaveTextContent('Another Name');
      expect(disclosure).not.toHaveTextContent(row.employeeId);
      expect(disclosure).toHaveTextContent(row.id);
    }
  });

  it('keeps employee identity out of sent request summaries', async () => {
    const row = request();
    const fixture = renderRequests('sent', [row]);
    const disclosure = await summary(sentHeading, row.id);
    expect(disclosure).not.toHaveTextContent(row.employeeName!);
    expect(disclosure).not.toHaveTextContent(row.employeeId);
    expect(disclosure).not.toHaveTextContent('Employee:');
    await fixture.user.click(disclosure);
    expect(within(disclosure.parentElement!).getByText(row.employeeName!)).toBeVisible();
  });

  it('hides requester names while refreshing the owner account', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const disclosure = await summary(receivedHeading, row.id);
    expect(disclosure).toHaveTextContent(row.employeeName!);
    const accountRead = deferred();
    server.use(http.get('/api/auth/me', async () => {
      await accountRead.pending;
      return HttpResponse.json({ userId: owner, primaryEmail: 'fixture@example.test', displayName: null,
        providers: [], pendingEmailChange: null });
    }));
    try {
      act(() => { void fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
      await waitFor(() => expect(screen.queryByText(row.employeeName!)).not.toBeInTheDocument());
      expect(screen.queryByText(row.employeeId)).not.toBeInTheDocument();
      expect(fixture.calls).toEqual([]);
    } finally {
      await act(async () => accountRead.release());
    }
    expect(await summary(receivedHeading, row.id)).toHaveTextContent(row.employeeName!);
  });

  it('reviews an exact namesake by keyboard in three languages even when owner grants fail', async () => {
    const first = request({ callbackNumber: 1 });
    const second = request({
      id: '44000000-1111-4111-a111-111111111112',
      version: '55000000-1111-4111-a111-111111111112',
      employeeId: otherAccount,
      publicationId: '66000000-1111-4111-a111-111111111112',
      revision: '77000000-1111-4111-a111-111111111112',
      callbackNumber: 2,
    });
    const fixture = renderRequests('received', [first, second]);
    const disclosure = await summary(receivedHeading, second.id);
    expect(disclosure).toHaveTextContent(second.id);
    expect(disclosure).toHaveTextContent(second.organizationName);
    const firstDisclosure = await summary(receivedHeading, first.id);
    expect(firstDisclosure).toHaveTextContent(first.id);
    for (const [lang, label] of [['en', 'Employee'], ['ru', 'Сотрудник'], ['es', 'Empleado']] as const) {
      act(() => setLanguage(lang));
      expect(firstDisclosure).toHaveTextContent(`${label}: ${first.employeeName}`);
      expect(firstDisclosure).toHaveTextContent(first.employeeId);
      expect(firstDisclosure).not.toHaveTextContent(second.employeeId);
      expect(disclosure).toHaveTextContent(`${label}: ${second.employeeName}`);
      expect(disclosure).toHaveTextContent(second.employeeId);
      expect(disclosure).not.toHaveTextContent(first.employeeId);
    }
    act(() => setLanguage('en'));
    act(() => disclosure.focus());
    await fixture.user.keyboard('{Enter}');
    expect(within(disclosure.parentElement!).getByText('Callback number').nextElementSibling).toHaveTextContent('2');
    const approve = within(disclosure.parentElement!).getByRole('button', { name: 'Approve' });
    act(() => approve.focus());
    await fixture.user.keyboard('{Enter}');
    const modal = await screen.findByRole('dialog', { name: 'Approve the request for Runbooks?' });
    expect(modal).toHaveAccessibleDescription('This records your approval. The employee can see your decision in their service requests. Once they confirm access in the app, it lasts until it is revoked.');
    expect(within(modal).getByText('Request reference').nextElementSibling).toHaveTextContent(second.id);
    expect(within(modal).queryByText(first.id)).not.toBeInTheDocument();
    expect(within(modal).getByText(second.revision)).toBeVisible();
    expect(within(modal).getByText(second.employeeId)).toBeVisible();
    expect(within(modal).queryByText(first.employeeId)).toBeNull();
    expect(within(modal).getByText('Callback number').nextElementSibling).toHaveTextContent('2');
    expect(within(modal).queryByText(first.revision)).toBeNull();
    expect(within(modal).queryByText('offline_access')).toBeNull();
    expectRequestTimes(within(modal), second, 'en');
    const confirm = within(modal).getByRole('button', { name: 'Approve' });
    act(() => confirm.focus());

    act(() => setLanguage('ru'));
    expect(screen.getByRole('dialog', { name: 'Одобрить запрос к сервису «Runbooks»?' })).toBe(modal);
    expect(modal).toHaveAccessibleDescription('Одобрение сохранится. Сотрудник увидит ваше решение в списке своих запросов. Когда он подтвердит доступ в приложении, доступ будет действовать до отзыва.');
    expect(within(modal).getByText('Идентификатор запроса').nextElementSibling).toHaveTextContent(second.id);
    expect(within(modal).getByRole('button', { name: 'Одобрить' })).toBe(confirm);
    expect(within(modal).getByText('Номер адреса возврата').nextElementSibling).toHaveTextContent('2');
    expectRequestTimes(within(modal), second, 'ru');
    expect(confirm).toHaveFocus();
    act(() => setLanguage('es'));
    expect(screen.getByRole('dialog', { name: '¿Aprobar la solicitud para Runbooks?' })).toBe(modal);
    expect(modal).toHaveAccessibleDescription('Se guardará tu aprobación. El empleado podrá ver tu decisión en su lista de solicitudes. Cuando confirme el acceso en la aplicación, este durará hasta que se revoque.');
    expect(within(modal).getByText('Referencia de la solicitud').nextElementSibling).toHaveTextContent(second.id);
    expect(within(modal).getByRole('button', { name: 'Aprobar' })).toHaveFocus();
    expect(within(modal).getByText('Número de URL de retorno').nextElementSibling).toHaveTextContent('2');
    expectRequestTimes(within(modal), second, 'es');
    expect(within(modal).getByText(second.revision)).toBeVisible();

    fixture.decision.mockImplementationOnce(() => {
      fixture.response.received = [first, { ...second, status: 'approved', confirmation: 'returnToApp' }];
      return new HttpResponse(null, { status: 204 });
    });
    await fixture.user.keyboard('{Enter}');
    expect(await screen.findByText('Solicitud aprobada.')).toBeVisible();
    expect(await summary('Solicitudes de acceso a servicios', first.id)).toHaveTextContent('Pendiente');
    const approved = await summary('Solicitudes de acceso a servicios', second.id);
    expect(approved).toHaveTextContent('Aprobada');
    expect(within(approved).getByText('El empleado debe volver a iniciar la conexión desde la misma aplicación y, después, seleccionar y confirmar este servicio.')).toBeVisible();
    expect(within(approved.parentElement!).queryByRole('link', { hidden: true })).not.toBeInTheDocument();
    act(() => setLanguage('ru'));
    expect(within(approved).getByText('Сотруднику нужно заново начать подключение в том же приложении, затем выбрать и подтвердить этот сервис.')).toBeVisible();
    act(() => setLanguage('en'));
    expect(within(approved).getByText(ownerNextStep)).toBeVisible();
    expect(fixture.calls).toMatchObject([{ id: second.id, action: 'approve', body: { accountId: owner, version: second.version } }]);
  });

  it('carries the reference and confirmation of each same-service withdrawal into the dialog', async () => {
    const confirmed = request({ status: 'approved', confirmation: 'confirmed', offlineAccess: true });
    const other = request({
      ...confirmed,
      id: '44000000-1111-4111-a111-111111111112',
      version: '55000000-1111-4111-a111-111111111112',
      confirmation: 'otherConfirmed',
      offlineAccess: false,
    });
    const fixture = renderRequests('sent', [confirmed, other]);
    const firstSummary = await summary(sentHeading, confirmed.id);
    act(() => firstSummary.focus());
    await fixture.user.keyboard('{Enter}');
    const firstWithdraw = within(firstSummary.parentElement!).getByRole('button', { name: 'Withdraw request' });
    act(() => firstWithdraw.focus());
    await fixture.user.keyboard('{Enter}');
    const firstDialog = within(await screen.findByRole('dialog'));
    expect(firstDialog.getByText('Request reference').nextElementSibling).toHaveTextContent(confirmed.id);
    expect(firstDialog.getByText('App confirmation').nextElementSibling).toHaveTextContent(confirmationRecorded);
    expect(firstDialog.getByText('offline_access')).toBeVisible();

    await fixture.user.keyboard('{Escape}');
    await waitFor(() => expect(firstWithdraw).toHaveFocus());
    expect(fixture.calls).toEqual([]);

    const otherDialog = within(await openDialog(fixture, other.id, sentHeading, 'Withdraw request'));
    expect(otherDialog.getByText('Request reference').nextElementSibling).toHaveTextContent(other.id);
    expect(otherDialog.getByText('App confirmation').nextElementSibling).toHaveTextContent(otherRequestConfirmed);
    expect(otherDialog.queryByText(confirmed.id)).not.toBeInTheDocument();
    expect(otherDialog.queryByText('offline_access')).not.toBeInTheDocument();
    expect(otherDialog.queryByText(employeeNextStep)).not.toBeInTheDocument();

    act(() => setLanguage('ru'));
    expect(otherDialog.getByText('Идентификатор запроса').nextElementSibling).toHaveTextContent(other.id);
    expect(otherDialog.getByText('Подтверждение в приложении').nextElementSibling)
      .toHaveTextContent('В этом приложении уже подтверждён другой запрос к тому же сервису. Автоматической замены не будет.');
    act(() => setLanguage('es'));
    expect(otherDialog.getByText('Referencia de la solicitud').nextElementSibling).toHaveTextContent(other.id);
    expect(otherDialog.getByText('Confirmación en la aplicación').nextElementSibling)
      .toHaveTextContent('En esta aplicación ya se confirmó otra solicitud para el mismo servicio. No se sustituirá automáticamente.');
    act(() => setLanguage('en'));

    await fixture.user.click(otherDialog.getByRole('button', { name: 'Withdraw request' }));
    expect(await screen.findByText('Request withdrawn.')).toBeVisible();
    expect(await summary(sentHeading, confirmed.id)).toHaveTextContent(confirmationRecorded);
    expect(fixture.calls).toMatchObject([{ id: other.id, action: 'withdraw', body: { accountId: employee, version: other.version } }]);
  });

  it('tells the employee to start again in the same app and replaces that instruction after confirmation', async () => {
    const row = request({ status: 'approved', confirmation: 'returnToApp' });
    const fixture = renderRequests('sent', [row]);
    const approved = await summary(sentHeading, row.id);

    expect(approved).toHaveTextContent('Approved');
    expect(approved).toHaveTextContent(row.clientName);
    expect(within(approved).getByText(employeeNextStep)).toBeVisible();
    expect(within(approved.parentElement!).queryByRole('link', { hidden: true })).not.toBeInTheDocument();

    act(() => setLanguage('ru'));
    expect(within(approved).getByText('Заново начните подключение в том же приложении, затем выберите и подтвердите этот сервис.')).toBeVisible();
    act(() => setLanguage('es'));
    expect(within(approved).getByText('Vuelve a iniciar la conexión desde la misma aplicación. Luego selecciona y confirma este servicio.')).toBeVisible();

    act(() => setLanguage('en'));
    fixture.response.sent = [{ ...row, confirmation: 'confirmed' }];
    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    expect(await screen.findByText(confirmationRecorded)).toBeVisible();
    expect(screen.getByText(confirmedAppCheck)).toBeVisible();
    expect(screen.queryByText(employeeNextStep)).not.toBeInTheDocument();
    expect(fixture.calls).toEqual([]);
  });

  it.each([
    ['sent', sentHeading],
    ['received', receivedHeading],
  ] as const)('shows recorded confirmation with app-check guidance only for the employee (%s)', async (role, heading) => {
    const row = request({ status: 'approved', confirmation: 'confirmed' });
    const fixture = renderRequests(role, [row]);
    const approved = await summary(heading, row.id);

    expect(within(approved).getByText(confirmationRecorded)).toBeVisible();
    expect(approved).toHaveTextContent('Approved');
    await fixture.user.click(approved);
    const card = within(approved.parentElement!);
    expect(card.queryByText(/start the connection again|connected|application cannot connect/i)).not.toBeInTheDocument();
    expect(card.queryByRole('link')).not.toBeInTheDocument();
    if (role === 'sent') {
      expect(screen.getByText('Personal catalog unavailable. This account has no personal Space.')).toBeVisible();
      expect(card.getAllByRole('button')).toEqual([
        card.getByRole('button', { name: 'View service' }),
        card.getByRole('button', { name: 'Withdraw request' }),
      ]);
    } else {
      expect(card.queryByRole('button')).not.toBeInTheDocument();
    }

    for (const [language, recorded, appCheck] of [
      ['en', confirmationRecorded, confirmedAppCheck],
      ['ru', 'Подтверждение этого сервиса зафиксировано.',
        'Проверьте, работает ли сервис в этом приложении. Если работает, новая заявка не нужна.'],
      ['es', 'Se registró la confirmación de este servicio.',
        'Comprueba si el servicio funciona en esa aplicación. Si funciona, no hace falta otra solicitud.'],
    ] as const) {
      act(() => setLanguage(language));
      expect(within(approved).getByText(recorded)).toBeVisible();
      if (role === 'sent') expect(within(approved).getByText(appCheck)).toBeVisible();
      else expect(card.queryByText(appCheck)).not.toBeInTheDocument();
    }
    expect(fixture.calls).toEqual([]);
    if (role === 'sent') {
      act(() => setLanguage('en'));
      fixture.response.sent = [{ ...row, status: 'withdrawn' }];
      await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
      expect(await screen.findByText('Withdrawn')).toBeVisible();
      const closed = await summary(sentHeading, row.id);
      const closedCard = within(closed.parentElement!);
      expect(closedCard.queryByText(confirmationRecorded)).not.toBeInTheDocument();
      expect(closedCard.queryByText(confirmedAppCheck)).not.toBeInTheDocument();
      expect(closedCard.queryByRole('button', { hidden: true })).not.toBeInTheDocument();
      expect(fixture.calls).toEqual([]);
    }
  });

  it.each([
    ['sent', sentHeading],
    ['received', receivedHeading],
  ] as const)('gives unavailable-confirmation guidance and drops it on expiry for %s requests', async (role, heading) => {
    const expiresAt = new Date(Date.now() + 3_600_000).toISOString();
    const confirmed = request({ status: 'approved', confirmation: 'confirmed', offlineAccess: true });
    const other = request({
      id: '44000000-1111-4111-a111-111111111112',
      status: 'approved', confirmation: 'otherConfirmed', expiresAt,
    });
    const unavailable = request({
      id: '44000000-1111-4111-a111-111111111113', publicationId: '66000000-1111-4111-a111-111111111113',
      name: 'Release notes', status: 'approved', confirmation: 'unavailable', expiresAt,
    });
    const fixture = renderRequests(role, [confirmed, other, unavailable]);
    const confirmedSummary = await summary(heading, confirmed.id);
    const otherSummary = await summary(heading, other.id);
    const unavailableSummary = await summary(heading, unavailable.id);

    expect(within(confirmedSummary).getByText(confirmationRecorded)).toBeVisible();
    expect(within(otherSummary).getByText(otherRequestConfirmed)).toBeVisible();
    const unavailableMessage = role === 'sent' ? employeeConfirmationUnavailable : confirmationUnavailable;
    expect(within(unavailableSummary).getByText(unavailableMessage)).toBeVisible();
    for (const card of [otherSummary, unavailableSummary]) {
      expect(card).toHaveTextContent('Approved');
      expect(within(card).queryByText(confirmationRecorded)).not.toBeInTheDocument();
      expect(within(card).queryByText(confirmedAppCheck)).not.toBeInTheDocument();
      expect(within(card.parentElement!).queryByRole('link', { hidden: true })).not.toBeInTheDocument();
    }

    act(() => setLanguage('ru'));
    expect(within(otherSummary).getByText('В этом приложении уже подтверждён другой запрос к тому же сервису. Автоматической замены не будет.')).toBeVisible();
    expect(within(unavailableSummary).getByText(role === 'sent'
      ? 'Этот запрос пока нельзя подтвердить в приложении. Уточните у администратора регистрацию приложения и точный адрес возврата.'
      : 'Этот запрос пока нельзя подтвердить в приложении.')).toBeVisible();
    act(() => setLanguage('es'));
    expect(within(otherSummary).getByText('En esta aplicación ya se confirmó otra solicitud para el mismo servicio. No se sustituirá automáticamente.')).toBeVisible();
    expect(within(unavailableSummary).getByText(role === 'sent'
      ? 'Esta solicitud aún no se puede confirmar en la aplicación. Pide al administrador que compruebe el registro de la aplicación y la dirección de retorno exacta.'
      : 'Esta solicitud aún no se puede confirmar en la aplicación.')).toBeVisible();
    act(() => setLanguage('en'));

    await fixture.user.click(unavailableSummary);
    const details = within(unavailableSummary.parentElement!);
    expect(within(unavailableSummary).queryByText(ownerSourceCheck)).not.toBeInTheDocument();
    if (role === 'received') expect(details.getByText(ownerSourceCheck)).toBeVisible();
    else {
      expect(details.queryByText(ownerSourceCheck)).not.toBeInTheDocument();
      expect(details.getByRole('button', { name: 'Withdraw request' })).toBeVisible();
    }
    const reads = fixture.reads.mock.calls.length;
    vi.spyOn(Date, 'now').mockReturnValue(Date.parse(expiresAt));
    await waitFor(() => {
      expect(otherSummary).toHaveTextContent('Expired');
      expect(unavailableSummary).toHaveTextContent('Expired');
    }, { timeout: 2_000 });
    expect(within(otherSummary).queryByText(otherRequestConfirmed)).not.toBeInTheDocument();
    expect(within(unavailableSummary).queryByText(unavailableMessage)).not.toBeInTheDocument();
    expect(details.queryByText(ownerSourceCheck)).not.toBeInTheDocument();
    expect(within(confirmedSummary).getByText(confirmationRecorded)).toBeVisible();
    expect(fixture.reads).toHaveBeenCalledTimes(reads);
    expect(fixture.calls).toEqual([]);
  });

  it('keeps the source check with the exact owner request and out of the decision dialog', async () => {
    const row = request({ status: 'approved', confirmation: 'unavailable', canRevokeApproval: true });
    const others = [
      { confirmation: 'confirmed' }, { confirmation: 'returnToApp' }, { confirmation: 'otherConfirmed' },
      { confirmation: null }, { withdrawalCheck: 'pending' }, { status: 'withdrawn' }, { status: 'pending' },
    ] as const;
    const namesakes = others.map((fields, index) => request({
      ...row, id: `44000000-1111-4111-a111-${111111111120 + index}`,
      publicationId: `66000000-1111-4111-a111-${111111111120 + index}`, ...fields,
    }));
    const fixture = renderRequests('received', [...namesakes, row]);
    const selected = await summary(receivedHeading, row.id);
    expect(within(selected).getByText(row.publicationId)).toBeVisible();
    expect(within(selected).queryByText(row.revision)).toBeNull();
    await fixture.user.click(selected);
    const details = within(selected.parentElement!);
    const facts = within(selected.parentElement!.querySelector('dl')!);
    expect(facts.getByText(row.publicationId)).toBeVisible();
    expect(facts.getByText(row.revision)).toBeVisible();
    expect(details.queryByRole('link')).not.toBeInTheDocument();
    for (const locale of ['en', 'ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const guidance = serviceRequestMessages[locale].ownerSourceCheck;
      expect(details.getByText(guidance)).toBeVisible();
      expect(guidance).toContain(publicationMessages[locale].sourceVersion);
      expect(screen.getAllByText(guidance)).toHaveLength(1);
      expect(within(selected).queryByText(guidance)).not.toBeInTheDocument();
    }
    act(() => setLanguage('en'));
    await fixture.user.click(details.getByRole('button', { name: 'Revoke approval' }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText(confirmationUnavailable)).toBeVisible();
    expect(dialog.queryByText(ownerSourceCheck)).not.toBeInTheDocument();
    await fixture.user.click(dialog.getByRole('button', { name: 'Cancel' }));
    expect(details.getByText(ownerSourceCheck)).toBeVisible();
    expect(fixture.calls).toEqual([]);
  });

  it('keeps the owner check independent of a changed registration in the owner’s sent requests', async () => {
    const row = request({ status: 'approved', confirmation: 'unavailable' });
    const fixture = renderRequests('received', [row]);
    await fixture.user.click(await summary(receivedHeading, row.id));
    expect(screen.getByText(ownerSourceCheck)).toBeVisible();
    fixture.response.registrationChanged = true;
    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    const refreshed = await summary(receivedHeading, row.id);
    await fixture.user.click(refreshed);
    expect(within(refreshed).getByText(confirmationUnavailable)).toBeVisible();
    expect(within(refreshed.parentElement!).getByText(ownerSourceCheck)).toBeVisible();
    fixture.response.received = [{ ...row, confirmation: 'returnToApp' }];
    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    expect(await summary(receivedHeading, row.id)).toHaveTextContent(ownerNextStep);
    expect(screen.queryByText(ownerSourceCheck)).not.toBeInTheDocument();
    expect(fixture.calls).toEqual([]);
  });

  it.each([undefined, null, 'futureState'])('keeps approval visible without instructions for confirmation %s', async (confirmation) => {
    const row = request({ status: 'approved' });
    const fixture = renderRequests('sent', [row]);
    fixture.reads.mockImplementation(() => HttpResponse.json({
      ...fixture.response, sent: [{ ...row, confirmation }],
    }));
    const approved = await summary(sentHeading, row.id);
    expect(approved).toHaveTextContent('Approved');
    await fixture.user.click(approved);
    const card = within(approved.parentElement!);
    expect(card.getByRole('button', { name: 'Withdraw request' })).toBeVisible();
    expect(card.queryByText(/start the connection again|confirmation for this service|application cannot connect/i)).not.toBeInTheDocument();
    expect(card.queryByText(otherRequestConfirmed)).not.toBeInTheDocument();
    expect(card.queryByText(employeeConfirmationUnavailable)).not.toBeInTheDocument();
    expect(card.queryByText(confirmationUnavailable)).not.toBeInTheDocument();
    expect(card.queryByRole('link')).not.toBeInTheDocument();
  });

  it.each([
    ['returnToApp', employeeNextStep],
    ['confirmed', confirmedAppCheck],
  ] as const)('removes %s guidance when the deadline passes on the open page', async (confirmation, guidance) => {
    const row = request({ status: 'approved', confirmation });
    const fixture = renderRequests('sent', [row]);
    const approved = await summary(sentHeading, row.id);
    expect(within(approved).getByText(guidance)).toBeVisible();
    await fixture.user.click(approved);
    const card = within(approved.parentElement!);
    expect(card.getByRole('button', { name: 'Withdraw request' })).toBeVisible();

    vi.spyOn(Date, 'now').mockReturnValue(Date.parse(row.expiresAt));
    await waitFor(() => expect(approved).toHaveTextContent('Expired'), { timeout: 2_000 });
    expect(card.queryByText(guidance)).not.toBeInTheDocument();
    expect(card.queryByRole('button', { name: 'Withdraw request' })).not.toBeInTheDocument();
    expect(fixture.calls).toEqual([]);
  });

  describe.each([
    ['sent', sentHeading],
    ['received', receivedHeading],
  ] as const)('%s requests', (role, heading) => {
    it.each(['pending', 'denied', 'withdrawn', 'expired'] as const)('ignores confirmation on a %s request', async (status) => {
      const row = request({ status, confirmation: 'confirmed' });
      const fixture = renderRequests(role, [row]);
      const disclosure = await summary(heading, row.id);
      await fixture.user.click(disclosure);
      const card = within(disclosure.parentElement!);
      expect(card.queryByText(confirmationRecorded)).not.toBeInTheDocument();
      expect(card.queryByText(ownerNextStep)).not.toBeInTheDocument();
      expect(card.queryByText(confirmedAppCheck)).not.toBeInTheDocument();
    });
  });

  it('closes and restores focus on cancellation without sending a decision', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Deny'));
    await fixture.user.click(dialog.getByRole('button', { name: 'Cancel' }));
    expect(fixture.calls).toEqual([]);
    await waitFor(() => expect(screen.getByRole('button', { name: 'Deny' })).toHaveFocus());
  });

  it('rejects an account swap that arrived while the confirmation was open', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Approve'));
    fixture.changeAccount(otherAccount);
    await fixture.user.click(dialog.getByRole('button', { name: 'Approve' }));
    expect(await screen.findByRole('link', { name: 'Continue with work sign-in' })).toBeVisible();
    expect(screen.queryByText(row.employeeName!)).toBeNull();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(fixture.calls).toEqual([]);
  });

  it.each([
    { revision: '77000000-1111-4111-a111-111111111199' },
    { name: 'New title' },
    { employeeName: null },
    { ownerName: 'Different owner label' },
    { clientName: 'Another app label' },
  ])('requires a fresh review when displayed facts change at the same version (%j)', async changed => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Approve'));
    fixture.response.received = [{ ...row, ...changed }];
    await fixture.user.click(dialog.getByRole('button', { name: 'Approve' }));
    expect(await screen.findByText(/this request changed/i)).toBeVisible();
    expect(fixture.calls).toEqual([]);
  });

  it('requires a new withdrawal review after confirmation changes without a request version change', async () => {
    const row = request({ status: 'approved', confirmation: 'returnToApp' });
    const fixture = renderRequests('sent', [row]);
    const dialog = within(await openDialog(fixture, row.id, sentHeading, 'Withdraw request'));
    const previousConfirmation = dialog.queryByText('App confirmation')?.nextElementSibling;
    expect(dialog.queryByText(employeeNextStep)).not.toBeInTheDocument();

    fixture.response.sent = [{ ...row, confirmation: 'confirmed' }];
    await fixture.user.click(dialog.getByRole('button', { name: 'Withdraw request' }));
    expect(await screen.findByText(/this request changed/i)).toBeVisible();
    expect(fixture.calls).toEqual([]);
    expect(previousConfirmation).toHaveTextContent('Confirmation for this request has not been recorded yet.');
    expect(await summary(sentHeading, row.id)).toHaveTextContent(confirmationRecorded);

    const updated = within(await openDialog(fixture, row.id, sentHeading, 'Withdraw request'));
    expect(updated.getByText('App confirmation').nextElementSibling).toHaveTextContent(confirmationRecorded);
    await fixture.user.click(updated.getByRole('button', { name: 'Withdraw request' }));
    expect(await screen.findByText('Request withdrawn.')).toBeVisible();
    expect(fixture.calls).toMatchObject([{ id: row.id, action: 'withdraw', body: { accountId: employee, version: row.version } }]);
  });

  it('withdraws after a concurrent approval using the originally confirmed version', async () => {
    const row = request();
    const fixture = renderRequests('sent', [row]);
    const dialog = within(await openDialog(fixture, row.id, sentHeading, 'Withdraw request'));
    fixture.response.sent = [{
      ...row, status: 'approved', version: '55000000-1111-4111-a111-111111111122', confirmation: 'returnToApp',
    }];
    await fixture.user.click(dialog.getByRole('button', { name: 'Withdraw request' }));
    expect(await screen.findByText('Request withdrawn.')).toBeVisible();
    expect(fixture.calls).toMatchObject([{ id: row.id, action: 'withdraw', body: { accountId: employee, version: row.version } }]);
  });

  const newerVersion = '55000000-1111-4111-a111-111111111122';
  const otherTransitions: [string, Partial<ServiceRequestDto>][] = [
    ['changed candidate', { status: 'approved', version: newerVersion, revision: '77000000-1111-4111-a111-111111111112' }],
    ['changed scope', { status: 'approved', version: newerVersion, offlineAccess: true }],
    ['changed application registration', { status: 'approved', version: newerVersion, clientId: 'another-app' }],
    ['changed callback number', { status: 'approved', version: newerVersion, callbackNumber: 2 }],
    ['a denied request', { status: 'denied', version: newerVersion }],
    ['a new pending version', { version: newerVersion }],
    ['approval with a reused version', { status: 'approved' }],
  ];
  it.each(otherTransitions)('does not withdraw from an older confirmation after %s', async (_name, changed) => {
    const row = request();
    const fixture = renderRequests('sent', [row]);
    const dialog = within(await openDialog(fixture, row.id, sentHeading, 'Withdraw request'));
    fixture.response.sent = [{ ...row, ...changed }];
    await fixture.user.click(dialog.getByRole('button', { name: 'Withdraw request' }));
    expect(await screen.findByText(/this request changed/i)).toBeVisible();
    expect(fixture.calls).toEqual([]);
  });

  it('removes an unverifiable request from review and reports the empty list', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Approve'));
    fixture.response.received = [];
    await fixture.user.click(dialog.getByRole('button', { name: 'Approve' }));
    expect(await screen.findByText(/this request changed/i)).toBeVisible();
    expect(screen.getByText('There are no service requests currently available here.')).toBeVisible();
    expect(screen.queryByText(row.employeeName!)).toBeNull();
    expect(fixture.calls).toEqual([]);
  });

  it('refreshes an initially empty inbox from the open catalog after a request is sent elsewhere', async () => {
    const fixture = renderRequests('sent', []);
    expect(await screen.findByText('There are no service requests currently available here.')).toBeVisible();
    expect(screen.getByRole('button', { name: 'Refresh requests' })).toBeEnabled();
    const row = request();
    fixture.response.sent = [row];
    await fixture.user.click(await screen.findByRole('button', { name: 'Refresh catalog' }));
    expect(await summary(sentHeading, row.id)).toHaveTextContent('Pending');
    expect(fixture.calls).toEqual([]);
  });

  it('shows the registration-change hint beside the remaining legitimate requests in three languages', async () => {
    const row = request();
    const fixture = renderRequests('sent', [row]);
    fixture.response.registrationChanged = true;
    expect(await summary(sentHeading, row.id)).toHaveTextContent('Pending');
    expect(screen.getByText('App registration changed. Start again in the app.')).toBeVisible();
    expect(await screen.findByText('Personal catalog unavailable. This account has no personal Space.')).toBeVisible();
    act(() => setLanguage('ru'));
    expect(screen.getByText('Регистрация приложения изменилась. Начните заново из приложения.')).toBeVisible();
    expect(screen.getByText('Личный каталог недоступен. У этой учётной записи нет личного пространства.')).toBeVisible();
    act(() => setLanguage('es'));
    expect(screen.getByText('El registro de la aplicación ha cambiado. Vuelve a empezar desde la aplicación.')).toBeVisible();
    expect(screen.getByText('El catálogo personal no está disponible. Esta cuenta no tiene un espacio personal.')).toBeVisible();
    expect(await summary('Tus solicitudes de acceso a servicios', row.id)).toHaveTextContent('Pendiente');
  });

  it('preserves the catalog sign-in prompt for another forbidden response', async () => {
    const row = request();
    renderRequests('sent', [row]);
    server.use(http.get('/api/catalog', () => new HttpResponse(null, { status: 403 })));
    expect(await screen.findByRole('link', { name: 'Sign in' }))
      .toHaveAttribute('href', '/app/signin?returnUrl=%2Fapp%2Fcatalog');
    expect(await summary(sentHeading, row.id)).toHaveTextContent('Pending');
  });

  it('re-reads an approval conflict without applying the competing decision', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Approve'));
    fixture.decision.mockImplementationOnce(() => {
      fixture.response.received = [{ ...row, status: 'denied', version: '55000000-1111-4111-a111-111111111122' }];
      return new HttpResponse(null, { status: 409 });
    });
    await fixture.user.click(dialog.getByRole('button', { name: 'Approve' }));
    expect(await screen.findByText(/this request changed/i)).toBeVisible();
    expect(await summary(receivedHeading, row.id)).toHaveTextContent('Denied');
    expect(screen.queryByText(approvalSaved)).toBeNull();
    expect(fixture.calls).toMatchObject([{ id: row.id, action: 'approve', body: { accountId: owner, version: row.version } }]);
  });

  it('closes an expired confirmation without sending it', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Approve'));
    vi.spyOn(Date, 'now').mockReturnValue(Date.parse(row.expiresAt));
    fireEvent.click(dialog.getByRole('button', { name: 'Approve' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull(), { timeout: 2_000 });
    expect(await summary(receivedHeading, row.id)).toHaveTextContent('Expired');
    expect(fixture.calls).toEqual([]);
  });

  it('never posts a decision after work sign-in is lost on preflight', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Approve'));
    fixture.reads.mockReturnValue(new HttpResponse(null, { status: 403 }));
    await fixture.user.click(dialog.getByRole('button', { name: 'Approve' }));
    expect(await screen.findByRole('link', { name: 'Continue with work sign-in' }))
      .toHaveAttribute('href', '/signin/korat?returnUrl=%2Fapp%2Fgrants');
    expect(screen.queryByText(row.employeeName!)).toBeNull();
    expect(fixture.calls).toEqual([]);
  });

  it('ignores a double confirmation and records one denial', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Deny'));
    const confirm = dialog.getByRole('button', { name: 'Deny' });
    act(() => {
      confirm.click();
      confirm.click();
    });
    expect(await screen.findByText('Request denied.')).toBeVisible();
    expect(await summary(receivedHeading, row.id)).toHaveTextContent('Denied');
    expect(fixture.calls).toMatchObject([{ id: row.id, action: 'deny', body: { accountId: owner, version: row.version } }]);
  });

  it('discards a confirmation made stale offline and never queues a write', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    await openDialog(fixture, row.id, receivedHeading, 'Approve');
    act(() => onlineManager.setOnline(false));
    expect(await screen.findByText('Reconnect to check these requests.')).toBeVisible();
    expect(screen.queryByRole('dialog')).toBeNull();
    act(() => onlineManager.setOnline(true));
    expect(await summary(receivedHeading, row.id)).toHaveTextContent('Pending');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(fixture.calls).toEqual([]);
  });

  it('keeps one POST through Activity and back, then reads the result exactly once', async () => {
    const fixture = await holdOwnerDecision();
    const { user, row, post, reads, calls, response } = fixture;
    const result = deferred();
    try {
      const inbox = await revisitRequests(user);
      // Reproduce the original opposite confirmation if a remount exposes the pending request.
      if (inbox.queryByText('Pending')) {
        const opposite = within(await openDialog(fixture, row.id, receivedHeading, 'Approve'));
        await user.click(opposite.getByRole('button', { name: 'Approve' }));
        await waitFor(() => expect(calls).toHaveLength(2));
      }
      expect(calls).toHaveLength(1);
      expect(inbox.queryByText(row.name)).toBeNull();
      const refresh = inbox.getByRole('button', { name: 'Refresh requests' });
      expect(refresh).toHaveAttribute('aria-disabled', 'true');
      await user.click(refresh);
      expect(reads).toHaveBeenCalledTimes(2);
      reads.mockImplementationOnce(async () => {
        await result.pending;
        return HttpResponse.json(response);
      });
      await act(async () => post.release());
      await waitFor(() => expect(reads).toHaveBeenCalledTimes(3));
      expect(refresh).toHaveAttribute('aria-disabled', 'true');
      await user.click(refresh);
      expect(inbox.queryByText(row.name)).toBeNull();
      await act(async () => result.release());
      expect(await inbox.findByText('Denied')).toBeVisible();
      expect(refresh).toHaveAttribute('aria-disabled', 'false');
      expect(reads).toHaveBeenCalledTimes(3);
      expect(calls).toHaveLength(1);
    } finally {
      post.release();
      result.release();
    }
  });

  it('replaces a stale focus read when reconnecting before the owner POST returns', async () => {
    const { row, post, response, reads, calls } = await holdOwnerDecision();
    const stale = deferred();
    try {
      act(() => onlineManager.setOnline(false));
      expect(await screen.findByText('Reconnect to check these requests.')).toBeVisible();
      act(() => onlineManager.setOnline(true));
      expect(await screen.findByText('Checking and saving your decision…')).toBeVisible();
      reads.mockImplementationOnce(async () => {
        await stale.pending;
        return HttpResponse.json({ ...response, received: [row] });
      });
      act(() => { focusManager.setFocused(false); focusManager.setFocused(true); });
      await waitFor(() => expect(reads).toHaveBeenCalledTimes(3));
      await act(async () => post.release());
      expect(await screen.findByText('Denied')).toBeVisible();
      await act(async () => stale.release());
      expect(screen.queryByText('Pending')).toBeNull();
      expect(screen.getByText('Denied')).toBeVisible();
      expect(reads).toHaveBeenCalledTimes(4);
      expect(calls).toHaveLength(1);
    } finally {
      stale.release();
      post.release();
    }
  });

  it.each([owner, otherAccount])('waits for focus revalidation during the owner precheck (account %s)', async account => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const { user, reads, client, calls } = fixture;
    const checking = deferred();
    const identity = deferred();
    try {
      const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Deny'));
      reads.mockImplementationOnce(async () => {
        await checking.pending;
        return HttpResponse.json({ accountId: owner, received: [row], sent: [] });
      });
      await user.click(dialog.getByRole('button', { name: 'Deny' }));
      await waitFor(() => expect(reads).toHaveBeenCalledTimes(2));
      server.use(http.get('/api/auth/me', async () => {
        await identity.pending;
        return HttpResponse.json({ userId: account, primaryEmail: 'fixture@example.test',
          displayName: null, providers: [], pendingEmailChange: null });
      }));
      act(() => { focusManager.setFocused(false); focusManager.setFocused(true); });
      await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('fetching'));
      await act(async () => checking.release());
      await waitFor(() => expect(client.getQueryState(serviceRequestsKey(owner))?.fetchStatus).toBe('idle'));
      expect(calls).toHaveLength(0);
      await act(async () => identity.release());
      if (account === owner) {
        expect(await screen.findByText('Denied')).toBeVisible();
        expect(calls).toMatchObject([{ id: row.id, action: 'deny', body: { accountId: owner, version: row.version } }]);
      } else {
        expect(await screen.findByRole('link', { name: 'Continue with work sign-in' })).toBeVisible();
        expect(calls).toHaveLength(0);
      }
    } finally {
      checking.release();
      identity.release();
    }
  });

  it('offers manual recovery when a late decision and the account check both fail', async () => {
    const { user, calls, post, client, row } = await holdOwnerDecision(503);
    const nav = within(screen.getByRole('navigation', { name: 'Main' }));
    try {
      await user.click(nav.getByRole('link', { name: 'Activity' }));
      await waitFor(() => expect(screen.queryByRole('region', { name: receivedHeading })).toBeNull());
      await act(async () => post.release());
      let available = false;
      server.use(http.get('/api/auth/me', () => available ? HttpResponse.json({
        userId: owner, primaryEmail: 'fixture@example.test', displayName: null, providers: [], pendingEmailChange: null,
      }) : new HttpResponse(null, { status: 503 })));
      act(() => focusManager.setFocused(false));
      act(() => focusManager.setFocused(true));
      await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.status).toBe('error'));
      await user.click(nav.getByRole('link', { name: 'Access' }));
      const inbox = within(await screen.findByRole('region', { name: receivedHeading }));
      expect(await inbox.findByText(/could not confirm the result/i)).toBeVisible();
      expect(inbox.queryByText(row.name)).toBeNull();
      available = true;
      await user.click(inbox.getByRole('button', { name: 'Refresh requests' }));
      expect(await inbox.findByText(row.name)).toBeVisible();
      expect(inbox.queryByText(/could not confirm the result/i)).toBeNull();
      expect(calls).toHaveLength(1);
    } finally {
      post.release();
    }
  });

  it('requires a manual inbox refresh and new confirmation after a late 503 across visits', async () => {
    const fixture = await holdOwnerDecision(503);
    const { user, row, post, reads, calls } = fixture;
    try {
      await revisitRequests(user);
      await act(async () => post.release());
      expect(await screen.findByText(/could not confirm the result/i)).toBeVisible();
      const inbox = await revisitRequests(user);
      expect(await inbox.findByText(/could not confirm the result/i)).toBeVisible();
      expect(inbox.queryByText(row.name)).toBeNull();
      const before = reads.mock.calls.length;
      await user.click(inbox.getByRole('button', { name: 'Refresh requests' }));
      const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Deny'));
      expect(reads).toHaveBeenCalledTimes(before + 1);
      expect(calls).toHaveLength(1);
      await user.click(dialog.getByRole('button', { name: 'Deny' }));
      expect(await inbox.findByText('Denied')).toBeVisible();
      expect(calls).toHaveLength(2);
    } finally {
      post.release();
    }
  });

  it('requires re-reading an ambiguous write result before retrying manually', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Approve'));
    fixture.decision.mockReturnValueOnce(new HttpResponse(null, { status: 503 }));
    await fixture.user.click(dialog.getByRole('button', { name: 'Approve' }));
    expect(await screen.findByText(/could not confirm the result/i)).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(fixture.calls).toHaveLength(1);

    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    const retry = within(await openDialog(fixture, row.id, receivedHeading, 'Approve'));
    expect(fixture.calls).toHaveLength(1);
    await fixture.user.click(retry.getByRole('button', { name: 'Approve' }));
    expect(await screen.findByText(approvalSaved)).toBeVisible();
    expect(fixture.calls).toHaveLength(2);
  });

  it('keeps the feature invisible when the endpoint is disabled', async () => {
    const fixture = renderRequests('sent');
    fixture.reads.mockReturnValue(new HttpResponse(null, { status: 404 }));
    await waitFor(() => expect(fixture.reads).toHaveBeenCalled());
    expect(screen.queryByRole('region', { name: sentHeading })).toBeNull();
    expect(screen.queryByRole('link', { name: 'Continue with work sign-in' })).toBeNull();
    expect(fixture.calls).toEqual([]);
  });

  it('offers work sign-in when the enabled inbox initially returns 403', async () => {
    const fixture = renderRequests('received');
    fixture.reads.mockReturnValue(new HttpResponse(null, { status: 403 }));
    const section = within(await screen.findByRole('region', { name: receivedHeading }));
    expect(section.getByRole('link', { name: 'Continue with work sign-in' }))
      .toHaveAttribute('href', '/signin/korat?returnUrl=%2Fapp%2Fgrants');
    expect(section.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(fixture.calls).toEqual([]);
  });

  it.each([429, 500, 502, 503])('can recover from an initial %s without refreshing the whole page', async (status) => {
    const row = request();
    const fixture = renderRequests('sent', [row]);
    fixture.reads.mockReturnValueOnce(new HttpResponse(null, { status }));
    expect(await screen.findByText('Could not verify service requests. Refresh to check again.')).toBeVisible();
    await fixture.user.click(screen.getByRole('button', { name: 'Refresh requests' }));
    expect(await summary(sentHeading, row.id)).toHaveTextContent('Pending');
    expect(fixture.calls).toEqual([]);
  });

  it.each([0, -1, 1.5])('rejects the malformed callback number %s before exposing a decision', async (callbackNumber) => {
    const fixture = renderRequests('received', [request({ callbackNumber })]);
    expect(await screen.findByText('Could not verify service requests. Refresh to check again.')).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(fixture.calls).toEqual([]);
  });
});
