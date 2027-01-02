import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, fireEvent, render, renderHook, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { shell } from '@/i18n/shell';
import { accessMessages } from '@/i18n/access';
import { employeeGrantMessages } from '@/i18n/employeeGrants';
import { queryKeys } from '@/lib/queryKeys';
import { api } from '@/lib/api';
import { serviceRequestsKey } from '@/account/serviceRequests';
import { useEmployeeGrantSnapshot, type GrantReviewTarget } from '@/account/employeeGrants';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { routeTree } from '@/routeTree.gen';
import type { EmployeeActionComparison, EmployeeActionRow, EmployeeActionSource, EmployeeGrant, ServiceRequestDto } from '@/types/api';
import { expectAccessReviewTime } from '../expectAccessReviewTime';
import { server } from '../setup';

const owner = '22000000-1111-4111-a111-111111111111';
const otherOwner = '33000000-1111-4111-a111-111111111111';
const endpoint = '/api/organization-sharing/employee-grants';
const firstGrant = '11223344556677889900112233445566';
const secondGrant = '11223344556677889900112233445577';
const replacementGrant = '11223344556677889900112233445588';
const t = employeeGrantMessages.en;
const inboxText = serviceRequestMessages.en;
const inboxEndpoint = '/api/organization-sharing/service-requests';
const checkPermission = 'Check permission';
const otherRequestId = 'aa000000-1111-4111-a111-111111111222';

function grant(overrides: Partial<EmployeeGrant> = {}): EmployeeGrant {
  return {
    activationId: '44000000-1111-4111-a111-111111111111', grantId: firstGrant,
    employeeId: '11000000-1111-4111-a111-111111111111', employeeName: 'Anna',
    clientId: 'registered-editor-app-very-long-same-prefix-01', clientName: 'Editor',
    organizationId: '55000000-1111-4111-a111-111111111111', organizationName: 'Engineering',
    spaceId: '66000000-1111-4111-a111-111111111111', spaceName: 'Payments',
    serverId: '77000000-1111-4111-a111-111111111111', serviceName: 'Runbooks',
    publicationId: '88000000-1111-4111-a111-111111111111', executionBinding: 'synthetic-profile-a',
    mode: 'localProfile', issuedAt: new Date(Date.now() - 60_000).toISOString(),
    expiresAt: new Date(Date.now() + 300_000).toISOString(), ...overrides,
  };
}

function serviceRequest(item: EmployeeGrant, overrides: Partial<ServiceRequestDto> = {}): ServiceRequestDto {
  return {
    id: 'aa000000-1111-4111-a111-111111111111', version: 'bb000000-1111-4111-a111-111111111111',
    status: 'approved', confirmation: 'returnToApp', employeeId: item.employeeId, employeeName: item.employeeName,
    ownerId: owner, ownerName: 'Marina', clientId: item.clientId, clientName: item.clientName,
    organizationName: item.organizationName, spaceName: item.spaceName, publicationId: item.publicationId,
    revision: 'cc000000-1111-4111-a111-111111111111', name: item.serviceName, mode: item.mode,
    resource: 'https://example.test/mcp/synthetic', offlineAccess: false, approvedAt: item.issuedAt,
    submittedAt: item.issuedAt, expiresAt: item.expiresAt ?? new Date(Date.now() - 1_000).toISOString(), ...overrides,
  };
}

function envelope(accountId = owner, ttl = 60_000, now = Date.now()) {
  return { accountId, checkedAt: new Date(now).toISOString(), recheckAt: new Date(now + ttl).toISOString() };
}

function deferred() {
  let release!: () => void;
  const pending = new Promise<void>(resolve => { release = resolve; });
  return { release, pending };
}

function verifiedDetail(item: EmployeeGrant) {
  return { ...envelope(), grant: item, actionList: { status: 'verified', lastCompletedAt: item.issuedAt } };
}

function source(overrides: Partial<EmployeeActionSource> = {}): EmployeeActionSource {
  return { title: null, readOnlyHint: null, destructiveHint: null, idempotentHint: null, openWorldHint: null, ...overrides };
}

function actionRow(name: string, overrides: Partial<EmployeeActionRow> = {}): EmployeeActionRow {
  return { name, status: 'same', changes: [], current: source(), previous: source(), ...overrides };
}

const actionCursor = 'opaque+/=?& cursor';
function firstActionPage(): EmployeeActionComparison {
  const rows = [
    actionRow('changed-action', { status: 'changed', changes: ['inputSchema', 'outputSchema', 'titles', 'annotations', 'other'],
      current: source({ title: '&lt;img&gt;   current', readOnlyHint: true, destructiveHint: false }), previous: source({ title: 'Previous title', readOnlyHint: false }) }),
    actionRow('added-action', { status: 'added', previous: null }),
    actionRow('removed-action', { status: 'removed', current: null }),
    actionRow('same-action'),
    actionRow('same-after-gap', { status: 'sameAfterGap' }),
    actionRow('', { name: null }),
    ...Array.from({ length: 14 }, (_, index) => actionRow(`first-page-${index}`)),
  ];
  return { offset: 0, totalCount: 21, hasBaseline: true, rows, next: actionCursor };
}

function lastActionPage(): EmployeeActionComparison {
  return { offset: 20, totalCount: 21, hasBaseline: true, rows: [actionRow('last-page-action')], next: null };
}

const separateProjection = {
  projection: 'separateTitles', callScope: 'service', hintPolicy: 'asReported',
} as const;

function separateSource(overrides: Partial<EmployeeActionSource> = {}): EmployeeActionSource {
  return source({ annotationTitle: null, ...overrides });
}

function separateRow(name: string, overrides: Partial<EmployeeActionRow> = {}): EmployeeActionRow {
  return actionRow(name, { current: separateSource(), previous: separateSource(), ...overrides });
}

const fieldProjection = { ...separateProjection, projection: 'fieldChanges' } as const;

function fieldRow(): EmployeeActionRow {
  return separateRow('field-review', {
    status: 'changed', changes: ['inputSchema', 'outputSchema'],
    inputFields: {
      items: [
        { name: 'accountId', previousRequired: null, currentRequired: true, definitionChanged: false },
        { name: 'quantity', previousRequired: false, currentRequired: true, definitionChanged: true },
        { name: 'поле٣', previousRequired: true, currentRequired: false, definitionChanged: false },
      ], omittedCount: 2, otherChanges: true,
    },
    outputFields: {
      items: [
        { name: 'receipt', previousRequired: true, currentRequired: null, definitionChanged: false },
        { name: 'status', previousRequired: false, currentRequired: false, definitionChanged: true },
        { name: '𐐀', previousRequired: null, currentRequired: false, definitionChanged: false },
      ], omittedCount: 0, otherChanges: false,
    },
  });
}

function fieldFirstPage(): EmployeeActionComparison {
  return { ...fieldProjection, offset: 0, totalCount: 11, hasBaseline: true, rows: [
    fieldRow(),
    separateRow('unavailable-review', { status: 'changed', changes: ['inputSchema'], inputFields: { unavailable: true } }),
    separateRow('other-review', { status: 'changed', changes: ['outputSchema'], outputFields: { items: [], omittedCount: 0, otherChanges: true } }),
    separateRow('suppressed-review', { name: null, status: 'changed', changes: ['inputSchema', 'outputSchema'] }),
    separateRow('unrelated-review', { status: 'changed', changes: ['titles'] }),
    ...Array.from({ length: 5 }, (_, i) => separateRow(`same-field-${i}`)),
  ], next: actionCursor };
}

const oldAnnotationTitle = 'Guía anterior · Откат релиза';
const newAnnotationTitle = 'Guía actual · Откат релиза';
const longTitle = 'Жá中'.repeat(53) + 'ñ';
const longName = 'ИмяAcción'.repeat(28) + 'знак';

function separateFirstPage(): EmployeeActionComparison {
  const rows = [
    separateRow('only-annotation-changed', {
      status: 'changed', changes: ['titles', 'annotations'],
      previous: separateSource({ title: 'Same title', annotationTitle: oldAnnotationTitle, readOnlyHint: false, destructiveHint: null, idempotentHint: true }),
      current: separateSource({ title: 'Same title', annotationTitle: newAnnotationTitle, readOnlyHint: false, destructiveHint: null, idempotentHint: true }),
    }),
    separateRow('primary-missing', {
      status: 'added', previous: null, current: separateSource({ title: null, annotationTitle: longTitle }),
    }),
    separateRow('retired-action', {
      status: 'removed', current: null, previous: separateSource({ title: 'Retired title', annotationTitle: 'Retired annotation' }),
    }),
    separateRow('', { name: null }),
    ...Array.from({ length: 6 }, (_, index) => separateRow(`first-separate-${index}`)),
  ];
  return { ...separateProjection, offset: 0, totalCount: 11, hasBaseline: true, rows, next: actionCursor };
}

function separateLastPage(): EmployeeActionComparison {
  return { ...separateProjection, offset: 10, totalCount: 11, hasBaseline: true, next: null,
    rows: [separateRow(longName, { current: separateSource({ title: longTitle, annotationTitle: 'Fin de la liste' }) })] };
}

function renderReview(enabled: unknown = true) {
  const first = grant();
  const second = grant({
    activationId: '44000000-1111-4111-a111-111111111222', grantId: secondGrant,
    clientId: 'registered-editor-app-very-long-same-prefix-02',
    serverId: '77000000-1111-4111-a111-111111111222', executionBinding: 'synthetic-http-b', mode: 'anonymousHttp',
  });
  const account = { id: owner, enabled };
  const rows = [first, second];
  const requests: ServiceRequestDto[] = [];
  const inbox = vi.fn<(accountId: string) => Response | Promise<Response>>(accountId =>
    HttpResponse.json({ accountId, sent: [], received: requests }));
  const decide = vi.fn<(id: string, action: string, body: unknown) => Response | Promise<Response>>(() =>
    new HttpResponse(null, { status: 204 }));
  const lists = vi.fn<(account: string | null, after: string | null) => Response | Promise<Response>>(() =>
    HttpResponse.json({ ...envelope(account.id), grants: rows, next: null }));
  const details = vi.fn((_account: string | null, activationId: string, grantId: string | null): Response | Promise<Response> => {
    const item = rows.find(row => row.activationId === activationId && row.grantId === grantId);
    return item ? HttpResponse.json({ ...envelope(account.id), grant: item }) : new HttpResponse(null, { status: 404 });
  });
  const byRequest = vi.fn<(_account: string | null, requestId: string) => Response | Promise<Response>>(() =>
    new HttpResponse(null, { status: 404 }));
  const actions = vi.fn<(_account: string | null, activationId: string, grantId: string | null, after: string | null) => Response | Promise<Response>>(() =>
    new HttpResponse(null, { status: 404 }));
  const search = vi.fn<(_account: string | null, activationId: string, grantId: string | null, body: unknown) => Response | Promise<Response>>(() =>
    new HttpResponse(null, { status: 404 }));
  const reads: Request[] = [];
  const inboxReads: Request[] = [];
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: account.id, employeeGrantReviewEnabled: account.enabled,
      displayName: 'Marina', primaryEmail: 'fixture@example.test', providers: [], pendingEmailChange: null,
    })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get(inboxEndpoint, ({ request }) => {
      inboxReads.push(request);
      return inbox(account.id);
    }),
    http.post(`${inboxEndpoint}/:id/:action`, async ({ params, request }) =>
      decide(String(params.id), String(params.action), await request.json())),
    http.get(endpoint, ({ request }) => {
      reads.push(request);
      const url = new URL(request.url);
      return lists(url.searchParams.get('accountId'), url.searchParams.get('after'));
    }),
    http.get(`${endpoint}/by-request/:requestId`, ({ params, request }) => {
      reads.push(request);
      const url = new URL(request.url);
      return byRequest(url.searchParams.get('accountId'), String(params.requestId));
    }),
    http.get(`${endpoint}/:activationId`, ({ params, request }) => {
      reads.push(request);
      const url = new URL(request.url);
      return details(url.searchParams.get('accountId'), String(params.activationId), url.searchParams.get('grantId'));
    }),
    http.get(`${endpoint}/:activationId/actions`, ({ params, request }) => {
      reads.push(request);
      const url = new URL(request.url);
      return actions(url.searchParams.get('accountId'), String(params.activationId), url.searchParams.get('grantId'), url.searchParams.get('after'));
    }),
    http.post(`${endpoint}/:activationId/actions/search`, async ({ params, request }) => {
      reads.push(request);
      const url = new URL(request.url);
      return search(url.searchParams.get('accountId'), String(params.activationId), url.searchParams.get('grantId'), await request.clone().json());
    }),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 4_000 } } });
  const router = createRouter({ routeTree, basepath: '/app', history: createMemoryHistory({ initialEntries: ['/app/grants'] }) });
  const user = userEvent.setup();
  vi.stubGlobal('matchMedia', (media: string) => ({ matches: false, media, addEventListener: vi.fn(), removeEventListener: vi.fn() }));
  render(<QueryClientProvider client={client}><ThemeProvider><RouterProvider router={router} /></ThemeProvider></QueryClientProvider>);
  return { router, first, second, account, rows, lists, details, byRequest, actions, search, reads, requests, inbox, inboxReads, decide, client, user };
}

async function region() {
  return within(await screen.findByRole('region', { name: t.title }));
}

async function resumeReviewAfterSameOwnerCheck(
  fixture: ReturnType<typeof renderReview>, view: ReturnType<typeof within>, trigger: 'offline' | 'account recheck',
) {
  if (trigger === 'offline') {
    try {
      act(() => onlineManager.setOnline(false));
      expect(await view.findByText(t.offline)).toBeVisible();
      expect(view.queryByText(fixture.second.grantId)).toBeNull();
    } finally {
      act(() => onlineManager.setOnline(true));
    }
    return;
  }
  const pending = deferred();
  server.use(http.get('/api/auth/me', async () => {
    await pending.pending;
    return HttpResponse.json({
      userId: owner, employeeGrantReviewEnabled: true, displayName: 'Marina',
      primaryEmail: 'fixture@example.test', providers: [], pendingEmailChange: null,
    });
  }));
  let recheck!: Promise<unknown>;
  act(() => { recheck = fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
  try {
    expect(await view.findByText(t.checking)).toBeVisible();
    expect(view.queryByText(fixture.second.grantId)).toBeNull();
  } finally {
    pending.release();
    await act(async () => { await recheck; });
  }
}

async function openButton(view: ReturnType<typeof within>, id: string) {
  return view.findByRole('button', { name: new RegExp(id) });
}

async function expandReceivedRequest(fixture: ReturnType<typeof renderReview>, request: ServiceRequestDto) {
  const inbox = await screen.findByRole('region', { name: inboxText.received });
  const disclosure = await waitFor(() => {
    const element = inbox.querySelector<HTMLDetailsElement>(`details[data-request-id="${request.id}"]`);
    expect(element).not.toBeNull();
    return element!;
  });
  if (!disclosure.open) {
    await fixture.user.click(within(disclosure).getByText(request.name, { selector: 'summary span' }));
  }
  return within(disclosure);
}

describe('approved request revocation and permission review', () => {
  it.each([
    [204, 'removed'], ['lost', 'removed'], [204, 'renamed'], ['lost', 'renamed'],
  ] as const)('hides an earlier grant snapshot and restores other permissions after a fresh read (%s, %s)', async (outcome, finalRead) => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { confirmation: 'confirmed', canRevokeApproval: true });
    fixture.requests.push(request);
    const view = await region();
    expect(await openButton(view, firstGrant)).toBeVisible();
    expect(await openButton(view, secondGrant)).toBeVisible();
    const queue = within(await screen.findByRole('region', { name: inboxText.received }));
    const disclosure = await expandReceivedRequest(fixture, request);
    await fixture.user.click(disclosure.getByRole('button', { name: inboxText.revoke }));
    const modal = within(await screen.findByRole('dialog'));
    const delayed = deferred();
    fixture.decide.mockImplementationOnce(async () => {
      await delayed.pending;
      // The initial post-decision GET still returns the original approval.
      return outcome === 204 ? new HttpResponse(null, { status: 204 }) : HttpResponse.error();
    });
    try {
      await fixture.user.click(modal.getByRole('button', { name: inboxText.revoke }));
      await waitFor(() => expect(fixture.decide).toHaveBeenCalledTimes(1));
      expect(view.queryByRole('button', { name: new RegExp(firstGrant) })).toBeNull();
      await act(async () => delayed.release());
      expect(await queue.findByText(outcome === 204 ? inboxText.approvalRevoked : inboxText.writeFailed)).toBeVisible();
      expect(view.queryByRole('button', { name: new RegExp(firstGrant) })).toBeNull();
      if (finalRead === 'removed') {
        // Ownership or visibility changes can remove the old request from the inbox.
        fixture.requests.splice(0, 1);
      } else {
        fixture.requests[0] = {
          ...request, status: 'withdrawn', version: 'ee000000-1111-4111-a111-111111111111',
          confirmation: null, canRevokeApproval: undefined, withdrawalCheck: 'pending',
          employeeName: 'Anna Renamed', spaceName: 'Payments Renamed',
        };
      }
      fixture.rows.splice(0, 1);
      await fixture.user.click(queue.getByRole('button', { name: inboxText.refresh }));
      expect(await openButton(view, secondGrant)).toBeVisible();
      expect(view.queryByRole('button', { name: new RegExp(firstGrant) })).toBeNull();
      if (finalRead === 'renamed') {
        expect(await queue.findByText(inboxText.withdrawn)).toBeVisible();
        const receipt = await expandReceivedRequest(fixture, request);
        expect(receipt.getByText(inboxText.withdrawalPending)).toBeVisible();
      }
      expect(fixture.decide).toHaveBeenCalledExactlyOnceWith(request.id, 'revoke', { accountId: owner, version: request.version });
    } finally {
      delayed.release();
    }
  });

  it.each([404, 409] as const)('reconciles an explicit rejection against a fresh older-server approval (%s)', async status => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { confirmation: 'confirmed', canRevokeApproval: true });
    fixture.requests.push(request);
    const view = await region();
    expect(await openButton(view, firstGrant)).toBeVisible();
    const queue = within(await screen.findByRole('region', { name: inboxText.received }));
    const disclosure = await expandReceivedRequest(fixture, request);
    await fixture.user.click(disclosure.getByRole('button', { name: inboxText.revoke }));
    const modal = within(await screen.findByRole('dialog'));
    fixture.decide.mockImplementationOnce(() => {
      // The write has a definitive rejection. The next replica cannot advertise revoke.
      fixture.requests[0] = { ...request, canRevokeApproval: undefined };
      // The rejected outcome also has to survive a failed first result read.
      if (status === 409) fixture.inbox.mockImplementationOnce(() => new HttpResponse(null, { status: 503 }));
      return new HttpResponse(null, { status });
    });
    await fixture.user.click(modal.getByRole('button', { name: inboxText.revoke }));
    if (status === 409) {
      expect(await queue.findByText(inboxText.loadFailed)).toBeVisible();
      await fixture.user.click(queue.getByRole('button', { name: inboxText.refresh }));
    } else {
      expect(await queue.findByText(inboxText.changed)).toBeVisible();
    }
    expect(await openButton(view, firstGrant)).toBeVisible();
    expect(await openButton(view, secondGrant)).toBeVisible();
    expect(queue.queryByText(inboxText.revocationAwaitingRead)).toBeNull();
    const observed = await expandReceivedRequest(fixture, request);
    expect(observed.getByRole('button', { name: checkPermission })).toBeVisible();
    expect(observed.queryByRole('button', { name: inboxText.revoke })).toBeNull();
    expect(queue.queryByText(inboxText.approvalRevoked)).toBeNull();
    expect(fixture.decide).toHaveBeenCalledExactlyOnceWith(request.id, 'revoke', { accountId: owner, version: request.version });
  });
});

async function openOwnerDecision() {
  const fixture = renderReview();
  const request = serviceRequest(fixture.first, { status: 'pending', confirmation: null });
  fixture.requests.push(request);
  await openButton(await region(), firstGrant);
  const inbox = within(await screen.findByRole('region', { name: inboxText.received }));
  await fixture.user.click(await inbox.findByText(request.name));
  await fixture.user.click(inbox.getByRole('button', { name: inboxText.deny }));
  const confirm = within(await screen.findByRole('dialog')).getByRole('button', { name: inboxText.deny });
  return { ...fixture, request, confirm };
}

async function startOwnerDecision(status = 204) {
  const fixture = await openOwnerDecision();
  const { request, confirm } = fixture;
  const delay = deferred();
  fixture.decide.mockImplementationOnce(async () => {
    await delay.pending;
    if (status === 204) {
      fixture.requests[0] = { ...request, status: 'denied', version: 'ee000000-1111-4111-a111-111111111111' };
    }
    return new HttpResponse(null, { status });
  });
  await fixture.user.click(confirm);
  await waitFor(() => expect(fixture.decide).toHaveBeenCalledExactlyOnceWith(request.id, 'deny', { accountId: owner, version: request.version }));
  return { ...fixture, delay };
}

async function revisitAccess(user: ReturnType<typeof userEvent.setup>, waitForGrants = true) {
  const nav = within(screen.getByRole('navigation', { name: shell.en.main }));
  await user.click(nav.getByRole('link', { name: shell.en.activity }));
  await waitFor(() => expect(screen.queryByRole('region', { name: t.title })).toBeNull());
  await user.click(nav.getByRole('link', { name: shell.en.access }));
  const view = await region();
  if (waitForGrants) await openButton(view, firstGrant);
  return view;
}

