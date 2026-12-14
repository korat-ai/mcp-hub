import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { routeTree } from '@/routeTree.gen';
import type { ServiceRequestDto, ServiceRequestsDto } from '@/types/api';
import { server } from '../setup';

const employee = '11000000-1111-4111-a111-111111111111';
const owner = '22000000-1111-4111-a111-111111111111';
const otherAccount = '33000000-1111-4111-a111-111111111111';
const serviceName = 'Runbooks';
const endpoint = '/api/organization-sharing/service-requests';
const receivedHeading = 'Service access requests';
const sentHeading = 'Your service requests';
const approvalLimit = 'Approved. Connection is not available yet.';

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

function renderRequests(role: 'sent' | 'received', entries = [request()]) {
  let accountId = role === 'sent' ? employee : owner;
  const response: ServiceRequestsDto = {
    accountId, sent: role === 'sent' ? entries : [], received: role === 'received' ? entries : [],
  };
  const reads = vi.fn((): Response | Promise<Response> => HttpResponse.json(response));
  const calls: Call[] = [];
  const statuses = { approve: 'approved', deny: 'denied', withdraw: 'withdrawn' } as const;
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
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const history = createMemoryHistory({ initialEntries: [role === 'sent' ? '/app/catalog' : '/app/grants'] });
  const router = createRouter({ routeTree, history, basepath: '/app' });
  const user = userEvent.setup();
  vi.stubGlobal('matchMedia', (media: string) => ({ matches: false, media, addEventListener: vi.fn(), removeEventListener: vi.fn() }));
  render(
    <QueryClientProvider client={client}>
      <ThemeProvider><RouterProvider router={router} /></ThemeProvider>
    </QueryClientProvider>,
  );
  return { user, response, calls, reads, decision, changeAccount: (id: string) => { accountId = id; } };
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

afterEach(() => {
  act(() => setLanguage('auto'));
  onlineManager.setOnline(true);
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  document.cookie = '__Host-XSRF-TOKEN=; Max-Age=0; path=/; Secure';
});

describe('employee and owner service requests', () => {
  it.each(['pending', 'approved'] as const)('withdraws a %s employee request even when ordinary catalog is denied', async (status) => {
    document.cookie = '__Host-XSRF-TOKEN=synthetic-csrf; path=/; Secure';
    const row = request({ status, offlineAccess: true, mode: 'localProfile' });
    const fixture = renderRequests('sent', [row]);
    const dialog = within(await openDialog(fixture, row.id, sentHeading, 'Withdraw request'));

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
    expect(dialog.getByText(new Date(row.approvedAt).toLocaleString('en'))).toHaveAttribute('datetime', row.approvedAt);
    expect(dialog.getByText(new Date(row.expiresAt).toLocaleString('en'))).toHaveAttribute('datetime', row.expiresAt);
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

  it('reviews an exact namesake by keyboard in three languages even when owner grants fail', async () => {
    const first = request({ callbackNumber: 1 });
    const second = request({
      id: '44000000-1111-4111-a111-111111111112',
      publicationId: '66000000-1111-4111-a111-111111111112',
      revision: '77000000-1111-4111-a111-111111111112',
      callbackNumber: 2,
    });
    const fixture = renderRequests('received', [first, second]);
    const disclosure = await summary(receivedHeading, second.id);
    expect(disclosure).toHaveTextContent(second.id);
    expect(disclosure).toHaveTextContent(second.organizationName);
    expect(await summary(receivedHeading, first.id)).toHaveTextContent(first.id);
    act(() => disclosure.focus());
    await fixture.user.keyboard('{Enter}');
    expect(within(disclosure.parentElement!).getByText('Callback number').nextElementSibling).toHaveTextContent('2');
    const approve = within(disclosure.parentElement!).getByRole('button', { name: 'Approve' });
    act(() => approve.focus());
    await fixture.user.keyboard('{Enter}');
    const modal = await screen.findByRole('dialog', { name: 'Approve the request for Runbooks?' });
    expect(within(modal).getByText(second.revision)).toBeVisible();
    expect(within(modal).getByText('Callback number').nextElementSibling).toHaveTextContent('2');
    expect(within(modal).queryByText(first.revision)).toBeNull();
    expect(within(modal).queryByText('offline_access')).toBeNull();
    const confirm = within(modal).getByRole('button', { name: 'Approve' });
    act(() => confirm.focus());

    act(() => setLanguage('ru'));
    expect(screen.getByRole('dialog', { name: 'Одобрить запрос к сервису «Runbooks»?' })).toBe(modal);
    expect(within(modal).getByRole('button', { name: 'Одобрить' })).toBe(confirm);
    expect(within(modal).getByText('Номер адреса возврата').nextElementSibling).toHaveTextContent('2');
    expect(confirm).toHaveFocus();
    act(() => setLanguage('es'));
    expect(screen.getByRole('dialog', { name: '¿Aprobar la solicitud para Runbooks?' })).toBe(modal);
    expect(within(modal).getByRole('button', { name: 'Aprobar' })).toHaveFocus();
    expect(within(modal).getByText('Número de URL de retorno').nextElementSibling).toHaveTextContent('2');
    expect(within(modal).getByText(second.revision)).toBeVisible();

    await fixture.user.keyboard('{Enter}');
    expect(await screen.findByText('Solicitud aprobada. La conexión aún no está disponible.')).toBeVisible();
    expect(await summary('Solicitudes de acceso a servicios', first.id)).toHaveTextContent('Pendiente');
    expect(await summary('Solicitudes de acceso a servicios', second.id)).toHaveTextContent('Aprobada');
    expect(fixture.calls).toMatchObject([{ id: second.id, action: 'approve', body: { accountId: owner, version: second.version } }]);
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

  it('rejects the same name and request version if the candidate changed', async () => {
    const row = request();
    const fixture = renderRequests('received', [row]);
    const dialog = within(await openDialog(fixture, row.id, receivedHeading, 'Approve'));
    fixture.response.received = [{ ...row, revision: '77000000-1111-4111-a111-111111111199' }];
    await fixture.user.click(dialog.getByRole('button', { name: 'Approve' }));
    expect(await screen.findByText(/this request changed/i)).toBeVisible();
    expect(fixture.calls).toEqual([]);
  });

  it('withdraws after a concurrent approval using the originally confirmed version', async () => {
    const row = request();
    const fixture = renderRequests('sent', [row]);
    const dialog = within(await openDialog(fixture, row.id, sentHeading, 'Withdraw request'));
    fixture.response.sent = [{ ...row, status: 'approved', version: '55000000-1111-4111-a111-111111111122' }];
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
    expect(screen.queryByText(approvalLimit)).toBeNull();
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
    expect(await screen.findByText(approvalLimit)).toBeVisible();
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