beforeEach(() => setLanguage('en'));
afterEach(() => {
  act(() => setLanguage('auto'));
  document.cookie = '__Host-XSRF-TOKEN=; Max-Age=0; path=/; Secure';
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('received request permission lookup on /grants', () => {
  it('checks only the selected same-named approval and opens its exact action review by keyboard', async () => {
    const fixture = renderReview();
    const first = serviceRequest(fixture.first, { confirmation: 'confirmed' });
    const second = serviceRequest(fixture.second, { id: otherRequestId, confirmation: undefined });
    fixture.requests.push(first, second);
    fixture.byRequest.mockImplementation((_account, requestId) => HttpResponse.json({
      ...verifiedDetail(requestId === first.id ? fixture.first : fixture.second), requestId,
    }));
    fixture.actions.mockImplementation(() => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: firstActionPage(),
    }));
    const view = await region();
    await openButton(view, firstGrant);
    const firstRow = await expandReceivedRequest(fixture, first);
    const row = await expandReceivedRequest(fixture, second);
    expect(firstRow.getByRole('button', { name: checkPermission })).toBeVisible();
    expect(fixture.byRequest).not.toHaveBeenCalled();
    expect(fixture.details).not.toHaveBeenCalled();
    expect(fixture.actions).not.toHaveBeenCalled();
    expect(view.queryByText(fixture.second.executionBinding)).toBeNull();

    const check = row.getByRole('button', { name: checkPermission });
    check.focus();
    await fixture.user.keyboard('{Enter}');
    expect(await view.findByText(fixture.second.executionBinding)).toBeVisible();
    expect(view.getByRole('heading', { name: t.title })).toHaveFocus();
    expect(view.getByText(second.id)).toBeVisible();
    expect(view.queryByText(first.id)).toBeNull();
    expect(view.getByText(secondGrant)).toBeVisible();
    expect(view.queryByText(firstGrant)).toBeNull();
    expect(fixture.byRequest).toHaveBeenCalledExactlyOnceWith(owner, second.id);
    expect(fixture.details).not.toHaveBeenCalled();
    expect(fixture.actions).not.toHaveBeenCalled();
    const lookup = fixture.reads.find(read => new URL(read.url).pathname.endsWith(`/by-request/${second.id}`))!;
    expect(lookup.method).toBe('GET');
    expect(lookup.cache).toBe('no-store');

    await fixture.user.click(view.getByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    expect(fixture.actions).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant, null);
    fixture.byRequest.mockImplementationOnce(() => HttpResponse.json({
      ...verifiedDetail({ ...fixture.second, grantId: replacementGrant, executionBinding: 'replacement' }),
      requestId: second.id,
    }));
    await fixture.user.click(view.getByRole('button', { name: t.backToDetail }));
    expect(await view.findByText(t.failed)).toBeVisible();
    expect(view.queryByText('replacement')).toBeNull();
    expect(view.queryByText(secondGrant)).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: t.back }));
    expect(await openButton(view, firstGrant)).toBeVisible();
    expect(await openButton(view, secondGrant)).toBeVisible();
    expect(fixture.byRequest.mock.calls).toEqual([[owner, second.id], [owner, second.id]]);
    expect(fixture.decide).not.toHaveBeenCalled();
  });
  it.each([
    ['matching', '2099-05-01T21:15:29.1234567Z'],
    ['earlier', '2099-05-01T20:15:29Z'],
  ] as const)('shows the %s permission deadline from a received request in localized UTC', async (_kind, expiresAt) => {
    const fixture = renderReview();
    // These instants fall on May 2 in the test runner's UTC+04:00 zone.
    const request = serviceRequest(fixture.first, {
      confirmation: 'confirmed', expiresAt: '2099-05-01T21:15:29.1234567+00:00',
    });
    fixture.requests.push(request);
    fixture.byRequest.mockImplementation(() => HttpResponse.json({
      ...verifiedDetail({ ...fixture.first, expiresAt }), requestId: request.id,
    }));

    const row = await expandReceivedRequest(fixture, request);
    for (const locale of ['en', 'ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const deadline = row.getByText(serviceRequestMessages[locale].expiresAt).nextElementSibling?.querySelector('time');
      expectAccessReviewTime(deadline, request.expiresAt, locale);
    }
    act(() => setLanguage('en'));
    await fixture.user.click(row.getByRole('button', { name: checkPermission }));
    const view = await region();
    expect(await view.findByText(fixture.first.executionBinding)).toBeVisible();
    for (const locale of ['en', 'ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const deadline = view.getByText(employeeGrantMessages[locale].expires).nextElementSibling?.querySelector('time');
      expectAccessReviewTime(deadline, expiresAt, locale);
    }
    expect(fixture.byRequest).toHaveBeenCalledExactlyOnceWith(owner, request.id);
  });

  it('checks access that lasts until revoked after its request deadline and shows no date', async () => {
    const fixture = renderReview();
    const item = { ...fixture.first, expiresAt: null };
    const request = serviceRequest(item, { confirmation: 'confirmed', accessUntilRevoked: true });
    expect(Date.parse(request.expiresAt)).toBeLessThan(Date.now());
    fixture.requests.push(request);
    fixture.byRequest.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(item), requestId: request.id }));

    const row = await expandReceivedRequest(fixture, request);
    await fixture.user.click(row.getByRole('button', { name: checkPermission }));
    const view = await region();
    expect(await view.findByText(item.executionBinding)).toBeVisible();
    for (const locale of ['ru', 'es', 'en'] as const) {
      act(() => setLanguage(locale));
      const expiry = view.getByText(employeeGrantMessages[locale].expires).nextElementSibling!;
      expect(expiry).toHaveTextContent(employeeGrantMessages[locale].untilRevoked);
      expect(expiry.querySelector('time')).toBeNull();
    }
  });

  it('localizes the check and limits it to current approvals eligible for activation', async () => {
    const fixture = renderReview();
    const approved = serviceRequest(fixture.first, { confirmation: 'confirmed' });
    const ineligible = ([
      { status: 'approved', confirmation: 'returnToApp' },
      { status: 'approved', confirmation: 'otherConfirmed' },
      { status: 'approved', confirmation: 'unavailable' },
      { status: 'approved', confirmation: 'confirmed', expiresAt: new Date(Date.now() - 1).toISOString() },
      { status: 'expired', confirmation: 'confirmed' },
      { status: 'pending', confirmation: null },
      { status: 'withdrawn', confirmation: null },
    ] satisfies Partial<ServiceRequestDto>[]).map((fields, index) =>
      serviceRequest(fixture.second, { ...fields, id: `aa000000-1111-4111-a111-11111111130${index}` }));
    fixture.requests.push(approved, ...ineligible);
    const row = await expandReceivedRequest(fixture, approved);
    for (const request of ineligible) {
      expect((await expandReceivedRequest(fixture, request)).queryByRole('button', { name: checkPermission })).toBeNull();
    }
    expect((await expandReceivedRequest(fixture, ineligible[3])).getByText(inboxText.expired)).toBeVisible();
    for (const [locale, name] of [
      ['en', checkPermission], ['ru', 'Проверить разрешение'], ['es', 'Comprobar permiso'],
    ] as const) {
      act(() => setLanguage(locale));
      expect(row.getByRole('button', { name })).toBeVisible();
      const inbox = within(screen.getByRole('region', { name: serviceRequestMessages[locale].received }));
      expect(inbox.getAllByRole('button', { name })).toHaveLength(1);
    }
    expect(fixture.byRequest).not.toHaveBeenCalled();
  });

  it('hides the check when the employee grant review switch is off', async () => {
    const fixture = renderReview(false);
    const request = serviceRequest(fixture.first, { confirmation: 'confirmed' });
    fixture.requests.push(request);
    const row = await expandReceivedRequest(fixture, request);
    expect(row.queryByRole('button', { name: checkPermission })).toBeNull();
    expect(fixture.byRequest).not.toHaveBeenCalled();
  });

  it.each([
    ['requestId', { requestId: otherRequestId }],
    ['employee', { grant: { employeeId: '11000000-1111-4111-a111-111111111222' } }],
    ['client', { grant: { clientId: 'registered-editor-app-very-long-same-prefix-02' } }],
    ['publication', { grant: { publicationId: '88000000-1111-4111-a111-111111111222' } }],
    ['mode', { grant: { mode: 'anonymousHttp' } }],
    ['grant deadline after the request deadline', { grant: { expiresAt: '2100-01-01T00:00:00.000Z' } }],
  ] as const)('rejects a response with a mismatched %s', async (_field, mismatch) => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { confirmation: 'confirmed' });
    fixture.requests.push(request);
    fixture.byRequest.mockImplementationOnce(() => HttpResponse.json({
      ...verifiedDetail(fixture.first), requestId: request.id,
      ...('grant' in mismatch ? { grant: { ...fixture.first, ...mismatch.grant } } : mismatch),
    }));
    const row = await expandReceivedRequest(fixture, request);
    await fixture.user.click(row.getByRole('button', { name: checkPermission }));
    const view = await region();
    expect(await view.findByText(t.failed)).toBeVisible();
    expect(view.queryByText(fixture.first.executionBinding)).toBeNull();
    expect(view.queryByRole('button', { name: t.viewActions })).toBeNull();
    expect(fixture.details).not.toHaveBeenCalled();
    expect(fixture.actions).not.toHaveBeenCalled();
  });

  it('clears a prior response during recheck and keeps it hidden after failure, revocation or a foreign account', async () => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { confirmation: 'confirmed' });
    fixture.requests.push(request);
    const detail = { ...verifiedDetail(fixture.first), requestId: request.id };
    fixture.byRequest.mockImplementationOnce(() => HttpResponse.json(detail));
    const row = await expandReceivedRequest(fixture, request);
    const view = await region();
    await fixture.user.click(row.getByRole('button', { name: checkPermission }));
    expect(await view.findByText(fixture.first.executionBinding)).toBeVisible();
    for (const [response, message] of [
      [new HttpResponse(null, { status: 503 }), t.failed],
      [new HttpResponse(null, { status: 404 }), t.requestUnavailable],
      [HttpResponse.json({ ...detail, accountId: otherOwner }), t.accountChanged],
    ] as const) {
      const pending = deferred();
      fixture.byRequest.mockImplementationOnce(async () => {
        await pending.pending;
        return response;
      });
      try {
        await fixture.user.click(row.getByRole('button', { name: checkPermission }));
        expect(view.getByText(t.checking)).toBeVisible();
        expect(view.queryByText(fixture.first.executionBinding)).toBeNull();
      } finally {
        pending.release();
      }
      expect(await view.findByText(message)).toBeVisible();
      expect(view.queryByText(firstGrant)).toBeNull();
      expect(view.queryByRole('button', { name: t.viewActions })).toBeNull();
    }
    expect(fixture.byRequest.mock.calls).toEqual(Array.from({ length: 4 }, () => [owner, request.id]));
  });

  it('ignores a delayed response for a different request after selecting a newer row', async () => {
    const fixture = renderReview();
    const first = serviceRequest(fixture.first, { confirmation: 'confirmed' });
    const second = serviceRequest(fixture.second, { id: otherRequestId, confirmation: 'confirmed' });
    fixture.requests.push(first, second);
    const firstRow = await expandReceivedRequest(fixture, first);
    const secondRow = await expandReceivedRequest(fixture, second);
    const view = await region();
    const pending = deferred();
    fixture.byRequest.mockImplementationOnce(async () => {
      await pending.pending;
      return HttpResponse.json({ ...verifiedDetail(fixture.first), requestId: first.id });
    }).mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), requestId: second.id }));
    try {
      await fixture.user.click(firstRow.getByRole('button', { name: checkPermission }));
      await waitFor(() => expect(fixture.byRequest).toHaveBeenCalledExactlyOnceWith(owner, first.id));
      const oldRead = fixture.reads.find(read => new URL(read.url).pathname.endsWith(`/by-request/${first.id}`))!;
      await fixture.user.click(secondRow.getByRole('button', { name: checkPermission }));
      expect(await view.findByText(fixture.second.executionBinding)).toBeVisible();
      expect(oldRead.signal.aborted).toBe(true);
    } finally {
      await act(async () => pending.release());
    }
    expect(view.getByText(fixture.second.executionBinding)).toBeVisible();
    expect(view.queryByText(fixture.first.executionBinding)).toBeNull();
    expect(fixture.byRequest.mock.calls).toEqual([[owner, first.id], [owner, second.id]]);
  });

  it('drops an in-flight lookup when the signed-in account changes', async () => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { confirmation: 'confirmed' });
    fixture.requests.push(request);
    const row = await expandReceivedRequest(fixture, request);
    const pending = deferred();
    fixture.byRequest.mockImplementationOnce(async () => {
      await pending.pending;
      return HttpResponse.json({ ...verifiedDetail(fixture.first), requestId: request.id });
    });
    try {
      await fixture.user.click(row.getByRole('button', { name: checkPermission }));
      await waitFor(() => expect(fixture.byRequest).toHaveBeenCalledExactlyOnceWith(owner, request.id));
      const oldRead = fixture.reads.find(read => new URL(read.url).pathname.endsWith(`/by-request/${request.id}`))!;
      fixture.account.id = otherOwner;
      fixture.rows.splice(0, 2, grant({ grantId: replacementGrant, employeeName: 'Other employee' }));
      fixture.requests.splice(0);
      await act(() => fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
      expect(await screen.findByText('Other employee')).toBeVisible();
      expect(oldRead.signal.aborted).toBe(true);
    } finally {
      await act(async () => pending.release());
    }
    expect((await region()).queryByText(fixture.first.executionBinding)).toBeNull();
    expect(screen.queryByRole('button', { name: checkPermission })).toBeNull();
    expect(fixture.byRequest).toHaveBeenCalledTimes(1);
  });

  it('removes the checked card and the request action when their shared deadline passes', async () => {
    const fixture = renderReview();
    const item = { ...fixture.first, expiresAt: new Date(Date.now() + 1_200).toISOString() };
    const request = serviceRequest(item, { confirmation: 'confirmed' });
    fixture.requests.push(request);
    fixture.byRequest.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(item), requestId: request.id }));
    const row = await expandReceivedRequest(fixture, request);
    const view = await region();
    await fixture.user.click(row.getByRole('button', { name: checkPermission }));
    expect(await view.findByText(item.executionBinding)).toBeVisible();
    await waitFor(() => expect(view.queryByText(item.executionBinding)).toBeNull(), { timeout: 3_000 });
    expect(view.queryByRole('button', { name: t.viewActions })).toBeNull();
    expect(await row.findByText(inboxText.expired, {}, { timeout: 3_000 })).toBeVisible();
    expect(row.queryByRole('button', { name: checkPermission })).toBeNull();
    expect(fixture.byRequest).toHaveBeenCalledTimes(1);
  });
});

describe('employee grant review on /grants', () => {
  it.each([false, null, 'true'])('does not read the owner inventory if the feature is not explicitly true (%s)', async enabled => {
    const { lists, details, client } = renderReview(enabled);
    await screen.findByText('No personal permissions yet');
    await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.status).toBe('success'));
    expect(screen.queryByRole('region', { name: t.title })).toBeNull();
    expect(lists).not.toHaveBeenCalled();
    expect(details).not.toHaveBeenCalled();
  });

  it('opens the exact same-named app by keyboard and re-reads the original page on return', async () => {
    const fixture = renderReview();
    const view = await region();
    const second = await openButton(view, secondGrant);
    expect(view.getByText(fixture.first.clientId)).toBeVisible();
    expect(view.getByText(fixture.second.clientId)).toBeVisible();
    expect(view.getByText(fixture.first.serverId)).toBeVisible();
    expect(view.getByText(fixture.second.serverId)).toBeVisible();
    expect(view.getByText(t.scope)).toBeVisible();
    expect(view.getByText(`…${firstGrant.slice(-8)}`)).toBeVisible();
    expect(view.getByText(`…${secondGrant.slice(-8)}`)).toBeVisible();
    expect(fixture.lists).toHaveBeenCalledExactlyOnceWith(owner, null);
    const pending = deferred();
    fixture.details.mockImplementationOnce(async () => {
      await pending.pending;
      return HttpResponse.json({ ...envelope(), grant: fixture.second });
    });
    second.focus();
    await fixture.user.keyboard('{Enter}');
    expect(view.getByText(t.checking)).toBeVisible();
    expect(view.queryByText(fixture.first.clientId)).toBeNull();
    expect(view.queryByText(fixture.second.clientId)).toBeNull();
    expect(await view.findByRole('button', { name: t.back })).toBeVisible();
    await waitFor(() => expect(fixture.details).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant));
    pending.release();
    expect(await view.findByText(fixture.second.executionBinding)).toBeVisible();
    expect(view.getByText(fixture.second.publicationId)).toBeVisible();
    expect(view.getByText(t.anonymousHttp)).toBeVisible();
    expect(view.queryByText(fixture.first.clientId)).toBeNull();
    expect(view.getByText(secondGrant)).toBeVisible();
    for (const request of fixture.reads) {
      expect(request.method).toBe('GET');
      expect(request.cache).toBe('no-store');
      expect(request.redirect).toBe('error');
    }
    expect(screen.getByText('No personal permissions yet')).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.back }));
    expect(await openButton(view, firstGrant)).toBeVisible();
    expect(fixture.lists).toHaveBeenCalledTimes(2);
  });

  it('expands grant suffix collisions and full identities for same-named employees, Spaces and organizations', async () => {
    const fixture = renderReview();
    const sameSuffix = `ffff${firstGrant.slice(4)}`;
    fixture.rows[1] = {
      ...fixture.second, grantId: sameSuffix,
      employeeId: '11000000-1111-4111-a111-111111111222',
      organizationId: '55000000-1111-4111-a111-111111111222',
      spaceId: '66000000-1111-4111-a111-111111111222',
    };
    const view = await region();
    await openButton(view, firstGrant);
    expect(view.getByText(firstGrant)).toBeVisible();
    expect(view.getByText(sameSuffix)).toBeVisible();
    for (const row of fixture.rows) {
      expect(view.getByText(row.employeeId)).toBeVisible();
      expect(view.getByText(row.organizationId)).toBeVisible();
      expect(view.getByText(row.spaceId)).toBeVisible();
    }
  });

  it('keeps an old permission closed when reissued under the same activation, with the other permission intact', async () => {
    const fixture = renderReview();
    const view = await region();
    await fixture.user.click(await openButton(view, firstGrant));
    expect(await view.findByText(fixture.first.executionBinding)).toBeVisible();
    fixture.rows[0] = { ...fixture.first, grantId: replacementGrant, executionBinding: 'replacement' };
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(t.gone)).toBeVisible();
    expect(view.queryByText(firstGrant)).toBeNull();
    expect(view.queryByText(replacementGrant)).toBeNull();
    expect(view.queryByText('replacement')).toBeNull();
    expect(fixture.details.mock.calls).toEqual([
      [owner, fixture.first.activationId, firstGrant], [owner, fixture.first.activationId, firstGrant],
    ]);
    await fixture.user.click(view.getByRole('button', { name: t.back }));
    expect(await openButton(view, replacementGrant)).toBeVisible();
    expect(await openButton(view, secondGrant)).toBeVisible();
    expect(view.queryByRole('button', { name: new RegExp(firstGrant) })).toBeNull();
  });

  it('rejects a response for another exact grant or another account', async () => {
    const fixture = renderReview();
    const view = await region();
    fixture.details.mockImplementationOnce(() => HttpResponse.json({
      ...envelope(), grant: { ...fixture.first, grantId: replacementGrant },
    }));
    await fixture.user.click(await openButton(view, firstGrant));
    expect(await view.findByText(t.failed)).toBeVisible();
    expect(view.queryByText(replacementGrant)).toBeNull();
    fixture.details.mockImplementationOnce(() => HttpResponse.json({ ...envelope(otherOwner), grant: fixture.first }));
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(t.accountChanged)).toBeVisible();
    expect(view.queryByText(firstGrant)).toBeNull();
  });

  it('drops visible details while rechecking on window focus, and after a failed recheck', async () => {
    const fixture = renderReview();
    const view = await region();
    await fixture.user.click(await openButton(view, firstGrant));
    expect(await view.findByText(fixture.first.executionBinding)).toBeVisible();
    const pending = deferred();
    fixture.details.mockImplementationOnce(async () => {
      await pending.pending;
      return new HttpResponse(null, { status: 503 });
    });
    act(() => window.dispatchEvent(new Event('focus')));
    expect(view.queryByText(fixture.first.executionBinding)).toBeNull();
    await waitFor(() => expect(fixture.details).toHaveBeenCalledTimes(2));
    expect(view.getByText(t.checking)).toBeVisible();
    pending.release();
    expect(await view.findByText(t.failed)).toBeVisible();
    expect(view.queryByText(fixture.first.executionBinding)).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(fixture.first.executionBinding)).toBeVisible();
    expect(fixture.details).toHaveBeenCalledTimes(3);
  });

  it('ignores a delayed response for the prior account after the account changes', async () => {
    const fixture = renderReview();
    const view = await region();
    const pending = deferred();
    fixture.details.mockImplementationOnce(async () => {
      await pending.pending;
      return HttpResponse.json({ ...envelope(), grant: fixture.first });
    });
    await fixture.user.click(await openButton(view, firstGrant));
    await waitFor(() => expect(fixture.details).toHaveBeenCalledTimes(1));
    fixture.account.id = otherOwner;
    fixture.rows.splice(0, 2, grant({ grantId: replacementGrant, employeeName: 'Other employee', clientId: 'other-app' }));
    await act(() => fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
    expect(await screen.findByText('Other employee')).toBeVisible();
    pending.release();
    await waitFor(() => expect(fixture.lists).toHaveBeenLastCalledWith(otherOwner, null));
    expect(screen.queryByText(fixture.first.clientId)).toBeNull();
    expect(screen.queryByText(firstGrant)).toBeNull();
    expect(screen.queryByText(fixture.first.executionBinding)).toBeNull();
  });

  it('removes the section if the refreshed feature switch is disabled', async () => {
    const fixture = renderReview();
    const view = await region();
    await fixture.user.click(await openButton(view, firstGrant));
    expect(await view.findByText(fixture.first.executionBinding)).toBeVisible();
    fixture.account.enabled = false;
    await act(() => fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
    await waitFor(() => expect(screen.queryByRole('region', { name: t.title })).toBeNull());
    expect(screen.queryByText(fixture.first.executionBinding)).toBeNull();
    expect(screen.getByText('No personal permissions yet')).toBeVisible();
  });

  it('reads the next page with the opaque cursor and discards all data from the first page', async () => {
    const fixture = renderReview();
    const cursor = 'opaque+/=?& cursor';
    fixture.lists.mockImplementation((_account, after) => HttpResponse.json({
      ...envelope(), grants: after === null ? [fixture.first] : [fixture.second], next: after === null ? cursor : null,
    }));
    const view = await region();
    expect(await openButton(view, firstGrant)).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    expect(await openButton(view, secondGrant)).toBeVisible();
    expect(fixture.lists).toHaveBeenLastCalledWith(owner, cursor);
    expect(view.queryByRole('button', { name: new RegExp(firstGrant) })).toBeNull();
    expect(view.queryByText(`…${firstGrant.slice(-8)}`)).toBeNull();
    expect(view.queryByRole('button', { name: t.next })).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: t.first }));
    expect(await openButton(view, firstGrant)).toBeVisible();
    expect(fixture.lists).toHaveBeenLastCalledWith(owner, null);
  });

  it('opens actions only after explicit selection of verified evidence and supports an older server', async () => {
    const fixture = renderReview();
    const view = await region();
    await fixture.user.click(await openButton(view, firstGrant));
    expect(await view.findByText(t.actionListUnconfirmed)).toBeVisible();
    expect(view.queryByRole('button', { name: t.viewActions })).toBeNull();
    expect(fixture.actions).not.toHaveBeenCalled();
    await fixture.user.click(view.getByRole('button', { name: t.back }));
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    await fixture.user.click(await openButton(view, secondGrant));
    const openActions = await view.findByRole('button', { name: t.viewActions });
    expect(fixture.actions).not.toHaveBeenCalled();
    await fixture.user.click(openActions);
    expect(await view.findByText(t.actionUnavailable)).toBeVisible();
    expect(fixture.actions).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant, null);
    await fixture.user.click(view.getByRole('button', { name: t.backToDetail }));
    expect(await view.findByRole('button', { name: t.viewActions })).toBeVisible();
  });

  it('shows actions, their explicit comparison status and reported source metadata', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation((_account, _activationId, _grantId, after) => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: after === null ? firstActionPage() : lastActionPage(),
    }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    expect(view.getByText(t.actionScope)).toBeVisible();
    expect(view.getByText(t.actionListVerified)).toBeVisible();
    const count = view.getByText('Comparison rows 1–20 of 21');
    expect(count).toBeVisible();
    expect(view.getByText(t.actionScope).compareDocumentPosition(count) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(view.queryByRole('button', { name: 'Go to results' })).toBeNull();
    expect(view.getByText(t.actionBaseline)).toBeVisible();
    await fixture.user.click(view.getByText(t.identifiers));
    for (const id of [fixture.second.clientId, fixture.second.serverId, fixture.second.spaceId, fixture.second.executionBinding]) {
      expect(view.getByText(id)).toBeVisible();
    }
    const changed = view.getByText('changed-action').closest('li')!;
    const row = within(changed);
    expect(row.getByText(t.changed)).toBeVisible();
    expect(row.getByText([t.inputSchema, t.outputSchema, t.titles, t.annotations, t.other].join(', '))).toBeVisible();
    for (const status of [t.added, t.removed, t.sameAfterGap, t.nameUnavailable]) expect(view.getByText(status)).toBeVisible();
    expect(view.getAllByText(t.same)).toHaveLength(16);
    await fixture.user.click(row.getByText(t.actionMetadata));
    expect(changed.querySelector('details')).toHaveAttribute('open');
    expect(row.getByText('Previous title')).toBeVisible();
    expect(row.getByText('&lt;img&gt; current').textContent).toEqual('&lt;img&gt;   current');
    expect(row.getByText('&lt;img&gt; current').tagName).toBe('BDI');
    expect(changed.querySelector('img')).toBeNull();
    expect(row.getByText(t.hintYes)).toBeVisible();
    expect(row.getAllByText(t.hintNo)).toHaveLength(2);
    expect(row.getAllByText(t.unknown)).toHaveLength(5);
    expect(view.getByText(t.metadataCaveat)).toBeVisible();
    const added = within(view.getByText('added-action').closest('li')!);
    await fixture.user.click(added.getByText(t.actionMetadata));
    expect(added.getByText(t.absentSource)).toBeVisible();
    expect(added.queryByText(t.noPreviousSource)).toBeNull();
  });

  it.each(['en', 'ru', 'es'] as const)(
    'compares both reported titles independently, their precise source flags and service-wide scope (%s)', async locale => {
      act(() => setLanguage(locale));
      const m = employeeGrantMessages[locale];
      const fixture = renderReview();
      fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
      fixture.actions.mockImplementation((_account, _activation, _grant, after) => HttpResponse.json({
        ...verifiedDetail(fixture.second), comparison: after === null ? separateFirstPage() : separateLastPage(),
      }));
      const view = within(await screen.findByRole('region', { name: m.title }));
      await fixture.user.click(await openButton(view, secondGrant));
      await fixture.user.click(await view.findByRole('button', { name: m.viewActions }));
      const changed = (await view.findByText('only-annotation-changed')).closest('li')!;
      const row = within(changed);
      const comparison = changed.closest('[data-employee-action-view]')!;
      expect(comparison).toHaveAttribute('data-employee-action-view', 'separateTitles');
      expect(comparison.querySelectorAll('[data-employee-action-row]')).toHaveLength(10);
      expect(view.getByText(m.actionRange.replace('{from}', '1').replace('{to}', '10').replace('{total}', '11'))).toBeVisible();
      expect(view.getAllByText(m.actionScope)).toHaveLength(1);
      expect(view.getByText(m.hintPolicyAsReported)).toBeVisible();
      expect(view.getByText(m.separateSearchScope)).toBeVisible();
      expect(view.queryByText(m.legacySearchScope)).toBeNull();
      expect(row.getByText(m.sourceRoutingName)).toBeVisible();
      expect(row.getByText([m.titles, m.annotations].join(', '))).toBeVisible();
      const summary = row.getByText(m.actionMetadata);
      summary.focus();
      expect(summary).toHaveFocus();
      // jsdom does not implement keyboard activation of native summaries.
      await fixture.user.click(summary);
      expect(summary.closest('details')).toHaveAttribute('open');
      const previous = within(changed.querySelector('[data-employee-action-source="previous"]')!);
      const current = within(changed.querySelector('[data-employee-action-source="current"]')!);
      expect(previous.getByText(m.previousSource)).toBeVisible();
      expect(current.getByText(m.currentSource)).toBeVisible();
      function field(version: string, name: string) {
        return changed.querySelector(`[data-employee-action-source="${version}"] [data-employee-action-title="${name}"]`)!;
      }
      expect(field('previous', 'title')).toHaveTextContent(m.sourceTitleSeparate + 'Same title');
      expect(field('current', 'title')).toHaveTextContent(m.sourceTitleSeparate + 'Same title');
      expect(field('previous', 'annotationTitle')).toHaveTextContent(m.sourceAnnotationTitle + oldAnnotationTitle);
      expect(field('current', 'annotationTitle')).toHaveTextContent(m.sourceAnnotationTitle + newAnnotationTitle);
      expect(previous.getByText(m.hintNo)).toBeVisible();
      expect(current.getByText(m.hintNo)).toBeVisible();
      expect(current.getAllByText(m.unknown)).toHaveLength(2);
      expect(previous.getByText(m.hintYes)).toBeVisible();
      expect(current.getByText(m.hintYes)).toBeVisible();
      expect(changed.querySelector('[data-employee-action-title="legacy"]')).toBeNull();

      const missing = (view.getByText('primary-missing')).closest('li')!;
      await fixture.user.click(within(missing).getByText(m.actionMetadata));
      expect(missing.querySelector('[data-employee-action-title="title"]')).toHaveTextContent(m.sourceTitleSeparate + m.unknown);
      expect(missing.querySelector('[data-employee-action-title="annotationTitle"]')).toHaveTextContent(longTitle);
      const removed = within(view.getByText('retired-action').closest('li')!);
      expect(removed.getByText(m.removedHistorical)).toBeVisible();
      await fixture.user.click(removed.getByText(m.actionMetadata));
      expect(removed.getByText(m.absentSource)).toBeVisible();

      await fixture.user.click(view.getByRole('button', { name: m.next }));
      expect(view.queryByText(oldAnnotationTitle)).toBeNull();
      expect((await view.findByText(longName)).closest('li')!.querySelector('details')).not.toHaveAttribute('open');
      expect(view.getByText(m.actionRange.replace('{from}', '11').replace('{to}', '11').replace('{total}', '11'))).toBeVisible();
      expect(view.queryByRole('button', { name: m.next })).toBeNull();
      expect(fixture.actions.mock.calls).toEqual([
        [owner, fixture.second.activationId, secondGrant, null],
        [owner, fixture.second.activationId, secondGrant, actionCursor],
      ]);
      const actionReads = fixture.reads.filter(read => new URL(read.url).pathname.endsWith('/actions'));
      expect(actionReads).toHaveLength(2);
      for (const read of actionReads) {
        expect(read.headers.get('X-Korat-Action-View')).toBe('2');
        expect(read.headers.get('X-Korat-Action-Fields')).toBe('1');
      }
      for (const read of fixture.reads.filter(read => !new URL(read.url).pathname.endsWith('/actions'))) {
        expect(read.headers.get('X-Korat-Action-View')).toBeNull();
        expect(read.headers.get('X-Korat-Action-Fields')).toBeNull();
      }
      expect(fixture.decide).not.toHaveBeenCalled();
    },
  );

  it.each(['en', 'ru', 'es'] as const)('displays only bounded declared field changes separately (%s)', async locale => {
    act(() => setLanguage(locale));
    const m = employeeGrantMessages[locale];
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation((_account, _activation, _grant, after) => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: after === null ? fieldFirstPage() : {
        ...fieldProjection, offset: 10, totalCount: 11, hasBaseline: true, rows: [separateRow('last-field')], next: null,
      },
    }));
    const view = within(await screen.findByRole('region', { name: m.title }));
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: m.viewActions }));
    const row = (await view.findByText('field-review')).closest('li')!;
    expect(row.closest('[data-employee-action-view]')).toHaveAttribute('data-employee-action-view', 'fieldChanges');
    const input = within(row.querySelector('[data-employee-action-fields="input"]')!);
    const output = within(row.querySelector('[data-employee-action-fields="output"]')!);
    const summary = input.getByText(m.inputFieldChanges);
    summary.focus();
    expect(summary).toHaveFocus();
    await fixture.user.click(summary);
    await fixture.user.click(output.getByText(m.outputFieldChanges));
    const field = (name: string) => within(row).getByText(name).closest('[data-employee-action-field-item]')!;
    expect(field('accountId')).toHaveTextContent(m.fieldAddedRequired);
    expect(field('quantity')).toHaveTextContent(m.fieldNowRequired + ' · ' + m.fieldDefinitionChanged);
    expect(field('поле٣')).toHaveTextContent(m.fieldNowOptional);
    expect(field('receipt')).toHaveTextContent(m.fieldRemovedRequired);
    expect(field('status')).toHaveTextContent(m.fieldDefinitionChanged);
    expect(field('𐐀')).toHaveTextContent(m.fieldAddedOptional);
    expect(input.getByText(m.fieldOmitted.replace('{count}', '2'))).toBeVisible();
    expect(input.getByText(m.fieldOtherChanges)).toBeVisible();
    expect(output.queryByText(m.fieldOtherChanges)).toBeNull();
    const unavailable = within(view.getByText('unavailable-review').closest('li')!);
    await fixture.user.click(unavailable.getByText(m.inputFieldChanges));
    expect(unavailable.getByText(m.fieldDetailsUnavailable)).toBeVisible();
    const other = within(view.getByText('other-review').closest('li')!);
    await fixture.user.click(other.getByText(m.outputFieldChanges));
    expect(other.getByText(m.fieldOtherChanges)).toBeVisible();
    expect(view.getByText(m.nameUnavailable).closest('li')!.querySelector('[data-employee-action-fields]')).toBeNull();
    expect(view.getByText('unrelated-review').closest('li')!.querySelector('[data-employee-action-fields]')).toBeNull();
    expect(view.getByText(m.separateSearchScope)).toBeVisible();
    expect(view.getByText(m.actionScope)).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: m.next }));
    expect(view.queryByText('accountId')).toBeNull();
    expect(await view.findByText('last-field')).toBeVisible();
    expect(fixture.decide).not.toHaveBeenCalled();
  });

  it.each([
    ['missing eligible key', (row: EmployeeActionRow) => { delete row.inputFields; }],
    ['wrong-side key', (row: EmployeeActionRow) => { row.changes = ['outputSchema']; }],
    ['suppressed name', (row: EmployeeActionRow) => { row.name = null; }],
    ['unavailable with payload', (row: EmployeeActionRow) => { Object.assign(row.inputFields!, { unavailable: true }); }],
    ['null summary', (row: EmployeeActionRow) => { Object.assign(row, { inputFields: null }); }],
    ['empty diff', (row: EmployeeActionRow) => { row.inputFields = { items: [], omittedCount: 0, otherChanges: false }; }],
    ['over limit', (row: EmployeeActionRow) => { Object.assign(row.inputFields!, { omittedCount: 510 }); }],
    ['invalid count', (row: EmployeeActionRow) => { Object.assign(row.inputFields!, { omittedCount: 1.5 }); }],
    ['invalid otherChanges', (row: EmployeeActionRow) => { Object.assign(row.inputFields!, { otherChanges: 'true' }); }],
    ...[
      { name: 'nested.path' }, { name: '9digit' }, { name: 'a²' }, { name: 'á' },
      { name: '\u115f' }, { name: 'x\u200b' }, { name: 'a'.repeat(33) },
      { previousRequired: null, currentRequired: null },
      { previousRequired: null, currentRequired: true, definitionChanged: true },
      { previousRequired: true, currentRequired: true, definitionChanged: false },
      { previousRequired: 'false' }, { definitionChanged: 1 }, { description: 'excluded' },
    ].map(overrides => [JSON.stringify(overrides), (row: EmployeeActionRow) => {
      if (row.inputFields && 'items' in row.inputFields) Object.assign(row.inputFields.items[0], overrides);
    }] as const),
    ['duplicate', (row: EmployeeActionRow) => {
      if (row.inputFields && 'items' in row.inputFields) row.inputFields.items[1].name = row.inputFields.items[0].name;
    }],
    ['non-ordinal', (row: EmployeeActionRow) => {
      if (row.inputFields && 'items' in row.inputFields) row.inputFields.items.reverse();
    }],
    ['too many items', (row: EmployeeActionRow) => {
      if (row.inputFields && 'items' in row.inputFields) row.inputFields.items.push({ ...row.inputFields.items[0], name: '𐐀' });
    }],
  ] as const)('rejects an invalid field projection (%s)', async (_problem, mutate) => {
    const item = grant({ mode: 'anonymousHttp' });
    const comparison = fieldFirstPage();
    mutate(comparison.rows[0]);
    server.use(http.get(`${endpoint}/:activationId/actions`, () => HttpResponse.json({ ...verifiedDetail(item), comparison })));
    const target: GrantReviewTarget = { kind: 'actions', activationId: item.activationId, grantId: item.grantId,
      query: null, changesOnly: false, after: null, offset: 0 };
    const hook = renderHook(() => useEmployeeGrantSnapshot(owner, target));
    await waitFor(() => expect(hook.result.current.status).toBe('failed'));
    expect(JSON.stringify(hook.result.current)).not.toContain('accountId');
  });

  it.each(['separateTitles', 'fieldChanges'] as const)('keeps the extended search projection across changes-only and subsequent pages (%s)', async projection => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: projection === 'fieldChanges' ? fieldFirstPage() : separateFirstPage() }));
    const matches = Array.from({ length: 11 }, (_, index) => separateRow(`match-${index}`, {
      status: 'changed', changes: projection === 'fieldChanges' ? ['titles', 'annotations', 'inputSchema'] : ['titles', 'annotations'],
      ...(projection === 'fieldChanges' ? { inputFields: fieldRow().inputFields } : {}),
      current: separateSource({ title: 'Unchanged', annotationTitle: 'New annotation' }),
      previous: separateSource({ title: 'Unchanged', annotationTitle: oldAnnotationTitle }),
    }));
    fixture.search.mockImplementation((_account, _activation, _grant, body) => {
      const after = (body as { after?: string }).after;
      return HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
        ...separateProjection, projection, offset: after ? 10 : 0, totalCount: 11, unfilteredTotalCount: 40,
        hasBaseline: true, next: after ? null : actionCursor, changesOnly: true,
        rows: after ? matches.slice(10) : matches.slice(0, 10),
      } });
    });
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText(projection === 'fieldChanges' ? 'field-review' : 'only-annotation-changed')).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.actionChangesOnly }));
    expect(await view.findByText('match-0')).toBeVisible();
    const input = view.getByRole('textbox', { name: t.actionSearchLabelSeparate });
    await fixture.user.type(input, oldAnnotationTitle);
    await fixture.user.keyboard('{Enter}');
    await waitFor(() => expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant,
      { changesOnly: true, query: oldAnnotationTitle }));
    expect(await view.findByText('Matched 11 of 40 · Showing 1–10')).toBeVisible();
    const row = within(view.getByText('match-0').closest('li')!);
    await fixture.user.click(row.getByText(t.actionMetadata));
    expect(row.getByText(oldAnnotationTitle)).toBeVisible();
    if (projection === 'fieldChanges') {
      await fixture.user.click(row.getByText(t.inputFieldChanges));
      expect(row.getByText('accountId')).toBeVisible();
    }
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    expect(view.queryByText('match-0')).toBeNull();
    expect((await view.findByText('match-10')).closest('li')!.querySelector('details')).not.toHaveAttribute('open');
    expect(view.getByText('Matched 11 of 40 · Showing 11')).toBeVisible();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant,
      { query: oldAnnotationTitle, changesOnly: true, after: actionCursor });
    const posts = fixture.reads.filter(read => read.method === 'POST');
    expect(posts).toHaveLength(3);
    expect(posts.every(read => read.headers.get('X-Korat-Action-View') === '2' && read.headers.get('X-Korat-Action-Fields') === '1')).toBe(true);
    expect(posts.every(read => read.cache === 'no-store' && read.redirect === 'error')).toBe(true);
  });

  it('keeps old labels unclassified and replaces open details when a fresh read upgrades the view', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: firstActionPage() }))
      .mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: separateFirstPage() }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    const legacy = (await view.findByText('changed-action')).closest('li')!;
    expect(legacy.closest('[data-employee-action-view]')).toHaveAttribute('data-employee-action-view', 'legacy');
    expect(view.getByText(t.legacySearchScope)).toBeVisible();
    await fixture.user.click(within(legacy).getByText(t.actionMetadata));
    expect(legacy.querySelector('[data-employee-action-title="legacy"]')).toHaveTextContent(t.sourceLegacyLabel + 'Previous title');
    expect(legacy.querySelector('[data-employee-action-title="title"]')).toBeNull();
    expect(legacy.querySelector('[data-employee-action-title="annotationTitle"]')).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(view.queryByText('Previous title')).toBeNull();
    const changed = (await view.findByText('only-annotation-changed')).closest('li')!;
    expect(changed.closest('[data-employee-action-view]')).toHaveAttribute('data-employee-action-view', 'separateTitles');
    expect(changed.querySelector('details')).not.toHaveAttribute('open');
    await fixture.user.click(within(changed).getByText(t.actionMetadata));
    expect(within(changed).getByText(oldAnnotationTitle)).toBeVisible();
    await fixture.user.selectOptions(screen.getByRole('combobox', { name: shell.en.language }), 'ru');
    const ru = employeeGrantMessages.ru;
    const translated = view.getByText('only-annotation-changed').closest('li')!;
    expect(translated.querySelector('details')).not.toHaveAttribute('open');
    expect(within(translated).getByText(oldAnnotationTitle)).not.toBeVisible();
    await fixture.user.click(within(translated).getByText(ru.actionMetadata));
    expect(within(translated).getByText(oldAnnotationTitle)).toBeVisible();
    expect(within(translated).getAllByText(ru.sourceAnnotationTitle)).toHaveLength(2);
    expect(fixture.actions).toHaveBeenCalledTimes(2);
  });

  it.each([
    ['legacy', 'separateTitles', 'search'],
    ['separateTitles', 'legacy', 'search'],
    ['legacy', 'separateTitles', 'next'],
    ['separateTitles', 'legacy', 'next'],
    ['fieldChanges', 'separateTitles', 'search'],
    ['separateTitles', 'fieldChanges', 'search'],
    ['fieldChanges', 'legacy', 'next'],
    ['legacy', 'fieldChanges', 'next'],
  ] as const)('locks the comparison on a mixed-version response (%s to %s, %s)', async (initial, next, mode) => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    const initialPage = initial === 'legacy' ? firstActionPage() : initial === 'fieldChanges' ? fieldFirstPage() : separateFirstPage();
    const row = next === 'legacy' ? actionRow('mixed-row') : separateRow('mixed-row');
    const offset = mode === 'search' ? 0 : initialPage.rows.length;
    const mixed = { ...(next === 'legacy' ? {} : next === 'fieldChanges' ? fieldProjection : separateProjection), offset, totalCount: offset + 1,
      ...(mode === 'search' ? { unfilteredTotalCount: 40 } : {}), hasBaseline: true, rows: [row], next: null };
    fixture.actions.mockImplementation((_account, _activation, _grant, after) => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: after === null ? initialPage : mixed,
    }));
    fixture.search.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: mixed }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    const name = initialPage.rows[0].name!;
    const initialRow = within((await view.findByText(name)).closest('li')!);
    await fixture.user.click(initialRow.getByText(t.actionMetadata));
    if (mode === 'search') {
      const label = initial === 'legacy' ? t.actionSearchLabel : t.actionSearchLabelSeparate;
      await fixture.user.type(view.getByRole('textbox', { name: label }), 'mixed-row{Enter}');
    } else await fixture.user.click(view.getByRole('button', { name: t.next }));
    expect(await view.findByText(t.failed)).toBeVisible();
    expect(view.queryByText(name)).toBeNull();
    expect(view.queryByText('mixed-row')).toBeNull();
    expect(view.queryByText(oldAnnotationTitle)).toBeNull();
    expect(view.queryByRole('textbox')).toBeNull();
    expect(view.queryByRole('button', { name: t.next })).toBeNull();
    expect(view.queryByRole('button', { name: t.first })).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(name)).toBeVisible();
  });

  it.each(['offline', 'account recheck'] as const)(
    'blocks automatic action reads after an invalid filtered response during %s', async trigger => {
      const fixture = renderReview();
      fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
      fixture.actions.mockImplementation(() => HttpResponse.json({
        ...verifiedDetail(fixture.second), comparison: separateFirstPage(),
      }));
      fixture.search.mockImplementationOnce(() => HttpResponse.json({
        ...verifiedDetail(fixture.second), comparison: {
          offset: 0, totalCount: 1, unfilteredTotalCount: 24, hasBaseline: true,
          rows: [actionRow('my-query')], next: null,
        },
      })).mockImplementation((_account, _activation, _grant, body) => HttpResponse.json({
        ...verifiedDetail(fixture.second), comparison: {
          ...separateProjection, offset: 0, totalCount: 1, unfilteredTotalCount: 24, hasBaseline: true,
          rows: [separateRow((body as { query: string }).query + '-primary')], next: null,
        },
      }));
      const view = await region();
      await fixture.user.click(await openButton(view, secondGrant));
      await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
      await fixture.user.type(await view.findByRole('textbox', { name: t.actionSearchLabelSeparate }), 'my-query{Enter}');
      expect(await view.findByText(t.failed)).toBeVisible();
      expect(view.queryByRole('textbox')).toBeNull();
      expect(fixture.search).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant, { query: 'my-query' });

      await resumeReviewAfterSameOwnerCheck(fixture, view, trigger);
      expect(await view.findByText(t.failed)).toBeVisible();
      expect(fixture.search).toHaveBeenCalledTimes(1);
      expect(fixture.actions).toHaveBeenCalledTimes(1);
      expect(view.queryByText('my-query-primary')).toBeNull();
      expect(view.queryByRole('textbox')).toBeNull();

      if (trigger === 'offline') {
        await fixture.user.click(view.getByRole('button', { name: t.refresh }));
      } else {
        act(() => window.dispatchEvent(new Event('focus')));
      }
      expect(await view.findByText('only-annotation-changed')).toBeVisible();
      expect(fixture.actions).toHaveBeenCalledTimes(2);
      expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
      expect(fixture.search).toHaveBeenCalledTimes(1);
      const input = view.getByRole('textbox', { name: t.actionSearchLabelSeparate });
      expect(input).toHaveValue('');
      expect(view.queryByText('my-query')).toBeNull();
      await fixture.user.type(input, 'new-query{Enter}');
      expect(await view.findByText('new-query-primary')).toBeVisible();
      expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { query: 'new-query' });
    },
  );

  it('discards the invalid filtered continuation on reconnect and reads a fresh target when reopened', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation(() => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: separateFirstPage(),
    }));
    const filtered = {
      ...separateProjection, offset: 0, totalCount: 11, unfilteredTotalCount: 24, hasBaseline: true,
      rows: Array.from({ length: 10 }, (_, i) => separateRow(`filtered-${i}`)), next: actionCursor,
    };
    const continuation = {
      ...filtered, offset: 10, rows: [separateRow('filtered-10')], next: null,
    };
    fixture.search.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: filtered }))
      .mockImplementationOnce(() => HttpResponse.json({
        ...verifiedDetail(fixture.second), comparison: { ...continuation, hintPolicy: 'unknown' },
      })).mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: continuation }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    await fixture.user.type(await view.findByRole('textbox', { name: t.actionSearchLabelSeparate }), 'filtered{Enter}');
    expect(await view.findByText('filtered-0')).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    expect(await view.findByText(t.failed)).toBeVisible();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant,
      { query: 'filtered', after: actionCursor });
    await resumeReviewAfterSameOwnerCheck(fixture, view, 'offline');
    expect(await view.findByText(t.failed)).toBeVisible();
    expect(fixture.search).toHaveBeenCalledTimes(2);
    expect(fixture.actions).toHaveBeenCalledTimes(1);
    expect(view.queryByRole('button', { name: t.first })).toBeNull();
    expect(view.queryByText('filtered-10')).toBeNull();

    await fixture.user.click(view.getByRole('button', { name: t.backToDetail }));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('only-annotation-changed')).toBeVisible();
    expect(view.getByRole('textbox', { name: t.actionSearchLabelSeparate })).toHaveValue('');
    expect(fixture.search).toHaveBeenCalledTimes(2);
    expect(fixture.actions).toHaveBeenCalledTimes(2);
    expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
  });

  it.each(['offline', 'account recheck', 'owner change'] as const)(
    'rechecks an unavailable filtered comparison with a clean target after %s', async trigger => {
      const fixture = renderReview();
      const unavailable = { ...envelope(), grant: fixture.second,
        actionList: { status: 'unconfirmed', lastCompletedAt: null }, comparison: null };
      fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
      fixture.actions.mockImplementationOnce(() => HttpResponse.json({
        ...verifiedDetail(fixture.second), comparison: separateFirstPage(),
      })).mockImplementation(() => HttpResponse.json(unavailable));
      fixture.search.mockImplementationOnce(() => HttpResponse.json(unavailable))
        .mockImplementation(() => HttpResponse.json({
          ...verifiedDetail(fixture.second), comparison: {
            ...separateProjection, offset: 0, totalCount: 1, unfilteredTotalCount: 24, hasBaseline: true,
            rows: [separateRow('closed-query-primary')], next: null,
          },
        }));
      const view = await region();
      await fixture.user.click(await openButton(view, secondGrant));
      await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
      await fixture.user.type(await view.findByRole('textbox', { name: t.actionSearchLabelSeparate }), 'closed-query{Enter}');
      const noComparison = await view.findByText(t.actionUnavailable);
      expect(noComparison.compareDocumentPosition(view.getByText(t.actionScope)) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
      expect(view.getByText(secondGrant)).toBeVisible();
      expect(view.getByText(t.actionListUnconfirmed)).toBeVisible();
      expect(view.queryByRole('textbox')).toBeNull();
      expect(fixture.actions).toHaveBeenCalledTimes(1);
      expect(fixture.search).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant, { query: 'closed-query' });

      if (trigger !== 'owner change') {
        await resumeReviewAfterSameOwnerCheck(fixture, view, trigger);
      } else {
        fixture.account.id = otherOwner;
        fixture.rows.splice(0, 2, grant({ grantId: replacementGrant, employeeName: 'Next owner employee' }));
        await act(() => fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
        expect(await screen.findByText('Next owner employee')).toBeVisible();
        const fresh = await region();
        expect(fresh.getByText('Next owner employee')).toBeVisible();
        expect(fresh.queryByText(secondGrant)).toBeNull();
        expect(fresh.queryByText(t.actionUnavailable)).toBeNull();
        expect(fixture.actions).toHaveBeenCalledTimes(1);
        expect(fixture.search).toHaveBeenCalledTimes(1);
        return;
      }
      expect(await view.findByText(t.actionUnavailable)).toBeVisible();
      expect(view.getByText(secondGrant)).toBeVisible();
      expect(view.getByText(t.actionListUnconfirmed)).toBeVisible();
      expect(view.queryByText('closed-query')).toBeNull();
      expect(view.queryByText('closed-query-primary')).toBeNull();
      expect(view.queryByRole('textbox')).toBeNull();
      expect(fixture.search).toHaveBeenCalledTimes(1);
      expect(fixture.actions).toHaveBeenCalledTimes(2);
      expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
    },
  );

  it('drops the checked unavailable comparison when its received request is withdrawn', async () => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.second, { confirmation: 'confirmed' });
    fixture.requests.push(request);
    fixture.byRequest.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), requestId: request.id }));
    fixture.actions.mockImplementation(() => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: separateFirstPage(),
    }));
    fixture.search.mockImplementation(() => HttpResponse.json({
      ...envelope(), grant: fixture.second, actionList: { status: 'unconfirmed', lastCompletedAt: null }, comparison: null,
    }));
    const row = await expandReceivedRequest(fixture, request);
    const view = await region();
    await fixture.user.click(row.getByRole('button', { name: checkPermission }));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    await fixture.user.type(await view.findByRole('textbox', { name: t.actionSearchLabelSeparate }), 'closed-query{Enter}');
    expect(await view.findByText(t.actionUnavailable)).toBeVisible();
    expect(view.getByText(secondGrant)).toBeVisible();
    fixture.requests[0] = { ...request, status: 'withdrawn', confirmation: null };
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(t.requestUnavailable)).toBeVisible();
    expect(view.queryByText(secondGrant)).toBeNull();
    expect(view.queryByText(t.actionUnavailable)).toBeNull();
    expect(fixture.actions).toHaveBeenCalledTimes(1);
    expect(fixture.search).toHaveBeenCalledTimes(1);
  });

  it.each([
    'missing projection', 'missing hint policy', 'wrong scope', 'missing secondary title', 'wrong secondary title',
    'suppressed name with secondary title', 'wrong hint', 'hidden secondary title', 'legacy with secondary title', 'wrong page size',
  ] as const)('rejects invalid extended comparison shape (%s)', async problem => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    const comparison = separateFirstPage();
    const row = comparison.rows[0];
    const current = row.current!;
    if (problem === 'missing projection') delete comparison.projection;
    if (problem === 'missing hint policy') delete comparison.hintPolicy;
    if (problem === 'wrong scope') Object.assign(comparison, { callScope: 'action' });
    if (problem === 'missing secondary title') delete row.previous!.annotationTitle;
    if (problem === 'wrong secondary title') Object.assign(current, { annotationTitle: true });
    if (problem === 'suppressed name with secondary title') Object.assign(row, {
      name: null, current: separateSource({ annotationTitle: newAnnotationTitle }), previous: separateSource(),
    });
    if (problem === 'wrong hint') Object.assign(current, { readOnlyHint: 'false' });
    if (problem === 'hidden secondary title') current.annotationTitle = 'hidden\u200b';
    if (problem === 'legacy with secondary title') {
      delete comparison.projection;
      delete comparison.callScope;
      delete comparison.hintPolicy;
      Object.assign(comparison, { totalCount: 10, next: null });
    }
    if (problem === 'wrong page size') Object.assign(comparison, { ...firstActionPage(), rows: [...comparison.rows, ...comparison.rows] });
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText(t.failed)).toBeVisible();
    expect(view.queryByText('only-annotation-changed')).toBeNull();
    expect(view.queryByText(newAnnotationTitle)).toBeNull();
    expect(view.queryByRole('textbox')).toBeNull();
  });

  it.each(['separateTitles', 'fieldChanges'] as const)('drops the extended continuation on account change and starts a fresh legacy review for the next owner (%s)', async projection => {
    const fixture = renderReview();
    const pending = deferred();
    const replacement = grant({ mode: 'anonymousHttp', grantId: replacementGrant, employeeName: 'Next owner employee' });
    fixture.details.mockImplementation((_account, _activation, id) => HttpResponse.json({
      ...verifiedDetail(id === secondGrant ? fixture.second : replacement), accountId: fixture.account.id,
    }));
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: projection === 'fieldChanges' ? fieldFirstPage() : separateFirstPage() }))
      .mockImplementationOnce(async () => {
        await pending.pending;
        return HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: projection === 'fieldChanges' ? { ...separateLastPage(), ...fieldProjection } : separateLastPage() });
      })
      .mockImplementation(() => HttpResponse.json({ ...verifiedDetail(replacement), accountId: otherOwner, comparison: firstActionPage() }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    const name = projection === 'fieldChanges' ? 'field-review' : 'only-annotation-changed';
    const evidence = projection === 'fieldChanges' ? 'accountId' : oldAnnotationTitle;
    const initialRow = within((await view.findByText(name)).closest('li')!);
    await fixture.user.click(initialRow.getByText(projection === 'fieldChanges' ? t.inputFieldChanges : t.actionMetadata));
    expect(initialRow.getByText(evidence)).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    await waitFor(() => expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, actionCursor));
    try {
      fixture.account.id = otherOwner;
      fixture.rows.splice(0, 2, replacement);
      await act(() => fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
      expect(await screen.findByText('Next owner employee')).toBeVisible();
      expect(screen.queryByText(evidence)).toBeNull();
    } finally {
      pending.release();
    }
    const fresh = await region();
    await fixture.user.click(await openButton(fresh, replacementGrant));
    await fixture.user.click(await fresh.findByRole('button', { name: t.viewActions }));
    const legacy = (await fresh.findByText('changed-action')).closest('li')!;
    expect(legacy.closest('[data-employee-action-view]')).toHaveAttribute('data-employee-action-view', 'legacy');
    expect(fresh.queryByText(longName)).toBeNull();
    expect(fresh.queryByText(evidence)).toBeNull();
    expect(fixture.actions).toHaveBeenLastCalledWith(otherOwner, replacement.activationId, replacementGrant, null);
  });

  it.each(['legacy', 'separateTitles', 'fieldChanges'] as const)('keeps only permitted snapshot fields (%s)', async projection => {
    const item = grant({ mode: 'anonymousHttp' });
    const comparison = projection === 'legacy' ? firstActionPage() : projection === 'fieldChanges' ? fieldFirstPage() : separateFirstPage();
    const sentinel = 'synthetic excluded field';
    const extended = {
      ...comparison,
      implementationHint: sentinel,
      rows: comparison.rows.map(row => ({
        ...row, inputSchema: { description: sentinel }, extension: sentinel,
        current: row.current === null ? null : { ...row.current, description: sentinel, verifiedCall: true },
        previous: row.previous === null ? null : { ...row.previous, extra: sentinel },
      })),
    };
    server.use(http.get(`${endpoint}/:activationId/actions`, () => HttpResponse.json({
      ...verifiedDetail(item), grant: { ...item, extra: sentinel },
      actionList: { ...verifiedDetail(item).actionList, extra: sentinel },
      comparison: extended, extra: sentinel,
    })));
    const target: GrantReviewTarget = { kind: 'actions', activationId: item.activationId, grantId: item.grantId,
      query: null, changesOnly: false, after: null, offset: 0 };
    const hook = renderHook(() => useEmployeeGrantSnapshot(owner, target));
    await waitFor(() => expect(hook.result.current.status).toBe('ready'));
    const result = hook.result.current;
    if (result.status !== 'ready') throw new Error('Expected a checked snapshot');
    expect(result.snapshot.comparison).toEqual(comparison);
    expect(result.snapshot.grants).toEqual([item]);
    expect(result.snapshot.actionList).toEqual(verifiedDetail(item).actionList);
    expect(JSON.stringify(result.snapshot)).not.toContain(sentinel);
  });

  it('identifies an empty extended comparison and clears it when the permission is withdrawn', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      ...separateProjection, offset: 0, totalCount: 0, rows: [], next: null, hasBaseline: true,
    } })).mockImplementationOnce(() => new HttpResponse(null, { status: 404 }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText(t.actionEmpty)).toBeVisible();
    expect(view.getByText(t.hintPolicyAsReported)).toBeVisible();
    expect(view.getByRole('textbox', { name: t.actionSearchLabelSeparate })).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(t.actionUnavailable)).toBeVisible();
    expect(view.queryByText(t.hintPolicyAsReported)).toBeNull();
    expect(view.queryByRole('textbox')).toBeNull();
  });

  it('explicitly searches all comparison rows and clears back to the first unfiltered page', async () => {
    document.cookie = '__Host-XSRF-TOKEN=synthetic-search-csrf; path=/; Secure';
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation((_account, _activationId, _grantId, after) => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: after === null ? firstActionPage() : lastActionPage(),
    }));
    const pending = deferred();
    fixture.search.mockImplementation(async () => {
      await pending.pending;
      return HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
        offset: 0, totalCount: 1, unfilteredTotalCount: 21, hasBaseline: true, next: null,
        rows: [actionRow('last-page-action', { status: 'removed', current: null, previous: source({ title: 'Old runbook' }) })],
      } });
    });
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    const field = view.getByRole('textbox', { name: 'Search by action name or title' });
    await fixture.user.type(field, '  Old runbook  ');
    expect(fixture.search).not.toHaveBeenCalled();
    expect(view.getByText('changed-action')).toBeVisible();
    try {
      await fixture.user.keyboard('{Enter}');
      expect(field).toHaveFocus();
      expect(view.queryByText('changed-action')).toBeNull();
      await waitFor(() => expect(fixture.search).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant, { query: 'Old runbook' }));
    } finally {
      pending.release();
    }
    const firstResult = (await view.findByText('last-page-action')).closest('li')!;
    expect(firstResult).toBeVisible();
    const count = view.getByText('Matched 1 of 21');
    expect(count).toHaveAttribute('role', 'status');
    expect(field.closest('form')!.compareDocumentPosition(count) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(count.compareDocumentPosition(view.getByText(t.actionScope)) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(view.getAllByText('Matched 1 of 21')).toHaveLength(1);
    const jump = view.getByRole('button', { name: 'Go to results' });
    const scroll = vi.fn();
    Object.defineProperty(firstResult, 'scrollIntoView', { configurable: true, value: scroll });
    const beforeJump = fixture.router.state.location.href;
    await fixture.user.tab(); // Search
    await fixture.user.tab(); // Clear search
    await fixture.user.tab();
    expect(jump).toHaveFocus();
    await fixture.user.keyboard('{Enter}');
    expect(firstResult).toHaveFocus();
    expect(scroll).toHaveBeenCalledWith({ block: 'start', inline: 'nearest', behavior: 'instant' });
    expect(fixture.router.state.location.href).toBe(beforeJump);
    expect(fixture.search).toHaveBeenCalledTimes(1);
    expect(fixture.decide).not.toHaveBeenCalled();
    const request = fixture.reads.find(read => read.method === 'POST')!;
    expect(new URL(request.url).pathname).toBe(`${endpoint}/${fixture.second.activationId}/actions/search`);
    expect([...new URL(request.url).searchParams]).toEqual([['accountId', owner], ['grantId', secondGrant]]);
    expect(request.cache).toBe('no-store');
    expect(request.redirect).toBe('error');
    expect(request.headers.get('content-type')).toBe('application/json');
    expect(request.headers.get('x-xsrf-token')).toBe('synthetic-search-csrf');
    expect(fixture.actions).toHaveBeenCalledTimes(1);
    await fixture.user.click(view.getByRole('button', { name: 'Clear search' }));
    expect(view.queryByText('last-page-action')).toBeNull();
    expect(await view.findByText('changed-action')).toBeVisible();
    expect(field).toHaveValue('');
    expect(view.queryByRole('button', { name: 'Go to results' })).toBeNull();
    expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
  });

  it('filters all changed definitions, including suppressed names, and combines paging with the applied text only', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 43, hasBaseline: true, next: actionCursor,
      rows: Array.from({ length: 20 }, (_, i) => actionRow(`unchanged-${i}`, { status: i === 0 ? 'sameAfterGap' : 'same' })),
    } }));
    const removed = actionRow('last-change', { status: 'removed', current: null, previous: source({ title: 'Retired guide' }) });
    const added = actionRow('added-result', { status: 'added', previous: null });
    const changed = actionRow('changed-result', { status: 'changed', changes: ['titles'] });
    const unnamed = actionRow('', { name: null, status: 'removed', current: null });
    const pending = deferred();
    fixture.search.mockImplementation(async (_account, _activation, _grant, body) => {
      const { changesOnly, query, after } = body as { changesOnly?: true; query?: string; after?: string };
      if (!query && !after) await pending.pending;
      const rows = query || after ? [removed] : [added, changed, unnamed, ...Array.from({ length: 17 }, (_, i) =>
        actionRow(`added-${i}`, { status: 'added', previous: null }))];
      return HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
        offset: after ? 20 : 0, totalCount: query ? 1 : 21, unfilteredTotalCount: 43, hasBaseline: true,
        ...(changesOnly ? { changesOnly } : {}), rows, next: query || after ? null : actionCursor,
      } });
    });
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('unchanged-0')).toBeVisible();
    expect(view.getByText(t.sameAfterGap)).toBeVisible();
    let toggle = await view.findByRole('button', { name: t.actionChangesOnly });
    let input = view.getByRole('textbox', { name: t.actionSearchLabel });
    expect(toggle).toHaveAttribute('aria-pressed', 'false');
    toggle.focus();
    try {
      await fixture.user.keyboard('[Space]');
      expect(toggle).toHaveFocus();
      expect(toggle).toHaveAttribute('aria-pressed', 'true');
      expect(view.getByText(t.actionAppliedChangesOnly)).toBeVisible();
      expect(view.queryByText('unchanged-0')).toBeNull();
      await waitFor(() => expect(fixture.search).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant, { changesOnly: true }));
      await fixture.user.tab();
      expect(input).toHaveFocus();
      await fixture.user.type(input, ' Retired guide ');
      expect(fixture.search).toHaveBeenCalledTimes(1);
      pending.release();
      expect(await view.findByText('added-result')).toBeVisible();
      expect(view.getByText('changed-result')).toBeVisible();
      expect(view.getByText(t.nameUnavailable)).toBeVisible();
      expect(view.queryByText(t.sameAfterGap)).toBeNull();
      expect(view.getByText('Matched 21 of 43 · Showing 1–20')).toBeVisible();
      expect(input).toHaveFocus();
      expect(input).toHaveValue(' Retired guide ');
      expect(view.queryByText(t.actionAppliedSearch, { exact: false })).toBeNull();
      expect(view.getByText(t.actionScope)).toBeVisible();
    } finally {
      pending.release();
    }
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    expect(await view.findByText('last-change')).toBeVisible();
    expect(view.getByText('Matched 21 of 43 · Showing 21')).toBeVisible();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { changesOnly: true, after: actionCursor });
    expect(input).toHaveValue(' Retired guide ');
    expect(toggle).toHaveAttribute('aria-pressed', 'true');
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText('added-result')).toBeVisible();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { changesOnly: true });
    input = view.getByRole('textbox', { name: t.actionSearchLabel });
    toggle = view.getByRole('button', { name: t.actionChangesOnly });
    expect(input).toHaveValue(' Retired guide ');
    await fixture.user.click(view.getByRole('button', { name: t.actionSearch }));
    expect(input).toHaveFocus();
    expect(await view.findByText('last-change')).toBeVisible();
    expect(view.getByText('Matched 1 of 43')).toBeVisible();
    expect(within(input.closest('form')!).getByText('Retired guide', { selector: 'bdi' })).toBeVisible();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { query: 'Retired guide', changesOnly: true });
    expect(view.queryByRole('button', { name: t.first })).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: t.actionClearSearch }));
    expect(await view.findByText('added-result')).toBeVisible();
    expect(input).toHaveValue('');
    expect(toggle).toHaveAttribute('aria-pressed', 'true');
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { changesOnly: true });
    await fixture.user.type(input, 'Retired guide');
    await fixture.user.keyboard('{Enter}');
    expect(await view.findByText('last-change')).toBeVisible();
    await fixture.user.click(toggle);
    expect(await view.findByText('last-change')).toBeVisible();
    expect(toggle).toHaveAttribute('aria-pressed', 'false');
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { query: 'Retired guide' });
    await fixture.user.click(view.getByRole('button', { name: t.actionClearSearch }));
    expect(await view.findByText('unchanged-0')).toBeVisible();
    expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
    expect(fixture.decide).not.toHaveBeenCalled();
  });

  it.each(['en', 'ru', 'es'] as const)('localizes the changes filter and distinguishes no baseline from zero matches (%s)', async locale => {
    act(() => setLanguage(locale));
    const m = employeeGrantMessages[locale];
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    const missing = { offset: 0, totalCount: 1, hasBaseline: false, next: null,
      rows: [actionRow('first-observation', { status: 'noBaseline', previous: null })] };
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: missing }))
      .mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
        ...missing, hasBaseline: true, rows: [actionRow('equal-after-gap', { status: 'sameAfterGap' })],
      } }))
      .mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: missing }));
    fixture.search.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 0, unfilteredTotalCount: 1, hasBaseline: true, changesOnly: true, rows: [], next: null,
    } })).mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 0, unfilteredTotalCount: 0, hasBaseline: true, changesOnly: true, rows: [], next: null,
    } })).mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 0, unfilteredTotalCount: 1, hasBaseline: false, changesOnly: true, rows: [], next: null,
    } })).mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 0, unfilteredTotalCount: 0, hasBaseline: false, changesOnly: true, rows: [], next: null,
    } }));
    const view = within(await screen.findByRole('region', { name: m.title }));
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: m.viewActions }));
    expect(await view.findByText('first-observation')).toBeVisible();
    expect(view.queryByRole('button', { name: m.actionChangesOnly })).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: m.refresh }));
    expect(await view.findByText('equal-after-gap')).toBeVisible();
    let toggle = await view.findByRole('button', { name: m.actionChangesOnly });
    await fixture.user.click(toggle);
    const noMatches = m.actionNoMatchingChanges.replace('{all}', '1');
    expect(await view.findByText(noMatches)).toBeVisible();
    expect(view.getByText(m.actionAppliedChangesOnly)).toBeVisible();
    expect(view.queryByText('equal-after-gap')).toBeNull();
    expect(view.queryByRole('button', { name: m.actionGoToResults })).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: m.refresh }));
    expect(await view.findByText(m.actionEmpty)).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: m.refresh }));
    expect(await view.findByText(m.actionChangesNoBaseline.replace('{all}', '1'))).toBeVisible();
    expect(view.getByText(m.actionNoBaseline)).toBeVisible();
    expect(view.queryByText(m.actionEmpty)).toBeNull();
    expect(view.queryByText(noMatches)).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: m.refresh }));
    expect(await view.findByText(m.actionChangesNoBaseline.replace('{all}', '0'))).toBeVisible();
    expect(view.queryByText(m.actionEmpty)).toBeNull();
    expect(view.queryByText(noMatches)).toBeNull();
    toggle = view.getByRole('button', { name: m.actionChangesOnly });
    expect(toggle).toHaveAttribute('aria-pressed', 'true');
    toggle.focus();
    await fixture.user.keyboard('{Enter}');
    expect(view.getByRole('textbox', { name: m.actionSearchLabel })).toHaveFocus();
    expect(await view.findByText('first-observation')).toBeVisible();
    expect(view.queryByRole('button', { name: m.actionChangesOnly })).toBeNull();
    expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
  });

  it('explains how to recover the full list when an old title stops matching after the baseline disappears', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    const row = actionRow('manual', { status: 'changed', changes: ['titles'],
      current: source({ title: 'Guide' }), previous: source({ title: 'Retired manual' }) });
    const page = { offset: 0, totalCount: 1, hasBaseline: true, next: null, rows: [row] };
    const respond = (comparison: EmployeeActionComparison) => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison });
    fixture.actions.mockImplementationOnce(() => respond(page)).mockImplementation(() =>
      respond({ ...page, hasBaseline: false, rows: [{ ...row, status: 'noBaseline', changes: [], previous: null }] }));
    const absent = { ...page, hasBaseline: false, unfilteredTotalCount: 1, totalCount: 0, rows: [] };
    fixture.search.mockImplementationOnce(() => respond({ ...page, changesOnly: true, unfilteredTotalCount: 1 }))
      .mockImplementationOnce(() => respond({ ...absent, changesOnly: true }))
      .mockImplementationOnce(() => respond(absent));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    await fixture.user.click(await view.findByRole('button', { name: t.actionChangesOnly }));
    expect(await view.findByText('Matched 1 of 1')).toBeVisible();
    await fixture.user.type(view.getByRole('textbox', { name: t.actionSearchLabel }), 'Retired manual{Enter}');
    expect(await view.findByText(/turn off .*only changes.* and clear .*search/i)).toBeVisible();
    expect(view.queryByText('manual')).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: t.actionChangesOnly }));
    expect(await view.findByText(t.actionNoMatches.replace('{all}', '1'))).toBeVisible();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { query: 'Retired manual' });
    await fixture.user.click(view.getByRole('button', { name: t.actionClearSearch }));
    expect(await view.findByText('manual')).toBeVisible();
    expect(view.getByText(t.actionNoBaseline)).toBeVisible();
    expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
  });

  it.each(['missing flag', 'false flag', 'same', 'sameAfterGap', 'missing baseline with rows', 'suppressed text match', 'missing count'] as const)(
    'rejects an incompatible changes-only response (%s)', async problem => {
      const fixture = renderReview();
      fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
      fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: firstActionPage() }));
      const row = problem === 'same' || problem === 'sameAfterGap' ? actionRow('unexpected-row', { status: problem })
        : problem === 'missing baseline with rows' ? actionRow('unexpected-row', { status: 'noBaseline', previous: null })
          : actionRow('unexpected-row', { name: problem === 'suppressed text match' ? null : 'unexpected-row', status: 'added', previous: null });
      const comparison = {
        offset: 0, totalCount: 1, unfilteredTotalCount: problem === 'missing count' ? undefined : 21,
        changesOnly: problem === 'false flag' ? false : problem === 'missing flag' ? undefined : true,
        hasBaseline: problem !== 'missing baseline with rows', rows: [row], next: null,
      };
      fixture.search.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: problem === 'suppressed text match' ? {
        ...comparison, rows: [actionRow('unexpected-row', { status: 'added', previous: null })],
      } : comparison })).mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison }));
      const view = await region();
      await fixture.user.click(await openButton(view, secondGrant));
      await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
      expect(await view.findByText('changed-action')).toBeVisible();
      await fixture.user.click(await view.findByRole('button', { name: t.actionChangesOnly }));
      if (problem === 'suppressed text match') {
        expect(await view.findByText('unexpected-row')).toBeVisible();
        await fixture.user.type(view.getByRole('textbox', { name: t.actionSearchLabel }), 'unexpected');
        await fixture.user.keyboard('{Enter}');
      }
      expect(await view.findByText(t.failed)).toBeVisible();
      expect(view.queryByText('changed-action')).toBeNull();
      expect(view.queryByText('unexpected-row')).toBeNull();
      expect(view.queryByText(t.nameUnavailable)).toBeNull();
      expect(view.queryByRole('button', { name: t.actionGoToResults })).toBeNull();
    });

  it.each(['GET', 'search'] as const)('rejects a changes-only response in ordinary %s mode', async mode => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    const incompatible = { offset: 0, totalCount: 1, unfilteredTotalCount: 21, changesOnly: true,
      hasBaseline: true, rows: [actionRow('unexpected-row', { status: 'added', previous: null })], next: null };
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second),
      comparison: mode === 'GET' ? incompatible : firstActionPage(),
    }));
    fixture.search.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: incompatible }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    if (mode === 'search') {
      expect(await view.findByText('changed-action')).toBeVisible();
      await fixture.user.type(view.getByRole('textbox', { name: t.actionSearchLabel }), 'unexpected');
      await fixture.user.keyboard('{Enter}');
    }
    expect(await view.findByText(t.failed)).toBeVisible();
    expect(view.queryByText('unexpected-row')).toBeNull();
    expect(view.queryByText('changed-action')).toBeNull();
  });

  it('hides the applied changes filter and draft while rechecking the account, then clears them on account change', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), accountId: fixture.account.id }));
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), accountId: fixture.account.id, comparison: firstActionPage() }));
    fixture.search.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 1, unfilteredTotalCount: 21, hasBaseline: true, changesOnly: true, next: null,
      rows: [actionRow('private-result', { status: 'added', previous: null })],
    } }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    await fixture.user.click(await view.findByRole('button', { name: t.actionChangesOnly }));
    expect(await view.findByText('private-result')).toBeVisible();
    const input = view.getByRole('textbox', { name: t.actionSearchLabel });
    await fixture.user.type(input, 'private-search');
    await fixture.user.keyboard('{Enter}');
    expect(await view.findByText('private-result')).toBeVisible();
    await fixture.user.clear(input);
    await fixture.user.type(input, 'private-draft');
    const pending = deferred();
    server.use(http.get('/api/auth/me', async () => {
      await pending.pending;
      return HttpResponse.json({ userId: fixture.account.id, employeeGrantReviewEnabled: true,
        displayName: 'Marina', primaryEmail: 'fixture@example.test', providers: [], pendingEmailChange: null });
    }));
    try {
      await fixture.user.click(view.getByRole('button', { name: t.refresh }));
      expect(view.getByText(t.checking)).toBeVisible();
      expect(view.queryByText(t.actionAppliedChangesOnly)).toBeNull();
      expect(view.queryByText('private-search')).toBeNull();
      expect(view.queryByText('private-result')).toBeNull();
      expect(view.queryByRole('textbox', { name: t.actionSearchLabel })).toBeNull();
      expect(view.queryByRole('button', { name: t.actionChangesOnly })).toBeNull();
      expect(fixture.search).toHaveBeenCalledTimes(2);
      fixture.account.id = otherOwner;
    } finally {
      pending.release();
    }
    await waitFor(() => expect(fixture.lists).toHaveBeenLastCalledWith(otherOwner, null));
    const fresh = await region();
    await fixture.user.click(await openButton(fresh, secondGrant));
    await fixture.user.click(await fresh.findByRole('button', { name: t.viewActions }));
    expect(await fresh.findByText('changed-action')).toBeVisible();
    expect(fresh.getByRole('textbox', { name: t.actionSearchLabel })).toHaveValue('');
    expect(await fresh.findByRole('button', { name: t.actionChangesOnly })).toHaveAttribute('aria-pressed', 'false');
    expect(fixture.actions).toHaveBeenLastCalledWith(otherOwner, fixture.second.activationId, secondGrant, null);
  });

  it('hides the applied changes filter while the received request is rechecked and withdrawn', async () => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.second, { confirmation: 'confirmed' });
    fixture.requests.push(request);
    fixture.byRequest.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), requestId: request.id }));
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: firstActionPage() }));
    fixture.search.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 1, unfilteredTotalCount: 21, hasBaseline: true, changesOnly: true, next: null,
      rows: [actionRow('private-result', { status: 'removed', current: null })],
    } }));
    const row = await expandReceivedRequest(fixture, request);
    const view = await region();
    await fixture.user.click(row.getByRole('button', { name: checkPermission }));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    await fixture.user.click(await view.findByRole('button', { name: t.actionChangesOnly }));
    expect(await view.findByText('private-result')).toBeVisible();
    const input = view.getByRole('textbox', { name: t.actionSearchLabel });
    await fixture.user.type(input, 'private-search');
    await fixture.user.keyboard('{Enter}');
    expect(await view.findByText('private-result')).toBeVisible();
    const pending = deferred();
    fixture.inbox.mockImplementationOnce(async accountId => {
      await pending.pending;
      return HttpResponse.json({ accountId, sent: [], received: [{ ...request, status: 'withdrawn', confirmation: null }] });
    });
    try {
      await fixture.user.click(view.getByRole('button', { name: t.refresh }));
      await waitFor(() => expect(fixture.client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('idle'));
      expect(view.getByText(t.checking)).toBeVisible();
      expect(view.queryByText(t.actionAppliedChangesOnly)).toBeNull();
      expect(view.queryByText('private-search')).toBeNull();
      expect(view.queryByText('private-result')).toBeNull();
      expect(view.queryByRole('textbox', { name: t.actionSearchLabel })).toBeNull();
      expect(view.queryByRole('button', { name: t.actionChangesOnly })).toBeNull();
      expect(fixture.search).toHaveBeenCalledTimes(2);
    } finally {
      pending.release();
    }
    expect(await view.findByText(t.requestUnavailable)).toBeVisible();
    expect(view.queryByText('private-result')).toBeNull();
    expect(view.queryByText('private-search')).toBeNull();
    expect(view.queryByRole('button', { name: t.actionChangesOnly })).toBeNull();
    expect(fixture.search).toHaveBeenCalledTimes(2);
  });

  it('pages with the applied filter until a new search is submitted and restarts at the first match on refresh', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: firstActionPage() }));
    const matching = (after?: string) => ({
      offset: after ? 20 : 0, totalCount: 21, unfilteredTotalCount: 30, hasBaseline: true,
      next: after ? null : actionCursor,
      rows: after ? [actionRow('matching-20')] : Array.from({ length: 20 }, (_, i) => actionRow(`matching-${i}`)),
    });
    fixture.search.mockImplementation((_account, _activation, _grant, body) => {
      const { query, after } = body as { query: string; after?: string };
      return HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: query === 'matching' ? matching(after) : {
        offset: 0, totalCount: 0, unfilteredTotalCount: 30, hasBaseline: true, rows: [], next: null,
      } });
    });
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    const input = view.getByRole('textbox', { name: t.actionSearchLabel });
    await fixture.user.type(input, 'matching');
    await fixture.user.click(view.getByRole('button', { name: t.actionSearch }));
    expect(input).toHaveFocus();
    expect(await view.findByText('Matched 21 of 30 · Showing 1–20')).toBeVisible();
    await fixture.user.clear(input);
    await fixture.user.type(input, 'draft');
    expect(view.getByText('matching', { selector: 'bdi' })).toBeVisible();
    expect(fixture.search).toHaveBeenCalledTimes(1);
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    expect(view.queryByText('matching-0')).toBeNull();
    expect(await view.findByText('Matched 21 of 30 · Showing 21')).toBeVisible();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { query: 'matching', after: actionCursor });
    expect(input).toHaveValue('draft');
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText('matching-0')).toBeVisible();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { query: 'matching' });
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    expect(await view.findByText('matching-20')).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.actionSearch }));
    expect(view.queryByText('matching-20')).toBeNull();
    const unmatched = await view.findByText('No matches · Total compared 30');
    expect(unmatched).toBeVisible();
    expect(unmatched.compareDocumentPosition(view.getByText(t.actionScope)) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(view.getAllByText('No matches · Total compared 30')).toHaveLength(1);
    expect(view.queryByRole('button', { name: t.actionGoToResults })).toBeNull();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { query: 'draft' });
    expect(view.queryByRole('button', { name: t.first })).toBeNull();
    expect(view.queryByRole('button', { name: t.next })).toBeNull();
  });

  it('rejects blank and oversized drafts, localizes search and distinguishes an empty comparison from unavailable results', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: firstActionPage() }));
    fixture.search.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 0, unfilteredTotalCount: 0, hasBaseline: true, rows: [], next: null,
    } })).mockImplementationOnce(() => HttpResponse.json({ ...envelope(), grant: fixture.second,
      actionList: { status: 'unconfirmed', lastCompletedAt: null }, comparison: null }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    const input = view.getByRole('textbox', { name: t.actionSearchLabel });
    await fixture.user.type(input, '   ');
    await fixture.user.keyboard('{Enter}');
    expect(fixture.search).not.toHaveBeenCalled();
    fireEvent.change(input, { target: { value: '😀'.repeat(129) } });
    expect(view.getByText(t.actionSearchTooLong)).toBeVisible();
    expect(input).toHaveAttribute('aria-invalid', 'true');
    expect(view.getByRole('button', { name: t.actionSearch })).toBeDisabled();
    fireEvent.change(input, { target: { value: ` ${'😀'.repeat(128)} ` } });
    await fixture.user.click(view.getByRole('button', { name: t.actionSearch }));
    const empty = await view.findByText(t.actionEmpty);
    expect(empty).toBeVisible();
    expect(empty.compareDocumentPosition(view.getByText(t.actionScope)) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(view.getAllByText(t.actionEmpty)).toHaveLength(1);
    expect(view.queryByRole('button', { name: t.actionGoToResults })).toBeNull();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { query: '😀'.repeat(128) });
    for (const locale of ['ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const m = employeeGrantMessages[locale];
      const translated = within(screen.getByRole('region', { name: m.title }));
      expect(translated.getByRole('textbox', { name: m.actionSearchLabel })).toHaveValue(` ${'😀'.repeat(128)} `);
      expect(translated.getByRole('button', { name: m.actionClearSearch })).toBeEnabled();
      expect(translated.getByText(m.actionEmpty)).toBeVisible();
      expect(translated.getByText(m.actionScope)).toBeVisible();
      expect(translated.getByText(m.actionAppliedSearch, { exact: false })).toBeVisible();
    }
    const es = employeeGrantMessages.es;
    await fixture.user.click(view.getByRole('button', { name: es.actionSearch }));
    const unavailable = await view.findByText(es.actionUnavailable);
    expect(unavailable).toBeVisible();
    expect(unavailable.compareDocumentPosition(view.getByText(es.actionScope)) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(view.getAllByText(es.actionUnavailable)).toHaveLength(1);
    expect(view.queryByRole('button', { name: es.actionGoToResults })).toBeNull();
    expect(view.getByText(es.actionListUnconfirmed)).toBeVisible();
    expect(view.queryByText(es.actionEmpty)).toBeNull();
    expect(fixture.search).toHaveBeenCalledTimes(2);
  });

  it('aborts a pending search on clearing and when returning to an independent same-named grant', async () => {
    const fixture = renderReview();
    const first = { ...fixture.first, mode: 'anonymousHttp' as const };
    fixture.rows[0] = first;
    fixture.details.mockImplementation((_account, _activation, grantId) => HttpResponse.json(verifiedDetail(grantId === firstGrant ? first : fixture.second)));
    fixture.actions.mockImplementation((_account, _activation, grantId) => HttpResponse.json({
      ...verifiedDetail(grantId === firstGrant ? first : fixture.second), comparison: firstActionPage(),
    }));
    const firstPending = deferred();
    const secondPending = deferred();
    for (const pending of [firstPending, secondPending]) fixture.search.mockImplementationOnce(async () => {
      await pending.pending;
      return HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
        offset: 0, totalCount: 1, unfilteredTotalCount: 21, hasBaseline: true, next: null, rows: [actionRow('private-result')],
      } });
    });
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    const input = view.getByRole('textbox', { name: t.actionSearchLabel });
    try {
      await fixture.user.type(input, 'private');
      await fixture.user.keyboard('{Enter}');
      await waitFor(() => expect(fixture.search).toHaveBeenCalledTimes(1));
      const firstRead = fixture.reads.at(-1)!;
      await fixture.user.click(view.getByRole('button', { name: t.actionClearSearch }));
      expect(firstRead.signal.aborted).toBe(true);
      expect(await view.findByText('changed-action')).toBeVisible();
      await act(async () => firstPending.release());
      expect(view.queryByText('private-result')).toBeNull();
      await fixture.user.type(input, 'private');
      await fixture.user.keyboard('{Enter}');
      await waitFor(() => expect(fixture.search).toHaveBeenCalledTimes(2));
      const secondRead = fixture.reads.at(-1)!;
      await fixture.user.click(view.getByRole('button', { name: t.backToDetail }));
      expect(secondRead.signal.aborted).toBe(true);
      await fixture.user.click(view.getByRole('button', { name: t.back }));
      await fixture.user.click(await openButton(view, firstGrant));
      await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
      expect(await view.findByText('changed-action')).toBeVisible();
      expect(view.getByRole('textbox', { name: t.actionSearchLabel })).toHaveValue('');
      expect(view.queryByText(t.actionAppliedSearch, { exact: false })).toBeNull();
      await act(async () => secondPending.release());
      expect(view.queryByText('private-result')).toBeNull();
      expect(fixture.actions).toHaveBeenLastCalledWith(owner, first.activationId, firstGrant, null);
    } finally {
      firstPending.release();
      secondPending.release();
    }
  });

  it('recovers a stale filtered continuation, suppresses an unavailable read and clears the previous account search', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), accountId: fixture.account.id }));
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), accountId: fixture.account.id, comparison: firstActionPage() }));
    fixture.search.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      ...firstActionPage(), rows: Array.from({ length: 20 }, (_, i) => actionRow(`private-${i}`)), unfilteredTotalCount: 30,
    } })).mockImplementationOnce(() => HttpResponse.json({ error: 'private diagnostics' }, { status: 409 }))
      .mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
        offset: 0, totalCount: 1, unfilteredTotalCount: 29, hasBaseline: true, next: null, rows: [actionRow('private-new')],
      } })).mockImplementationOnce(() => new HttpResponse(null, { status: 404 }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    await fixture.user.type(view.getByRole('textbox', { name: t.actionSearchLabel }), 'private');
    await fixture.user.keyboard('{Enter}');
    expect(await view.findByText('private-0')).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    const stale = await view.findByText(t.actionStale);
    expect(stale).toHaveAttribute('role', 'alert');
    expect(stale).not.toHaveTextContent('private');
    expect(view.queryByText('private-0')).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: t.first }));
    expect(await view.findByText('private-new')).toBeVisible();
    expect(fixture.search).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, { query: 'private' });
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(t.actionUnavailable)).toBeVisible();
    expect(view.queryByText('private-new')).toBeNull();
    expect(view.queryByRole('textbox', { name: t.actionSearchLabel })).toBeNull();

    // Establish a new comparison before entering another search. The rejected
    // filter must never be reused when the owner asks for a fresh read.
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText('changed-action')).toBeVisible();
    expect(view.getByRole('textbox', { name: t.actionSearchLabel })).toHaveValue('');
    expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);

    const pending = deferred();
    fixture.search.mockImplementationOnce(async () => {
      await pending.pending;
      return HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
        offset: 0, totalCount: 1, unfilteredTotalCount: 21, hasBaseline: true, next: null, rows: [actionRow('private-previous-account')],
      } });
    });
    try {
      await fixture.user.type(view.getByRole('textbox', { name: t.actionSearchLabel }), 'private{Enter}');
      await waitFor(() => expect(fixture.search).toHaveBeenCalledTimes(5));
      const read = fixture.reads.at(-1)!;
      fixture.account.id = otherOwner;
      await act(() => fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
      const next = await region();
      expect(await openButton(next, secondGrant)).toBeVisible();
      expect(read.signal.aborted).toBe(true);
      expect(next.queryByText('private')).toBeNull();
      await fixture.user.click(await openButton(next, secondGrant));
      await fixture.user.click(await next.findByRole('button', { name: t.viewActions }));
      expect(await next.findByText('changed-action')).toBeVisible();
      expect(next.getByRole('textbox', { name: t.actionSearchLabel })).toHaveValue('');
      await act(async () => pending.release());
      expect(next.queryByText('private-previous-account')).toBeNull();
      expect(fixture.actions).toHaveBeenLastCalledWith(otherOwner, fixture.second.activationId, secondGrant, null);
    } finally {
      pending.release();
    }
  });

  it.each([
    [401, 'continuation', 'focus', 'en'],
    [403, 'search', 'refresh', 'ru'],
    [404, 'refresh', 'focus', 'es'],
  ] as const)('removes the search after HTTP %i during %s and recovers from a fresh %s (%s)', async (status, trigger, recover, locale) => {
    act(() => setLanguage(locale));
    const m = employeeGrantMessages[locale];
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    const pending = deferred();
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: firstActionPage(),
    })).mockImplementationOnce(async () => {
      await pending.pending;
      return HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
        offset: 0, totalCount: 1, hasBaseline: false, next: null,
        rows: [actionRow('fresh-action', { status: 'noBaseline', previous: null })],
      } });
    });
    fixture.search.mockImplementationOnce(() => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: {
        ...firstActionPage(), unfilteredTotalCount: 31,
        rows: Array.from({ length: 20 }, (_, i) => actionRow(`old-match-${i}`)),
      },
    })).mockImplementationOnce(() => new HttpResponse(null, { status }));
    const view = within(await screen.findByRole('region', { name: m.title }));
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: m.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    await fixture.user.type(view.getByRole('textbox', { name: m.actionSearchLabel }), 'Previous title{Enter}');
    const counts = m.actionMatchRange.replace('{total}', '21').replace('{all}', '31').replace('{position}', '1–20');
    expect(await view.findByText(counts)).toBeVisible();
    expect(view.getByRole('button', { name: m.actionChangesOnly })).toBeVisible();
    await fixture.user.click(view.getByRole('button', {
      name: trigger === 'continuation' ? m.next : trigger === 'search' ? m.actionSearch : m.refresh,
    }));
    const message = status === 404 ? m.actionUnavailable : m.auth;
    expect(await view.findByText(message)).toHaveAttribute('role', 'alert');
    expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
    expect(view.queryByRole('button', { name: m.actionChangesOnly })).toBeNull();
    expect(view.queryByText(m.actionAppliedSearch, { exact: false })).toBeNull();
    expect(view.queryByText('Previous title')).toBeNull();
    expect(view.queryByText('old-match-0')).toBeNull();
    expect(view.queryByText(counts)).toBeNull();
    expect(view.queryByRole('button', { name: m.first })).toBeNull();
    expect(view.getByRole('button', { name: m.backToDetail })).toBeVisible();

    // Same-account revalidation may unmount and recreate the read area. It
    // must neither resubmit the rejected filter nor restore the search form.
    await act(() => fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
    expect(await view.findByText(message)).toBeVisible();
    expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
    expect(fixture.actions).toHaveBeenCalledTimes(1);
    expect(fixture.search).toHaveBeenCalledTimes(2);
    try {
      if (recover === 'focus') act(() => window.dispatchEvent(new Event('focus')));
      else await fixture.user.click(view.getByRole('button', { name: m.refresh }));
      await waitFor(() => expect(fixture.actions).toHaveBeenCalledTimes(2));
      expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
      expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
      expect(view.queryByRole('button', { name: m.first })).toBeNull();
      expect(view.queryByText('old-match-0')).toBeNull();
      pending.release();
      expect(await view.findByText('fresh-action')).toBeVisible();
      expect(view.getByRole('textbox', { name: m.actionSearchLabel })).toHaveValue('');
      expect(view.queryByRole('button', { name: m.actionChangesOnly })).toBeNull();
      expect(view.queryByText(m.actionAppliedSearch, { exact: false })).toBeNull();
      expect(fixture.search).toHaveBeenCalledTimes(2);
    } finally {
      pending.release();
    }
  });

  it.each(['missing count', 'smaller count', 'suppressed row'] as const)('discards invalid filtered comparisons (%s)', async problem => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: firstActionPage() }));
    const comparison = {
      offset: 0, totalCount: 1, unfilteredTotalCount: problem === 'missing count' ? undefined : problem === 'smaller count' ? 0 : 21,
      hasBaseline: true, rows: [actionRow('private', { name: problem === 'suppressed row' ? null : 'private' })], next: null,
    };
    fixture.search.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    await fixture.user.type(view.getByRole('textbox', { name: t.actionSearchLabel }), 'private');
    await fixture.user.keyboard('{Enter}');
    expect(await view.findByText(t.failed)).toBeVisible();
    expect(view.queryByText('changed-action')).toBeNull();
    expect(view.queryByText(t.nameUnavailable)).toBeNull();
    expect(view.queryByText('Matched 1 of 21')).toBeNull();
  });

  it.each(['en', 'ru', 'es'] as const)('expires filtered rows, counts, search and continuation without another read (%s)', async locale => {
    act(() => setLanguage(locale));
    const m = employeeGrantMessages[locale];
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: firstActionPage() }));
    fixture.search.mockImplementation(() => HttpResponse.json({ ...verifiedDetail(fixture.second), ...envelope(owner, 30_000), comparison: {
      ...firstActionPage(), unfilteredTotalCount: 31, rows: Array.from({ length: 20 }, (_, i) => actionRow(`matching-${i}`)),
    } }));
    const view = within(await screen.findByRole('region', { name: m.title }));
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: m.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    await fixture.user.type(view.getByRole('textbox', { name: m.actionSearchLabel }), 'matching');
    const counts = m.actionMatchRange.replace('{total}', '21').replace('{all}', '31').replace('{position}', '1–20');
    vi.useFakeTimers({ toFake: ['Date', 'performance', 'setTimeout', 'clearTimeout'] });
    try {
      await act(async () => {
        fireEvent.click(view.getByRole('button', { name: m.actionSearch }));
        await vi.advanceTimersByTimeAsync(0);
      });
      expect(view.getByText(counts)).toBeVisible();
      expect(view.getByText('matching-0')).toBeVisible();
      expect(view.getByRole('button', { name: m.next })).toBeVisible();
      expect(view.getByRole('button', { name: m.actionGoToResults })).toBeVisible();
      act(() => vi.advanceTimersByTime(30_001));
      expect(view.getByText(m.expired)).toBeVisible();
      expect(view.queryByText('matching-0')).toBeNull();
      expect(view.queryByText(counts)).toBeNull();
      expect(view.queryByRole('button', { name: m.next })).toBeNull();
      expect(view.queryByRole('button', { name: m.actionGoToResults })).toBeNull();
      expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
      expect(view.queryByText(m.actionAppliedSearch, { exact: false })).toBeNull();
      expect(view.queryByRole('button', { name: m.actionChangesOnly })).toBeNull();
      expect(fixture.search).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant, { query: 'matching' });
    } finally {
      vi.useRealTimers();
    }
  });

  it.each([
    ['search', 409, 'en', 'after'], ['continuation', 503, 'ru', 'after'], ['continuation', 200, 'es', 'after'],
    ['search', 503, 'es', 'before'], ['continuation', 409, 'en', 'before'],
  ] as const)('expires the parent search controls for %s returning %i (%s) %s the deadline', async (trigger, status, locale, responseTiming) => {
    act(() => setLanguage(locale));
    const m = employeeGrantMessages[locale];
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: firstActionPage(),
    })).mockImplementation(() => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: {
        offset: 0, totalCount: 1, hasBaseline: false, next: null,
        rows: [actionRow('fresh-action', { status: 'noBaseline', previous: null })],
      },
    }));
    const pending = deferred();
    fixture.search.mockImplementationOnce(() => HttpResponse.json({
      ...verifiedDetail(fixture.second), ...envelope(owner, 500), comparison: {
        ...firstActionPage(), unfilteredTotalCount: 31,
        rows: Array.from({ length: 20 }, (_, i) => actionRow(`stale-match-${i}`)),
      },
    })).mockImplementationOnce(async () => {
      await pending.pending;
      return status === 200
        ? HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
          ...lastActionPage(), unfilteredTotalCount: 31, rows: [actionRow('late-match')],
        } })
        : new HttpResponse(null, { status });
    });
    const view = within(await screen.findByRole('region', { name: m.title }));
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: m.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    await fixture.user.type(view.getByRole('textbox', { name: m.actionSearchLabel }), 'Previous title');
    const counts = m.actionMatchRange.replace('{total}', '21').replace('{all}', '31').replace('{position}', '1–20');
    vi.useFakeTimers({ toFake: ['Date', 'performance', 'setTimeout', 'clearTimeout'] });
    try {
      await act(async () => {
        fireEvent.click(view.getByRole('button', { name: m.actionSearch }));
        await vi.advanceTimersByTimeAsync(0);
      });
      expect(view.getByText(counts)).toBeVisible();
      expect(view.getByText('stale-match-0')).toBeVisible();
      await act(async () => {
        fireEvent.click(view.getByRole('button', { name: trigger === 'search' ? m.actionSearch : m.next }));
        await vi.advanceTimersByTimeAsync(0);
      });
      expect(fixture.search).toHaveBeenCalledTimes(2);
      const read = fixture.reads.at(-1)!;
      expect(read.signal.aborted).toBe(false);
      expect(view.getByRole('textbox', { name: m.actionSearchLabel })).toHaveValue('Previous title');
      expect(view.getByRole('button', { name: m.actionChangesOnly })).toBeVisible();
      if (trigger === 'continuation') expect(view.getByRole('button', { name: m.first })).toBeVisible();
      expect(view.queryByText('stale-match-0')).toBeNull();
      expect(view.queryByText(counts)).toBeNull();
      if (responseTiming === 'before') {
        await act(async () => {
          pending.release();
          await vi.advanceTimersByTimeAsync(0);
        });
        expect(view.getByText(status === 409 ? m.actionStale : m.failed)).toBeVisible();
        expect(view.getByRole('textbox', { name: m.actionSearchLabel })).toHaveValue('Previous title');
        expect(read.signal.aborted).toBe(false);
      }
      // The timer for the previous displayed read must survive replacing its
      // component, including if the system clock is subsequently set back.
      vi.setSystemTime(Date.now() - 60_000);
      await act(async () => vi.advanceTimersByTimeAsync(501));
      expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
      expect(view.queryByRole('button', { name: m.actionChangesOnly })).toBeNull();
      expect(view.queryByText(m.actionAppliedSearch, { exact: false })).toBeNull();
      expect(view.queryByRole('button', { name: m.first })).toBeNull();
      expect(view.getByText(m.expired)).toBeVisible();
      expect(read.signal.aborted).toBe(true);
      await act(async () => {
        pending.release();
        await vi.advanceTimersByTimeAsync(0);
      });
      expect(view.queryByText('late-match')).toBeNull();
      expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
      expect(view.queryByRole('button', { name: m.first })).toBeNull();
      expect(view.getByText(m.expired)).toBeVisible();
    } finally {
      pending.release();
      vi.useRealTimers();
    }
    await fixture.user.click(view.getByRole('button', { name: m.refresh }));
    expect(await view.findByText('fresh-action')).toBeVisible();
    expect(view.getByRole('textbox', { name: m.actionSearchLabel })).toHaveValue('');
    expect(view.queryByRole('button', { name: m.actionChangesOnly })).toBeNull();
    expect(view.queryByRole('button', { name: m.first })).toBeNull();
    expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
    expect(fixture.search).toHaveBeenCalledTimes(2);
  });

  it('replaces the previous search deadline when a new usable comparison is received', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation(() => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: firstActionPage(),
    }));
    const filtered = (name: string, lifetime: number) => HttpResponse.json({
      ...verifiedDetail(fixture.second), ...envelope(owner, lifetime), comparison: {
        offset: 0, totalCount: 1, unfilteredTotalCount: 21, hasBaseline: true, next: null,
        rows: [actionRow(name)],
      },
    });
    fixture.search.mockImplementationOnce(() => filtered('first-match', 500))
      .mockImplementationOnce(() => filtered('second-match', 3_000));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    await fixture.user.type(view.getByRole('textbox', { name: t.actionSearchLabel }), 'match');
    vi.useFakeTimers({ toFake: ['Date', 'performance', 'setTimeout', 'clearTimeout'] });
    try {
      await act(async () => {
        fireEvent.click(view.getByRole('button', { name: t.actionSearch }));
        await vi.advanceTimersByTimeAsync(0);
      });
      expect(view.getByText('first-match')).toBeVisible();
      await act(async () => {
        fireEvent.click(view.getByRole('button', { name: t.actionSearch }));
        await vi.advanceTimersByTimeAsync(0);
      });
      expect(view.getByText('second-match')).toBeVisible();
      await act(async () => vi.advanceTimersByTimeAsync(501));
      expect(view.getByText('second-match')).toBeVisible();
      expect(view.getByRole('textbox', { name: t.actionSearchLabel })).toBeVisible();
      expect(view.queryByText(t.expired)).toBeNull();
      await act(async () => vi.advanceTimersByTimeAsync(2_500));
      expect(view.queryByText('second-match')).toBeNull();
      expect(view.queryByRole('textbox', { name: t.actionSearchLabel })).toBeNull();
      expect(view.getByText(t.expired)).toBeVisible();
    } finally {
      vi.useRealTimers();
    }
  });

  it.each([
    ['search', 'en'], ['search', 'ru'], ['search', 'es'],
    ['foreground', 'en'], ['foreground', 'ru'], ['foreground', 'es'],
  ] as const)('rejects a late %s result and explains the required full refresh (%s)', async (trigger, locale) => {
    act(() => setLanguage(locale));
    const m = employeeGrantMessages[locale];
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: firstActionPage() }))
      .mockImplementation(() => HttpResponse.json({ ...envelope(), grant: fixture.second,
        actionList: { status: 'refreshRequired', lastCompletedAt: null }, comparison: null }));
    const pending = deferred();
    const comparison = { ...firstActionPage(), unfilteredTotalCount: 31,
      rows: Array.from({ length: 20 }, (_, i) => actionRow(i === 0 ? 'changed-action' : `old-match-${i}`, {
        previous: source({ title: 'Previous title' }),
      })),
    };
    fixture.search.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), ...envelope(owner, 30_000), comparison }));
    fixture.search.mockImplementationOnce(async () => {
      const check = envelope(owner, 100);
      await pending.pending;
      return HttpResponse.json({ ...verifiedDetail(fixture.second), ...check,
        comparison });
    });
    const view = within(await screen.findByRole('region', { name: m.title }));
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: m.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    await fixture.user.type(view.getByRole('textbox', { name: m.actionSearchLabel }), 'Previous title{Enter}');
    const counts = m.actionMatchRange.replace('{total}', '21').replace('{all}', '31').replace('{position}', '1–20');
    expect(await view.findByText(counts)).toBeVisible();
    if (trigger === 'foreground') {
      let visibility: DocumentVisibilityState = 'hidden';
      vi.spyOn(document, 'visibilityState', 'get').mockImplementation(() => visibility);
      act(() => document.dispatchEvent(new Event('visibilitychange')));
      expect(view.queryByText('changed-action')).toBeNull();
      expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
      visibility = 'visible';
      act(() => document.dispatchEvent(new Event('visibilitychange')));
    } else {
      await fixture.user.click(view.getByRole('button', { name: m.actionSearch }));
    }
    try {
      await waitFor(() => expect(fixture.search).toHaveBeenCalledTimes(2));
      expect(view.queryByText('changed-action')).toBeNull();
      expect(view.queryByText(counts)).toBeNull();
      if (trigger === 'foreground') {
        expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
      }
      // Move the wall clock backwards after the request started. A delayed
      // response still consumes its lifetime on the browser's monotonic clock.
      const now = Date.now();
      const wallClock = vi.spyOn(Date, 'now').mockReturnValue(now - 60_000);
      await new Promise(resolve => setTimeout(resolve, 150));
      pending.release();
      expect(await view.findByText(m.expired)).toBeVisible();
      wallClock.mockRestore();
      expect(view.queryByText('changed-action')).toBeNull();
      expect(view.queryByText(counts)).toBeNull();
      expect(view.queryByText('Previous title')).toBeNull();
      expect(view.queryByText(m.actionBaseline)).toBeNull();
      expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
      await fixture.user.click(view.getByRole('button', { name: m.refresh }));
      expect(await view.findByText(m.actionListRefreshRequired)).toBeVisible();
      expect(view.getByText(secondGrant)).toBeVisible();
      expect(view.getByText(m.completionTimeUnknown)).toBeVisible();
      expect(view.queryByText('changed-action')).toBeNull();
      expect(view.queryByText(counts)).toBeNull();
      expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
      expect(view.queryByRole('button', { name: m.actionChangesOnly })).toBeNull();
      expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
      expect(fixture.search).toHaveBeenCalledTimes(2);
      fixture.details.mockImplementation(() => HttpResponse.json({ ...envelope(), grant: fixture.second,
        actionList: { status: 'refreshRequired', lastCompletedAt: null } }));
      await fixture.user.click(view.getByRole('button', { name: m.backToDetail }));
      expect(await view.findByText(m.actionListRefreshRequired)).toBeVisible();
      expect(view.getByText(secondGrant)).toBeVisible();
      expect(view.queryByRole('button', { name: m.viewActions })).toBeNull();
      expect(view.queryByRole('textbox', { name: m.actionSearchLabel })).toBeNull();
    } finally {
      pending.release();
    }
  });

  it.each(['en', 'ru', 'es'] as const)('keeps current actions after the previous review lifetime ends (%s)', async locale => {
    act(() => setLanguage(locale));
    const m = employeeGrantMessages[locale];
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second),
      ...envelope(owner, 30_000), comparison: firstActionPage() }))
      .mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
        offset: 0, totalCount: 1, hasBaseline: false, next: null,
        rows: [actionRow('current-action', { status: 'noBaseline', previous: null, current: source({ title: 'Current title' }) })],
      } }));
    const view = within(await screen.findByRole('region', { name: m.title }));
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: m.viewActions }));
    const row = within((await view.findByText('changed-action')).closest('li')!);
    await fixture.user.click(row.getByText(m.actionMetadata));
    expect(row.getByText('Previous title')).toBeVisible();
    expect(view.getByText('removed-action')).toBeVisible();
    expect(view.getByText(m.actionBaseline)).toBeVisible();
    expect(view.getByText(m.actionRange.replace('{from}', '1').replace('{to}', '20').replace('{total}', '21'))).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: m.refresh }));
    expect(await view.findByText('current-action')).toBeVisible();
    expect(view.getByText(m.actionNoBaseline)).toBeVisible();
    expect(view.getByText(m.actionListVerified)).toBeVisible();
    expect(view.queryByText(m.actionBaseline)).toBeNull();
    expect(view.queryByText('Previous title')).toBeNull();
    expect(view.queryByText('removed-action')).toBeNull();
    expect(view.queryByText(m.actionRange.replace('{from}', '1').replace('{to}', '20').replace('{total}', '21'))).toBeNull();
    expect(view.queryByRole('button', { name: m.next })).toBeNull();
    expect(view.queryByRole('button', { name: m.actionChangesOnly })).toBeNull();
    expect(view.getByRole('textbox', { name: m.actionSearchLabel })).toBeVisible();
    const current = within(view.getByText('current-action').closest('li')!);
    await fixture.user.click(current.getByText(m.actionMetadata));
    expect(current.getByText('Current title')).toBeVisible();
  });

  it.each([
    ['en', 'Comparison rows 1–1 of 1', 'There are 0 comparison rows.'],
    ['ru', 'Строки сравнения 1–1 из 1', 'В сравнении 0 строк.'],
    ['es', 'Filas de comparación 1–1 de 1', 'Hay 0 filas de comparación.'],
  ] as const)('counts a removed action as a comparison row (%s)', async (locale, range, empty) => {
    act(() => setLanguage(locale));
    const messages = employeeGrantMessages[locale];
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 1, hasBaseline: true, next: null,
      rows: [actionRow('removed-action', { status: 'removed', current: null })],
    }}));
    const view = within(await screen.findByRole('region', { name: messages.title }));
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: messages.viewActions }));
    const row = within((await view.findByText('removed-action')).closest('li')!);
    expect(view.getByText(range)).toHaveAttribute('role', 'status');
    expect(row.getByText(messages.removed)).toBeVisible();
    expect(view.queryByRole('button', { name: messages.next })).toBeNull();
    await fixture.user.click(row.getByText(messages.actionMetadata));
    expect(row.getByText(messages.currentSource)).toBeVisible();
    expect(row.getByText(messages.absentSource)).toBeVisible();

    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 0, hasBaseline: true, next: null, rows: [],
    }}));
    await fixture.user.click(view.getByRole('button', { name: messages.refresh }));
    expect(await view.findByText(empty)).toBeVisible();
    expect(view.queryByText('removed-action')).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: messages.backToDetail }));
    expect(await view.findByRole('button', { name: messages.viewActions })).toBeVisible();
  });

  it('encodes cursor, clears the old page immediately and restarts page one on refresh and focus', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation((_account, _activationId, _grantId, after) => HttpResponse.json({
      ...verifiedDetail(fixture.second), comparison: after === null ? firstActionPage() : lastActionPage(),
    }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    const pending = deferred();
    fixture.actions.mockImplementationOnce(async () => {
      await pending.pending;
      return HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: lastActionPage() });
    });
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    expect(view.queryByText('changed-action')).toBeNull();
    await waitFor(() => expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, actionCursor));
    pending.release();
    expect(await view.findByText('last-page-action')).toBeVisible();
    expect(view.queryByRole('button', { name: t.next })).toBeNull();
    expect(view.getByText('Comparison rows 21–21 of 21')).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText('changed-action')).toBeVisible();
    expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
    expect(view.queryByText('last-page-action')).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    expect(await view.findByText('last-page-action')).toBeVisible();
    act(() => window.dispatchEvent(new Event('focus')));
    expect(view.queryByText('last-page-action')).toBeNull();
    expect(await view.findByText('changed-action')).toBeVisible();
    expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
    const reads = fixture.reads.filter(request => new URL(request.url).pathname.endsWith('/actions'));
    expect(reads).toHaveLength(5);
    for (const request of reads) {
      expect(request.method).toBe('GET');
      expect(request.cache).toBe('no-store');
      expect(request.redirect).toBe('error');
    }
  });

  it.each([400, 409])('clears actions on stale continuation HTTP %d and allows a new first page', async status => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation((_account, _activationId, _grantId, after) => after === null
      ? HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: firstActionPage() })
      : new HttpResponse(null, { status }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    expect(await view.findByText(t.actionStale)).toBeVisible();
    expect(view.queryByText('changed-action')).toBeNull();
    await fixture.user.click(view.getByRole('button', { name: t.first }));
    expect(await view.findByText('changed-action')).toBeVisible();
    expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, null);
  });

  it('distinguishes no baseline, an empty comparison and a comparison that is no longer available', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 1, hasBaseline: false, next: null,
      rows: [actionRow('first-observation', { status: 'noBaseline', previous: null })],
    }}));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText(t.noBaseline)).toBeVisible();
    expect(view.getByText(t.actionNoBaseline)).toBeVisible();
    const noBaseline = within(view.getByText('first-observation').closest('li')!);
    await fixture.user.click(noBaseline.getByText(t.actionMetadata));
    expect(noBaseline.getByText(t.noPreviousSource)).toBeVisible();
    expect(noBaseline.queryByText(t.absentSource)).toBeNull();
    expect(view.queryByRole('button', { name: t.next })).toBeNull();
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: {
      offset: 0, totalCount: 0, hasBaseline: true, next: null, rows: [],
    }}));
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(t.actionEmpty)).toBeVisible();
    expect(view.queryByText('first-observation')).toBeNull();
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...envelope(), grant: fixture.second,
      actionList: { status: 'unconfirmed', lastCompletedAt: null }, comparison: null }));
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(t.actionUnavailable)).toBeVisible();
    expect(view.getByText(t.actionListUnconfirmed)).toBeVisible();
    expect(view.queryByText(t.actionEmpty)).toBeNull();
  });

  it.each(['en', 'ru', 'es'] as const)(
    'closes the exact withdrawn action comparison for same-named apps on the same service (%s)', async locale => {
      const fixture = renderReview();
      // Both approvals belong to the same employee and published HTTP service.
      Object.assign(fixture.first, {
        serverId: fixture.second.serverId, executionBinding: fixture.second.executionBinding, mode: fixture.second.mode,
      });
      const replacement = grant({ ...fixture.second, activationId: '44000000-1111-4111-a111-111111111333', grantId: replacementGrant });
      fixture.details.mockImplementation((_account, activationId, grantId) => {
        const item = fixture.rows.find(row => row.activationId === activationId && row.grantId === grantId);
        return item ? HttpResponse.json(verifiedDetail(item)) : new HttpResponse(null, { status: 404 });
      });
      const withdrawalRead = deferred();
      fixture.actions.mockImplementation(async (_account, activationId, grantId, after) => {
        const item = fixture.rows.find(row => row.activationId === activationId && row.grantId === grantId);
        if (!item) {
          await withdrawalRead.pending;
          return new HttpResponse(null, { status: 404 });
        }
        if (after !== null) {
          if (grantId !== secondGrant || after !== actionCursor) return new HttpResponse(null, { status: 400 });
          const comparison = {
            offset: 20, totalCount: 21, hasBaseline: true, next: null,
            rows: [actionRow('retired_20', { status: 'removed', current: null })],
          };
          return HttpResponse.json({ ...verifiedDetail(item), comparison });
        }
        const comparison: EmployeeActionComparison = grantId === secondGrant ? {
          offset: 0, totalCount: 21, hasBaseline: true, next: actionCursor,
          rows: Array.from({ length: 20 }, (_, index) => actionRow(`retired_${String(index).padStart(2, '0')}`, {
            status: 'removed', current: null, previous: source({ title: index === 0 ? 'Retired guide' : null }),
          })),
        } : {
          offset: 0, totalCount: 1, hasBaseline: false, next: null,
          rows: [actionRow(grantId === firstGrant ? 'original-action' : 'replacement-action', { status: 'noBaseline', previous: null })],
        };
        return HttpResponse.json({ ...verifiedDetail(item), comparison });
      });
      act(() => setLanguage(locale));
      const m = employeeGrantMessages[locale];
      const view = within(await screen.findByRole('region', { name: m.title }));
      await fixture.user.click(await openButton(view, secondGrant));
      await fixture.user.click(await view.findByRole('button', { name: m.viewActions }));
      const row = within((await view.findByText('retired_00')).closest('li')!);
      expect(view.getAllByText(m.removed)).toHaveLength(20);
      expect(view.getByText(m.actionScope)).toBeVisible();
      await fixture.user.click(row.getByText(m.actionMetadata));
      expect(row.getByText('Retired guide')).toBeVisible();
      expect(row.getByText(m.absentSource)).toBeVisible();
      await fixture.user.click(view.getByText(m.identifiers));
      expect(view.getByText(fixture.second.clientId)).toBeVisible();
      expect(view.queryByText(fixture.first.clientId)).toBeNull();
      expect(fixture.actions).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant, null);

      // Withdrawal followed by a newly issued approval for the very same app.
      fixture.rows.splice(1, 1, replacement);
      await fixture.user.click(view.getByRole('button', { name: m.next }));
      try {
        expect(await view.findByText(m.checking)).toBeVisible();
        expect(view.queryByText('retired_00')).toBeNull();
        expect(view.queryByText('Retired guide')).toBeNull();
        expect(view.queryByRole('button', { name: m.next })).toBeNull();
        await waitFor(() => expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, actionCursor));
      } finally {
        withdrawalRead.release();
      }
      expect(await view.findByText(m.actionUnavailable)).toBeVisible();
      expect(view.queryByText('retired_00')).toBeNull();
      expect(view.queryByText('Retired guide')).toBeNull();
      expect(view.queryByText(fixture.second.clientId)).toBeNull();
      expect(view.queryByText(replacementGrant)).toBeNull();
      expect(view.queryByText('replacement-action')).toBeNull();
      expect(view.queryByRole('button', { name: m.next })).toBeNull();
      expect(fixture.actions.mock.calls).toEqual([
        [owner, fixture.second.activationId, secondGrant, null],
        [owner, fixture.second.activationId, secondGrant, actionCursor],
      ]);
      await fixture.user.click(view.getByRole('button', { name: m.backToDetail }));
      expect(await view.findByText(m.gone)).toBeVisible();
      expect(fixture.details).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant);
      await fixture.user.click(view.getByRole('button', { name: m.back }));
      expect(await openButton(view, replacementGrant)).toBeVisible();
      expect(view.queryByRole('button', { name: new RegExp(secondGrant) })).toBeNull();
      await fixture.user.click(await openButton(view, firstGrant));
      await fixture.user.click(await view.findByRole('button', { name: m.viewActions }));
      expect(await view.findByText('original-action')).toBeVisible();
      expect(view.getByText(m.actionNoBaseline)).toBeVisible();
      expect(view.queryByText('replacement-action')).toBeNull();
      expect(view.queryByText('retired_00')).toBeNull();
      expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.first.activationId, firstGrant, null);
    },
  );

  it.each(['legacy', 'fieldChanges'] as const)('expires an action comparison with open metadata and continuation without another read (%s)', async projection => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementation(() => HttpResponse.json({
      ...verifiedDetail(fixture.second), ...envelope(owner, 30_000), comparison: projection === 'fieldChanges' ? fieldFirstPage() : firstActionPage(),
    }));
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    const openActions = await view.findByRole('button', { name: t.viewActions });
    vi.useFakeTimers({ toFake: ['Date', 'performance', 'setTimeout', 'clearTimeout'] });
    try {
      await act(async () => {
        fireEvent.click(openActions);
        await vi.advanceTimersByTimeAsync(0);
      });
      const name = projection === 'fieldChanges' ? 'field-review' : 'changed-action';
      const evidence = projection === 'fieldChanges' ? 'accountId' : 'Previous title';
      const row = within(view.getByText(name).closest('li')!);
      fireEvent.click(row.getByText(projection === 'fieldChanges' ? t.inputFieldChanges : t.actionMetadata));
      expect(row.getByText(evidence)).toBeVisible();
      expect(view.getByRole('button', { name: t.next })).toBeVisible();
      act(() => vi.advanceTimersByTime(30_001));
      expect(view.getByText(t.expired)).toBeVisible();
      expect(view.queryByText(name)).toBeNull();
      expect(view.queryByText(evidence)).toBeNull();
      expect(view.queryByText(t.actionListVerified)).toBeNull();
      expect(view.queryByRole('button', { name: t.next })).toBeNull();
      expect(fixture.actions).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant, null);
    } finally {
      vi.useRealTimers();
    }
  });

  it('does not display a response for the prior account when an action page is pending', async () => {
    const fixture = renderReview();
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
    fixture.actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: firstActionPage() }));
    const pending = deferred();
    fixture.actions.mockImplementationOnce(async () => {
      await pending.pending;
      return HttpResponse.json({ ...verifiedDetail(fixture.second), comparison: lastActionPage() });
    });
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();
    await fixture.user.click(view.getByRole('button', { name: t.next }));
    await waitFor(() => expect(fixture.actions).toHaveBeenLastCalledWith(owner, fixture.second.activationId, secondGrant, actionCursor));
    fixture.account.id = otherOwner;
    fixture.rows.splice(0, 2, grant({ grantId: replacementGrant, employeeName: 'Other employee', clientId: 'other-app' }));
    await act(() => fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
    expect(await screen.findByText('Other employee')).toBeVisible();
    pending.release();
    await waitFor(() => expect(fixture.lists).toHaveBeenLastCalledWith(otherOwner, null));
    expect(screen.queryByText('changed-action')).toBeNull();
    expect(screen.queryByText('last-page-action')).toBeNull();
    expect(screen.queryByText(t.actionComparison)).toBeNull();
  });

  it.each(['unverified', 'refresh required', 'suppressed name with a title', 'long name', 'incorrect offset'])(
    'discards malformed action comparison (%s)', async problem => {
      const fixture = renderReview();
      fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(fixture.second)));
      const comparison = firstActionPage();
      if (problem === 'suppressed name with a title') comparison.rows[0].name = null;
      if (problem === 'long name') comparison.rows[0].name = 'a'.repeat(257);
      if (problem === 'incorrect offset') comparison.offset = 20;
      fixture.actions.mockImplementationOnce(() => HttpResponse.json({
        ...verifiedDetail(fixture.second),
        ...(problem === 'unverified' || problem === 'refresh required'
          ? { actionList: { status: problem === 'unverified' ? 'unconfirmed' : 'refreshRequired', lastCompletedAt: null } } : {}),
        comparison,
      }));
      const view = await region();
      await fixture.user.click(await openButton(view, secondGrant));
      await fixture.user.click(await view.findByRole('button', { name: t.viewActions }));
      expect(await view.findByText(t.failed)).toBeVisible();
      expect(view.queryByText('changed-action')).toBeNull();
      expect(view.queryByText('added-action')).toBeNull();
      expect(view.queryByRole('button', { name: t.next })).toBeNull();
    },
  );

  it.each([
    [401, t.auth], [403, t.auth], [404, t.unavailable], [409, t.accountChanged], [503, t.failed],
  ])('reports HTTP %d safely without retained list data', async (code, message) => {
    const fixture = renderReview();
    const view = await region();
    await openButton(view, firstGrant);
    fixture.lists.mockImplementationOnce(() => new HttpResponse('private diagnostic', { status: code }));
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(message)).toBeVisible();
    expect(view.queryByRole('button', { name: new RegExp(firstGrant) })).toBeNull();
    expect(view.queryByText(`…${firstGrant.slice(-8)}`)).toBeNull();
    expect(view.queryByText('private diagnostic')).toBeNull();
  });

  it('expires the snapshot on a phone with its clock set backwards, without polling', async () => {
    const fixture = renderReview();
    fixture.lists.mockImplementationOnce(() => HttpResponse.json({ ...envelope(owner, 800), grants: [fixture.first], next: 'opaque' }));
    const view = await region();
    await openButton(view, firstGrant);
    const realNow = Date.now();
    vi.spyOn(Date, 'now').mockReturnValue(realNow - 60_000);
    expect(await view.findByText(t.expired, {}, { timeout: 2_000 })).toBeVisible();
    expect(view.queryByRole('button', { name: new RegExp(firstGrant) })).toBeNull();
    expect(view.queryByText(`…${firstGrant.slice(-8)}`)).toBeNull();
    expect(view.queryByRole('button', { name: t.next })).toBeNull();
    expect(fixture.lists).toHaveBeenCalledTimes(1);
  });

  it('clears permissions when a grant expires sooner than the page recheck deadline', async () => {
    const fixture = renderReview();
    fixture.lists.mockImplementationOnce(() => HttpResponse.json({
      ...envelope(), grants: [{ ...fixture.first, expiresAt: new Date(Date.now() + 600).toISOString() }], next: null,
    }));
    const view = await region();
    await openButton(view, firstGrant);
    expect(await view.findByText(t.expired, {}, { timeout: 2_000 })).toBeVisible();
    expect(view.queryByRole('button', { name: new RegExp(firstGrant) })).toBeNull();
    expect(fixture.lists).toHaveBeenCalledTimes(1);
  });

  it('never gives a delayed snapshot its full lifetime starting at receipt', async () => {
    const fixture = renderReview();
    const pending = deferred();
    const serverTime = Date.now();
    fixture.lists.mockImplementationOnce(async () => {
      await pending.pending;
      return HttpResponse.json({ ...envelope(owner, 100, serverTime), grants: [fixture.first], next: null });
    });
    const view = await region();
    await waitFor(() => expect(fixture.lists).toHaveBeenCalled());
    vi.spyOn(Date, 'now').mockReturnValue(serverTime - 60_000);
    await new Promise(resolve => setTimeout(resolve, 150));
    pending.release();
    expect(await view.findByText(t.expired)).toBeVisible();
    expect(view.queryByRole('button', { name: new RegExp(firstGrant) })).toBeNull();
  });

  it('refreshes the approval hint after issue and again after the original grant disappears', async () => {
    const fixture = renderReview();
    fixture.rows.splice(0);
    const request = serviceRequest(fixture.first);
    fixture.requests.push(request);
    const view = await region();
    expect(await view.findByText(t.empty)).toBeVisible();
    expect(await screen.findByText(inboxText.ownerReturnToApp)).toBeVisible();
    const inboxDelay = deferred();
    fixture.rows.push(fixture.first);
    fixture.requests[0] = { ...request, confirmation: 'confirmed' };
    fixture.inbox.mockImplementationOnce(async accountId => {
      await inboxDelay.pending;
      return HttpResponse.json({ accountId, received: fixture.requests, sent: [] });
    });
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(screen.queryByText(inboxText.ownerReturnToApp)).toBeNull();
    expect(await openButton(view, firstGrant)).toBeVisible();
    await waitFor(() => expect(fixture.inbox).toHaveBeenCalledTimes(2));
    // The permission list completed independently of the still-pending inbox.
    expect(screen.queryByText(inboxText.confirmationRecorded)).toBeNull();
    inboxDelay.release();
    expect(await screen.findByText(inboxText.confirmationRecorded)).toBeVisible();
    await fixture.user.click(await openButton(view, firstGrant));
    expect(await view.findByText(fixture.first.executionBinding)).toBeVisible();
    fixture.rows[0] = { ...fixture.first, grantId: replacementGrant };
    fixture.requests[0] = { ...request, confirmation: 'otherConfirmed' };
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await view.findByText(t.gone)).toBeVisible();
    expect(await screen.findByText(inboxText.otherRequestConfirmed)).toBeVisible();
    expect(screen.queryByText(inboxText.confirmationRecorded)).toBeNull();
    expect(screen.queryByText(inboxText.ownerReturnToApp)).toBeNull();
    expect(fixture.inbox).toHaveBeenCalledTimes(3);
    expect(fixture.decide).not.toHaveBeenCalled();
    expect(fixture.details.mock.calls).toEqual([
      [owner, fixture.first.activationId, firstGrant], [owner, fixture.first.activationId, firstGrant],
    ]);
  });

  it('removes a stale approval hint when the inbox check fails without interrupting grant review', async () => {
    const fixture = renderReview();
    fixture.requests.push(serviceRequest(fixture.first));
    const view = await region();
    const inboxRegion = within(await screen.findByRole('region', { name: inboxText.received }));
    await inboxRegion.findByText(inboxText.ownerReturnToApp);
    await openButton(view, firstGrant);
    fixture.inbox.mockImplementationOnce(() => new HttpResponse(null, { status: 503 }));
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await inboxRegion.findByText(inboxText.loadFailed)).toBeVisible();
    expect(inboxRegion.queryByText(inboxText.ownerReturnToApp)).toBeNull();
    expect(await openButton(view, firstGrant)).toBeVisible();
    fixture.requests[0] = { ...fixture.requests[0], confirmation: 'confirmed' };
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await inboxRegion.findByText(inboxText.confirmationRecorded)).toBeVisible();
    expect(fixture.inbox).toHaveBeenCalledTimes(3);
    expect(fixture.decide).not.toHaveBeenCalled();
  });

  it('replaces an inbox read that predates the explicit refresh even if its stale response arrives late', async () => {
    const fixture = renderReview();
    const original = serviceRequest(fixture.first);
    fixture.requests.push(original);
    const view = await region();
    expect(await screen.findByText(inboxText.ownerReturnToApp)).toBeVisible();
    const stale = deferred();
    fixture.inbox.mockImplementationOnce(async accountId => {
      await stale.pending;
      return HttpResponse.json({ accountId, received: [original], sent: [] });
    });
    act(() => { void fixture.client.invalidateQueries({ queryKey: serviceRequestsKey(owner) }); });
    await waitFor(() => expect(fixture.inbox).toHaveBeenCalledTimes(2));
    fixture.requests[0] = { ...original, confirmation: 'confirmed' };
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(await screen.findByText(inboxText.confirmationRecorded)).toBeVisible();
    expect(fixture.inbox).toHaveBeenCalledTimes(3);
    expect(fixture.inboxReads[1].signal.aborted).toBe(true);
    await act(async () => stale.release());
    expect(screen.queryByText(inboxText.ownerReturnToApp)).toBeNull();
    expect(screen.getByText(inboxText.confirmationRecorded)).toBeVisible();
  });

  it('abandons a preflight on leaving and waits for the identity check before showing requests again', async () => {
    const { user, confirm, decide, inbox } = await openOwnerDecision();
    const identity = deferred();
    const checking = vi.fn();
    server.use(http.get('/api/auth/me', async () => {
      checking();
      await identity.pending;
      return HttpResponse.json({ userId: owner, employeeGrantReviewEnabled: true,
        displayName: 'Marina', primaryEmail: 'fixture@example.test', providers: [], pendingEmailChange: null });
    }));
    try {
      await user.click(confirm);
      await waitFor(() => expect(checking).toHaveBeenCalledTimes(1));
      const view = await revisitAccess(user, false);
      expect(view.getByRole('button', { name: t.refresh })).toBeDisabled();
      expect(screen.getByText(inboxText.saving)).toBeVisible();
      expect(inbox).toHaveBeenCalledTimes(1);
      await act(async () => identity.release());
      expect(await screen.findByText(inboxText.pending)).toBeVisible();
      expect(view.getByRole('button', { name: t.refresh })).toBeEnabled();
      expect(decide).not.toHaveBeenCalled();
    } finally {
      identity.release();
    }
  });

  it('keeps one owner decision through Activity and back, including the read after the POST', async () => {
    const { user, request, delay, decide, inbox, lists, requests } = await startOwnerDecision();
    const result = deferred();
    try {
      const view = await revisitAccess(user);
      const queue = within(await screen.findByRole('region', { name: inboxText.received }));
      expect(queue.queryByText(request.name)).toBeNull();
      expect(queue.queryByRole('button', { name: inboxText.approve, hidden: true })).toBeNull();
      expect(decide).toHaveBeenCalledTimes(1);
      expect(queue.getByText(inboxText.saving)).toBeVisible();
      const refresh = view.getByRole('button', { name: t.refresh });
      const listReads = lists.mock.calls.length;
      expect(refresh).toBeDisabled();
      await user.click(refresh);
      await user.click(queue.getByRole('button', { name: inboxText.refresh }));
      expect(lists).toHaveBeenCalledTimes(listReads);
      expect(inbox).toHaveBeenCalledTimes(2);
      inbox.mockImplementationOnce(async accountId => {
        await result.pending;
        return HttpResponse.json({ accountId, received: requests, sent: [] });
      });
      await act(async () => delay.release());
      await waitFor(() => expect(inbox).toHaveBeenCalledTimes(3));
      expect(refresh).toBeDisabled();
      expect(queue.queryByText(request.name)).toBeNull();
      await user.click(refresh);
      expect(lists).toHaveBeenCalledTimes(listReads);
      expect(inbox).toHaveBeenCalledTimes(3);
      await act(async () => result.release());
      expect(await queue.findByText(inboxText.denied)).toBeVisible();
      expect(refresh).toBeEnabled();
      await user.click(refresh);
      await waitFor(() => expect(inbox).toHaveBeenCalledTimes(4));
      expect(await openButton(view, firstGrant)).toBeVisible();
      expect(decide).toHaveBeenCalledTimes(1);
    } finally {
      delay.release();
      result.release();
    }
  });

  it('requires an explicit fresh inbox after a late uncertain result, even across a second visit', async () => {
    const { user, delay, decide, inbox, request, requests } = await startOwnerDecision(503);
    try {
      await revisitAccess(user);
      await act(async () => delay.release());
      expect(await screen.findByText(inboxText.writeFailed)).toBeVisible();
      const view = await revisitAccess(user);
      const queue = within(await screen.findByRole('region', { name: inboxText.received }));
      expect(await queue.findByText(inboxText.writeFailed)).toBeVisible();
      expect(queue.queryByText(request.name)).toBeNull();
      expect(view.getByRole('button', { name: t.refresh })).toBeEnabled();
      const before = inbox.mock.calls.length;
      requests[0] = { ...request, status: 'denied' };
      await user.click(queue.getByRole('button', { name: inboxText.refresh }));
      expect(await queue.findByText(inboxText.denied)).toBeVisible();
      expect(inbox).toHaveBeenCalledTimes(before + 1);
      expect(queue.queryByText(inboxText.writeFailed)).toBeNull();
      expect(decide).toHaveBeenCalledTimes(1);
    } finally {
      delay.release();
    }
  });

  it('allows another owner to act without releasing the first owner’s pending decision', async () => {
    const { user, delay, decide, account, client, request, requests } = await startOwnerDecision();
    const second = { ...request, id: 'dd000000-1111-4111-a111-111111111111', ownerId: otherOwner, name: 'Other inbox' };
    try {
      account.id = otherOwner;
      requests[0] = second;
      await act(() => client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
      await user.click(await screen.findByText(second.name));
      expect((await region()).getByRole('button', { name: t.refresh })).toBeEnabled();
      await user.click(screen.getByRole('button', { name: inboxText.approve }));
      decide.mockImplementationOnce(() => {
        requests[0] = { ...second, status: 'approved' };
        return new HttpResponse(null, { status: 204 });
      });
      await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: inboxText.approve }));
      expect(await screen.findByText(inboxText.requestApproved)).toBeVisible();
      expect(decide).toHaveBeenLastCalledWith(second.id, 'approve', { accountId: otherOwner, version: second.version });

      account.id = owner;
      requests[0] = request;
      await act(() => client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
      expect(await screen.findByText(inboxText.saving)).toBeVisible();
      expect((await region()).getByRole('button', { name: t.refresh })).toBeDisabled();
      expect(screen.queryByText(second.name)).toBeNull();
      await act(async () => delay.release());
      expect(await screen.findByText(inboxText.denied)).toBeVisible();
      expect(decide).toHaveBeenCalledTimes(2);
    } finally {
      delay.release();
    }
  });

  it('keeps the Access heading and tabs when grants are paused offline', async () => {
    const { client } = renderReview();
    await openButton(await region(), firstGrant);
    try {
      act(() => onlineManager.setOnline(false));
      await act(() => client.refetchQueries({ queryKey: queryKeys.grants.all }));
      expect(await screen.findByText(accessMessages.en.offline)).toBeVisible();
      expect(screen.getByRole('heading', { level: 1, name: accessMessages.en.access })).toBeVisible();
      expect(screen.getByRole('navigation', { name: accessMessages.en.access })).toBeVisible();
      expect(screen.queryByRole('region', { name: t.title })).toBeNull();
    } finally {
      act(() => onlineManager.setOnline(true));
    }
    expect(await openButton(await region(), firstGrant)).toBeVisible();
  });

  it('never restores a pre-write row when the result read fails after returning', async () => {
    const { user, request, delay, decide, inbox } = await startOwnerDecision();
    try {
      const view = await revisitAccess(user);
      inbox.mockImplementationOnce(() => new HttpResponse(null, { status: 503 }));
      await act(async () => delay.release());
      const queue = within(await screen.findByRole('region', { name: inboxText.received }));
      expect(await queue.findByText(inboxText.loadFailed)).toBeVisible();
      expect(queue.queryByText(request.name)).toBeNull();
      expect(queue.queryByRole('button', { name: inboxText.approve, hidden: true })).toBeNull();
      expect(view.getByRole('button', { name: t.refresh })).toBeEnabled();
      await user.click(queue.getByRole('button', { name: inboxText.refresh }));
      expect(await queue.findByText(inboxText.denied)).toBeVisible();
      expect(decide).toHaveBeenCalledTimes(1);
    } finally {
      delay.release();
    }
  });

  it('checks the result after reconnecting before a delayed POST returns', async () => {
    const { delay, decide } = await startOwnerDecision();
    try {
      act(() => onlineManager.setOnline(false));
      expect(await screen.findByText(inboxText.offline)).toBeVisible();
      act(() => onlineManager.setOnline(true));
      expect(await screen.findByText(inboxText.saving)).toBeVisible();
      await act(async () => delay.release());
      expect(await screen.findByText(inboxText.denied)).toBeVisible();
      expect(decide).toHaveBeenCalledTimes(1);
    } finally {
      act(() => onlineManager.setOnline(true));
      delay.release();
    }
  });

  it.each(['visibility', 'account recovery'])('requires a new inbox read after a delayed decision and %s', async trigger => {
    const { delay, decide, inbox, requests, client } = await startOwnerDecision();
    const stale = deferred();
    try {
      act(() => onlineManager.setOnline(false));
      expect(await screen.findByText(inboxText.offline)).toBeVisible();
      act(() => onlineManager.setOnline(true));
      expect(await screen.findByText(inboxText.saving)).toBeVisible();
      if (trigger === 'account recovery') {
        server.use(http.get('/api/auth/me', () => new HttpResponse(null, { status: 503 }), { once: true }));
        act(() => window.dispatchEvent(new Event('focus')));
        await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.status).toBe('error'));
      }

      // Hold any read that captured Pending. A later decision must be
      // visible without waiting for that older snapshot to return.
      inbox.mockImplementation(async accountId => {
        const snapshot = requests[0];
        if (snapshot.status === 'pending') await stale.pending;
        return HttpResponse.json({ accountId, received: [snapshot], sent: [] });
      });
      const previous = client.getQueryState(queryKeys.auth.me())!.dataUpdateCount;
      act(() => {
        if (trigger === 'visibility') document.dispatchEvent(new Event('visibilitychange', { bubbles: true }));
        window.dispatchEvent(new Event('focus'));
      });
      await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.dataUpdateCount).toBeGreaterThan(previous));
      await act(async () => delay.release());
      expect(await screen.findByText(inboxText.denied)).toBeVisible();
      await act(async () => stale.release());
      expect(screen.queryByText(inboxText.pending)).toBeNull();
      expect(screen.getByText(inboxText.denied)).toBeVisible();
      expect(decide).toHaveBeenCalledTimes(1);
    } finally {
      act(() => onlineManager.setOnline(true));
      stale.release();
      delay.release();
    }
  });

  it('uses one fresh result read when returning from the catalog with cached requests', async () => {
    const { user, inbox, request, delay, decide } = await startOwnerDecision();
    const result = deferred();
    try {
      server.use(http.get('/api/catalog', () => HttpResponse.json({
        accountId: owner,
        owned: { spaceId: 'dd000000-1111-4111-a111-111111111111', spaceName: request.spaceName, services: [] },
        shared: { status: 'ready', services: [] },
      })));
      const sent = { ...request, id: 'dd000000-1111-4111-a111-111111111111',
        employeeId: owner, ownerId: otherOwner, name: 'Catalog request' };
      inbox.mockImplementationOnce(accountId => HttpResponse.json({ accountId, received: [request], sent: [sent] }));
      const nav = within(screen.getByRole('navigation', { name: shell.en.main }));
      await user.click(nav.getByRole('link', { name: shell.en.catalog }));
      expect(await screen.findByText(sent.name)).toBeVisible();
      await user.click(nav.getByRole('link', { name: shell.en.access }));
      await openButton(await region(), firstGrant);
      expect(inbox).toHaveBeenCalledTimes(3);
      expect(screen.queryByText(inboxText.pending)).toBeNull();

      const read = vi.fn(async (accountId: string) => {
        await result.pending;
        return HttpResponse.json({ accountId, received: [{ ...request, status: 'denied' }], sent: [] });
      });
      inbox.mockImplementation(read);
      await act(async () => delay.release());
      await waitFor(() => expect(read).toHaveBeenCalledTimes(1));
      expect((await region()).getByRole('button', { name: t.refresh })).toBeDisabled();
      await act(async () => result.release());
      expect(await screen.findByText(inboxText.denied)).toBeVisible();
      expect(read).toHaveBeenCalledTimes(1);
      expect(decide).toHaveBeenCalledTimes(1);
    } finally {
      result.release();
      delay.release();
    }
  });

  it('does not let a reply from before sign-out release a new decision in the same account', async () => {
    const posts = vi.spyOn(api.organizationSharing.serviceRequests, 'update');
    const { router, user, request, delay, decide, requests } = await startOwnerDecision(503);
    const next = deferred();
    try {
      server.use(http.post('/api/auth/signout', () => new HttpResponse(null, { status: 204 })));
      await user.click(screen.getByRole('button', { name: shell.en.signOut }));
      await waitFor(() => expect(router.state.location.pathname).toBe('/signin'));
      // Simulate the authenticated return with the same QueryClient after sign-out cleared its cache.
      const second = { ...request, id: 'dd000000-1111-4111-a111-111111111111', name: 'New session' };
      requests[0] = second;
      await act(() => router.navigate({ to: '/grants' }));
      await user.click(await screen.findByText(second.name));
      await user.click(screen.getByRole('button', { name: inboxText.approve }));
      decide.mockImplementationOnce(async () => {
        await next.pending;
        requests[0] = { ...second, status: 'approved' };
        return new HttpResponse(null, { status: 204 });
      });
      await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: inboxText.approve }));
      await waitFor(() => expect(decide).toHaveBeenCalledTimes(2));
      await act(async () => {
        delay.release();
        await expect(posts.mock.results[0].value).rejects.toMatchObject({ status: 503 });
      });
      const view = await revisitAccess(user);
      expect(view.getByRole('button', { name: t.refresh })).toBeDisabled();
      expect(screen.queryByText(inboxText.writeFailed)).toBeNull();
      await act(async () => next.release());
      expect(await screen.findByText(inboxText.approved)).toBeVisible();
      expect(view.getByRole('button', { name: t.refresh })).toBeEnabled();
    } finally {
      delay.release();
      next.release();
    }
  });

  it('replaces a result read interrupted by navigation before allowing another refresh', async () => {
    const { user, delay, decide, inbox, inboxReads, requests } = await startOwnerDecision();
    const previous = deferred();
    const replacement = deferred();
    try {
      for (const read of [previous, replacement]) {
        inbox.mockImplementationOnce(async accountId => {
          await read.pending;
          return HttpResponse.json({ accountId, received: requests, sent: [] });
        });
      }
      await act(async () => delay.release());
      await waitFor(() => expect(inbox).toHaveBeenCalledTimes(3));
      const view = await revisitAccess(user);
      await waitFor(() => expect(inbox).toHaveBeenCalledTimes(4));
      expect(inboxReads[2].signal.aborted).toBe(true);
      await act(async () => previous.release());
      expect(view.getByRole('button', { name: t.refresh })).toBeDisabled();
      expect(screen.getByText(inboxText.saving)).toBeVisible();
      await act(async () => replacement.release());
      expect(await screen.findByText(inboxText.denied)).toBeVisible();
      expect(view.getByRole('button', { name: t.refresh })).toBeEnabled();
      expect(decide).toHaveBeenCalledTimes(1);
    } finally {
      previous.release();
      replacement.release();
      delay.release();
    }
  });

  it('disables permissions refresh through the pre-write check, POST and its result check', async () => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { status: 'pending', confirmation: null });
    fixture.requests.push(request);
    const view = await region();
    const inboxRegion = within(await screen.findByRole('region', { name: inboxText.received }));
    await openButton(view, firstGrant);
    await fixture.user.click(await inboxRegion.findByText(request.name));
    await fixture.user.click(inboxRegion.getByRole('button', { name: inboxText.approve }));
    const confirm = await screen.findByRole('dialog');
    const verificationDelay = deferred();
    fixture.inbox.mockImplementationOnce(async accountId => {
      await verificationDelay.pending;
      return HttpResponse.json({ accountId, received: [request], sent: [] });
    });
    const decisionDelay = deferred();
    fixture.decide.mockImplementationOnce(async () => {
      await decisionDelay.pending;
      fixture.requests[0] = { ...request, status: 'approved', confirmation: 'confirmed' };
      return new HttpResponse(null, { status: 204 });
    });
    await fixture.user.click(within(confirm).getByRole('button', { name: inboxText.approve }));
    await waitFor(() => expect(fixture.inbox).toHaveBeenCalledTimes(2));
    const refresh = view.getByRole('button', { name: t.refresh });
    expect(refresh).toBeDisabled();
    await openButton(view, firstGrant);
    const decisionListReads = fixture.lists.mock.calls.length;
    const extraAccountCheck = vi.fn();
    server.use(http.get('/api/auth/me', () => {
      extraAccountCheck();
      return HttpResponse.json({ userId: owner, employeeGrantReviewEnabled: true,
        displayName: 'Marina', primaryEmail: 'fixture@example.test', providers: [], pendingEmailChange: null });
    }));
    await fixture.user.click(refresh);
    expect(extraAccountCheck).not.toHaveBeenCalled();
    expect(fixture.lists).toHaveBeenCalledTimes(decisionListReads);
    expect(fixture.inbox).toHaveBeenCalledTimes(2);
    expect(fixture.inboxReads[1].signal.aborted).toBe(false);
    expect(fixture.decide).not.toHaveBeenCalled();
    verificationDelay.release();
    await waitFor(() => expect(fixture.decide).toHaveBeenCalledExactlyOnceWith(request.id, 'approve', { accountId: owner, version: request.version }));
    expect(refresh).toBeDisabled();
    await fixture.user.click(refresh);
    expect(extraAccountCheck).not.toHaveBeenCalled();
    expect(fixture.lists).toHaveBeenCalledTimes(decisionListReads);
    const resultDelay = deferred();
    fixture.inbox.mockImplementationOnce(async accountId => {
      await resultDelay.pending;
      return HttpResponse.json({ accountId, received: fixture.requests, sent: [] });
    });
    decisionDelay.release();
    await waitFor(() => expect(fixture.inbox).toHaveBeenCalledTimes(3));
    expect(refresh).toBeDisabled();
    await fixture.user.click(refresh);
    expect(extraAccountCheck).not.toHaveBeenCalled();
    expect(fixture.lists).toHaveBeenCalledTimes(decisionListReads);
    resultDelay.release();
    expect(await inboxRegion.findByText(inboxText.confirmationRecorded)).toBeVisible();
    expect(refresh).toBeEnabled();
    await fixture.user.click(refresh);
    expect(await openButton(view, firstGrant)).toBeVisible();
    await waitFor(() => expect(fixture.inbox).toHaveBeenCalledTimes(4));
    expect(fixture.decide).toHaveBeenCalledTimes(1);
  });

  it.each(['focus', 'visibilitychange', 'pageshow'] as const)('waits for %s account revalidation during pre-write checking', async eventType => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { status: 'pending', confirmation: null });
    fixture.requests.push(request);
    const view = await region();
    await fixture.user.click(await openButton(view, firstGrant));
    expect(await view.findByText(fixture.first.executionBinding)).toBeVisible();
    const inboxRegion = within(await screen.findByRole('region', { name: inboxText.received }));
    await fixture.user.click(await inboxRegion.findByText(request.name));
    await fixture.user.click(inboxRegion.getByRole('button', { name: inboxText.approve }));
    const verificationDelay = deferred();
    fixture.inbox.mockImplementationOnce(async accountId => {
      await verificationDelay.pending;
      return HttpResponse.json({ accountId, received: [request], sent: [] });
    });
    await fixture.user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: inboxText.approve }));
    await waitFor(() => expect(fixture.inbox).toHaveBeenCalledTimes(2));
    const accountDelay = deferred();
    const checkAccount = vi.fn();
    server.use(http.get('/api/auth/me', async () => {
      checkAccount();
      await accountDelay.pending;
      return HttpResponse.json({ userId: owner, employeeGrantReviewEnabled: true,
        displayName: 'Marina', primaryEmail: 'fixture@example.test', providers: [], pendingEmailChange: null });
    }));
    act(() => {
      if (eventType === 'visibilitychange') document.dispatchEvent(new Event(eventType));
      else if (eventType === 'pageshow') window.dispatchEvent(new PageTransitionEvent(eventType, { persisted: true }));
      else window.dispatchEvent(new Event(eventType));
    });
    await waitFor(() => expect(checkAccount).toHaveBeenCalledTimes(1));
    expect(view.queryByText(fixture.first.executionBinding)).toBeNull();
    verificationDelay.release();
    await waitFor(() => expect(fixture.client.getQueryState(serviceRequestsKey(owner))?.fetchStatus).toBe('idle'));
    expect(fixture.decide).not.toHaveBeenCalled();
    expect(fixture.inboxReads[1].signal.aborted).toBe(false);
    accountDelay.release();
    await waitFor(() => expect(fixture.decide).toHaveBeenCalledExactlyOnceWith(request.id, 'approve', { accountId: owner, version: request.version }));
    expect(await view.findByText(fixture.first.executionBinding)).toBeVisible();
    await waitFor(() => expect(view.getByRole('button', { name: t.refresh })).toBeEnabled());
  });

  it('does not post if focus revalidation finds a different account during the approval check', async () => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { status: 'pending', confirmation: null });
    fixture.requests.push(request);
    const view = await region();
    await openButton(view, firstGrant);
    const inboxRegion = within(await screen.findByRole('region', { name: inboxText.received }));
    await fixture.user.click(await inboxRegion.findByText(request.name));
    await fixture.user.click(inboxRegion.getByRole('button', { name: inboxText.approve }));
    const verificationDelay = deferred();
    fixture.inbox.mockImplementationOnce(async accountId => {
      await verificationDelay.pending;
      return HttpResponse.json({ accountId, received: [request], sent: [] });
    });
    await fixture.user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: inboxText.approve }));
    await waitFor(() => expect(fixture.inbox).toHaveBeenCalledTimes(2));
    const accountDelay = deferred();
    const checkAccount = vi.fn();
    server.use(http.get('/api/auth/me', async () => {
      checkAccount();
      await accountDelay.pending;
      return HttpResponse.json({ userId: fixture.account.id, employeeGrantReviewEnabled: true,
        displayName: 'Marina', primaryEmail: 'fixture@example.test', providers: [], pendingEmailChange: null });
    }));
    act(() => window.dispatchEvent(new Event('focus')));
    await waitFor(() => expect(checkAccount).toHaveBeenCalledTimes(1));
    verificationDelay.release();
    await waitFor(() => expect(fixture.client.getQueryState(serviceRequestsKey(owner))?.fetchStatus).toBe('idle'));
    fixture.account.id = otherOwner;
    fixture.requests.splice(0);
    fixture.rows.splice(0, 2, grant({ grantId: replacementGrant }));
    accountDelay.release();
    expect(await screen.findByRole('button', { name: new RegExp(replacementGrant) })).toBeVisible();
    const newReview = await region();
    expect(newReview.getByRole('button', { name: t.refresh })).toBeEnabled();
    expect(fixture.decide).not.toHaveBeenCalled();
    expect(newReview.queryByRole('button', { name: new RegExp(firstGrant) })).toBeNull();
  });

  it('does not submit a stale confirmation when permissions refresh wins the click order', async () => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { status: 'pending', confirmation: null });
    fixture.requests.push(request);
    const view = await region();
    await openButton(view, firstGrant);
    const inboxRegion = within(await screen.findByRole('region', { name: inboxText.received }));
    await fixture.user.click(await inboxRegion.findByText(request.name));
    const refresh = view.getByRole('button', { name: t.refresh });
    await fixture.user.click(inboxRegion.getByRole('button', { name: inboxText.approve }));
    const confirm = within(await screen.findByRole('dialog')).getByRole('button', { name: inboxText.approve });
    const accountDelay = deferred();
    server.use(http.get('/api/auth/me', async () => {
      await accountDelay.pending;
      return HttpResponse.json({ userId: owner, employeeGrantReviewEnabled: true,
        displayName: 'Marina', primaryEmail: 'fixture@example.test', providers: [], pendingEmailChange: null });
    }));
    // Simulate both handlers being reached before React renders the new view.
    act(() => { fireEvent.click(refresh); fireEvent.click(confirm); });
    expect(fixture.decide).not.toHaveBeenCalled();
    expect(screen.queryByRole('dialog')).toBeNull();
    accountDelay.release();
    expect(await openButton(view, firstGrant)).toBeVisible();
    await fixture.user.click(await inboxRegion.findByText(request.name));
    await fixture.user.click(inboxRegion.getByRole('button', { name: inboxText.approve }));
    await fixture.user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: inboxText.approve }));
    await waitFor(() => expect(fixture.decide).toHaveBeenCalledExactlyOnceWith(request.id, 'approve', { accountId: owner, version: request.version }));
  });

  it('preserves an uncertain decision failure across an explicit permission refresh', async () => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { status: 'pending', confirmation: null });
    fixture.requests.push(request);
    const view = await region();
    await openButton(view, firstGrant);
    const inboxRegion = within(await screen.findByRole('region', { name: inboxText.received }));
    await fixture.user.click(await inboxRegion.findByText(request.name));
    await fixture.user.click(inboxRegion.getByRole('button', { name: inboxText.approve }));
    const decisionDelay = deferred();
    fixture.decide.mockImplementationOnce(async () => {
      await decisionDelay.pending;
      return new HttpResponse(null, { status: 503 });
    });
    await fixture.user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: inboxText.approve }));
    await waitFor(() => expect(fixture.decide).toHaveBeenCalledTimes(1));
    const refresh = view.getByRole('button', { name: t.refresh });
    expect(refresh).toBeDisabled();
    await openButton(view, firstGrant);
    const decisionListReads = fixture.lists.mock.calls.length;
    await fixture.user.click(refresh);
    expect(fixture.lists).toHaveBeenCalledTimes(decisionListReads);
    decisionDelay.release();
    expect(await inboxRegion.findByText(inboxText.writeFailed)).toBeVisible();
    expect(refresh).toBeEnabled();
    await fixture.user.click(refresh);
    expect(await openButton(view, firstGrant)).toBeVisible();
    await waitFor(() => expect(fixture.inbox).toHaveBeenCalledTimes(3));
    expect(await inboxRegion.findByText(inboxText.writeFailed)).toBeVisible();
    expect(fixture.decide).toHaveBeenCalledTimes(1);
    await fixture.user.click(inboxRegion.getByRole('button', { name: inboxText.refresh }));
    expect(await inboxRegion.findByText(request.name)).toBeVisible();
    expect(inboxRegion.queryByText(inboxText.writeFailed)).toBeNull();
    expect(fixture.decide).toHaveBeenCalledTimes(1);
  });

  it('retires the prior success message when a former approval is withdrawn and permissions are refreshed', async () => {
    const fixture = renderReview();
    const request = serviceRequest(fixture.first, { status: 'pending', confirmation: null });
    fixture.requests.push(request);
    const view = await region();
    await openButton(view, firstGrant);
    const inboxRegion = within(await screen.findByRole('region', { name: inboxText.received }));
    await fixture.user.click(await inboxRegion.findByText(request.name));
    await fixture.user.click(inboxRegion.getByRole('button', { name: inboxText.approve }));
    fixture.decide.mockImplementationOnce(() => {
      fixture.requests[0] = { ...request, status: 'approved', confirmation: 'returnToApp' };
      return new HttpResponse(null, { status: 204 });
    });
    await fixture.user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: inboxText.approve }));
    expect(await inboxRegion.findByText(inboxText.requestApproved)).toBeVisible();
    expect(await inboxRegion.findByText(inboxText.ownerReturnToApp)).toBeVisible();
    fixture.requests[0] = { ...request, status: 'withdrawn', confirmation: null };
    fixture.rows.splice(0);
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    expect(inboxRegion.queryByText(inboxText.requestApproved)).toBeNull();
    expect(await inboxRegion.findByText(inboxText.withdrawn)).toBeVisible();
    expect(await view.findByText(t.empty)).toBeVisible();
    expect(inboxRegion.queryByText(inboxText.requestApproved)).toBeNull();
    expect(inboxRegion.queryByText(inboxText.ownerReturnToApp)).toBeNull();
    expect(fixture.decide).toHaveBeenCalledTimes(1);
  });

  it('never applies a late inbox response to a different signed-in account', async () => {
    const fixture = renderReview();
    const original = serviceRequest(fixture.first);
    fixture.requests.push(original);
    const view = await region();
    expect(await screen.findByText(inboxText.ownerReturnToApp)).toBeVisible();
    const stale = deferred();
    fixture.inbox.mockImplementationOnce(async accountId => {
      await stale.pending;
      return HttpResponse.json({ accountId, received: [original], sent: [] });
    });
    await fixture.user.click(view.getByRole('button', { name: t.refresh }));
    await waitFor(() => expect(fixture.inbox).toHaveBeenCalledTimes(2));
    fixture.account.id = otherOwner;
    const next = grant({ employeeName: 'New employee', clientName: 'New app', serviceName: 'New service', grantId: replacementGrant });
    fixture.rows.splice(0, 2, next);
    fixture.requests[0] = serviceRequest(next, { ownerId: otherOwner, confirmation: 'confirmed', name: 'New inbox service' });
    await act(() => fixture.client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
    expect(await screen.findByText('New inbox service')).toBeVisible();
    expect(await screen.findByText(inboxText.confirmationRecorded)).toBeVisible();
    expect(fixture.inboxReads[1].signal.aborted).toBe(true);
    await act(async () => stale.release());
    expect(screen.queryByText(inboxText.ownerReturnToApp)).toBeNull();
    expect(screen.getByText('New inbox service')).toBeVisible();
    expect(fixture.inbox.mock.calls).toEqual([[owner], [owner], [otherOwner]]);
  });

  it('keeps the exact permission via the Takt language picker and clears it on withdrawal during paging', async () => {
    const fixture = renderReview();
    const { second, user, actions } = fixture;
    fixture.details.mockImplementation(() => HttpResponse.json(verifiedDetail(second)));
    const next = deferred();
    actions.mockImplementationOnce(() => HttpResponse.json({ ...verifiedDetail(second), comparison: firstActionPage() }))
      .mockImplementationOnce(async () => {
        await next.pending;
        return new HttpResponse(null, { status: 404 });
      });
    const view = await region();
    await user.click(await openButton(view, secondGrant));
    await user.click(await view.findByRole('button', { name: t.viewActions }));
    expect(await view.findByText('changed-action')).toBeVisible();

    await user.selectOptions(screen.getByRole('combobox', { name: shell.en.language }), 'ru');
    expect(within(screen.getByRole('navigation', { name: shell.ru.main })).getByRole('link', { name: shell.ru.access })).toHaveAttribute('aria-current', 'page');
    const ru = within(screen.getByRole('region', { name: employeeGrantMessages.ru.title }));
    expect(ru.getByText(employeeGrantMessages.ru.actionScope)).toBeVisible();
    expect(ru.getByText('changed-action')).toBeVisible();
    expect(actions).toHaveBeenCalledExactlyOnceWith(owner, second.activationId, secondGrant, null);

    try {
      await user.click(ru.getByRole('button', { name: employeeGrantMessages.ru.next }));
      await waitFor(() => expect(actions).toHaveBeenLastCalledWith(owner, second.activationId, secondGrant, actionCursor));
      await user.selectOptions(screen.getByRole('combobox', { name: shell.ru.language }), 'es');
      expect(within(screen.getByRole('navigation', { name: shell.es.main })).getByRole('link', { name: shell.es.access })).toHaveAttribute('aria-current', 'page');
      expect(screen.queryByText('changed-action')).not.toBeInTheDocument();
    } finally {
      next.release();
    }
    expect(await screen.findByText(employeeGrantMessages.es.actionUnavailable)).toBeVisible();
    expect(screen.queryByText('changed-action')).not.toBeInTheDocument();
    expect(actions).toHaveBeenCalledTimes(2);
    expect(fixture.decide).not.toHaveBeenCalled();
  });

  it('preserves the reviewed identity on RU/ES switches with translated scope and controls', async () => {
    const fixture = renderReview();
    const view = await region();
    await fixture.user.click(await openButton(view, secondGrant));
    expect(await view.findByText(fixture.second.executionBinding)).toBeVisible();
    for (const locale of ['ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const messages = employeeGrantMessages[locale];
      const translated = within(screen.getByRole('region', { name: messages.title }));
      expect(translated.getByText(messages.detailScope)).toBeVisible();
      expect(translated.queryByText(messages.scope)).not.toBeInTheDocument();
      expect(translated.getByText(messages.details)).toBeVisible();
      expect(translated.getByText(fixture.second.clientId)).toBeVisible();
      expect(translated.getByText(secondGrant)).toBeVisible();
      expect(translated.getByRole('button', { name: messages.back })).toBeVisible();
      expect(translated.getByRole('button', { name: messages.refresh })).toBeVisible();
    }
    expect(fixture.details).toHaveBeenCalledExactlyOnceWith(owner, fixture.second.activationId, secondGrant);
  });
});
