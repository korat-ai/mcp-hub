import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import { server } from '../setup';

const owner = 'd463bd34-8bc7-4c26-a54e-7177bda99991';
const agent = 'Equipo {server}';
const service = 'Отчёты · julio';
const fixture = {
  id: 'g-1', agentClientId: 'client-key', mcpServerId: 'source-key',
  agentName: agent, serverName: service, status: 'Active', approvedAt: '2026-04-05T14:12:00Z',
};
const grants = '/app/grants?server=source-key';

function open(path = grants) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const history = createMemoryHistory({ initialEntries: [path] });
  const router = createRouter({ routeTree, basepath: '/app', history });
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: owner, displayName: 'Anna', email: 'anna@example.test', providers: [], pendingEmailChange: null,
    })),
    http.get('/api/version', () => HttpResponse.json({})),
    http.get('/api/organization-sharing/service-requests', () => new HttpResponse(null, { status: 404 })),
  );
  render(<ThemeProvider><QueryClientProvider client={client}>
    <RouterProvider router={router} />
  </QueryClientProvider></ThemeProvider>);
  return { user: userEvent.setup(), client, history };
}

afterEach(() => act(() => {
  onlineManager.setOnline(true);
  setLanguage('auto');
}));

describe('access administration across languages', () => {
  it('never replays an approval after reconnecting and allows a fresh explicit decision', async () => {
    const writes: string[] = [];
    server.use(
      http.get('/api/access-requests/via-phone', () => HttpResponse.json({
        id: 'via-phone', agentClientId: 'client-key', agentNodeId: 'agent', agentNodeName: agent,
        mcpServerId: 'source-key', mcpServerName: service, publisherNodeId: null, publisherNodeName: null,
        status: writes.length ? 'Approved' : 'Pending', requestedAt: '2026-05-15T19:27:00Z',
      })),
      http.post('/api/access-requests/:id/:decision', ({ request }) => {
        writes.push(new URL(request.url).pathname);
        return HttpResponse.json({});
      }),
    );
    setLanguage('es');
    const { user, client } = open('/app/approve/via-phone');
    const button = await screen.findByRole('button', { name: 'Permitir acceso' });
    act(() => onlineManager.setOnline(false));
    await user.click(button);
    const attempt = client.getMutationCache().getAll()[0];
    const paused = attempt.state.isPaused;
    act(() => onlineManager.setOnline(true));
    await waitFor(() => expect(attempt.state.status).not.toBe('pending'));
    expect(writes).toEqual([]);
    expect(paused).toBe(false);
    expect(attempt.state.status).toBe('error');
    // The accessible name stays the same while the previous decision settles.
    const retry = await screen.findByRole('button', { name: 'Permitir acceso' });
    await waitFor(() => expect(retry).toBeEnabled());
    await user.click(retry);
    await waitFor(() => expect(writes).toEqual(['/api/access-requests/via-phone/approve']));
  });

  it('routes a changed definition to its own review before approval and preserves the comparison across languages', async () => {
    const writes: string[] = [];
    const requestedAt = '2026-04-05T14:12:00Z';
    server.use(
      http.get('/api/space', () => HttpResponse.json({
        id: { value: 'home' }, displayName: 'Home', nodes: [], mcpServers: [],
        pendingAccessRequests: [{
          id: { value: 'req-7' }, consumerId: { value: 'client-key' }, consumerDisplayName: agent,
          mcpServerId: { value: 'source-key' }, mcpServerDisplayName: service, publisherNodeName: 'Laptop',
          hasDefinitionChange: true, status: 'Pending', requestedAt,
        }],
      })),
      http.get('/api/access-requests/req-7', () => HttpResponse.json({
        id: 'req-7', agentClientId: 'client-key', agentNodeId: 'agent', agentNodeName: agent,
        mcpServerId: 'source-key', mcpServerName: service, publisherNodeId: 'local', publisherNodeName: 'Laptop',
        status: writes.length ? 'Approved' : 'Pending', requestedAt,
        definitionChange: writes.length ? null : {
          changedAt: requestedAt, previousCommand: 'example', previousArguments: 'informe-old',
          currentCommand: 'example', currentArguments: 'informe-{id}',
        },
      })),
      http.post('/api/access-requests/:id/:action', ({ request }) => {
        writes.push(new URL(request.url).pathname);
        return HttpResponse.json({});
      }),
    );
    setLanguage('es');
    const { user, history, client } = open('/app/');
    // Simulate a still-fresh detail read from before the publisher changed.
    client.setQueryData(queryKeys.accessRequests.forViewer('req-7', owner, 'home'), {
      id: 'req-7', consumerId: 'client-key', status: 'Pending', requestedAt,
      agentNodeName: 'Cached agent', mcpServerId: 'source-key', mcpServerName: 'Before the change',
      publisherNodeId: 'local', publisherNodeName: 'Laptop',
    });
    const review = await screen.findByRole('link', { name: 'Comparar comandos' });
    expect(review).toHaveAttribute('href', '/app/approve/req-7');
    expect(screen.queryByRole('button', { name: 'Aprobar' })).toBeNull();
    expect(screen.queryByText('informe-old')).toBeNull();
    review.focus();
    await user.keyboard('{Enter}');
    expect(await screen.findByText('Antes')).toBeVisible();
    expect(history.location.pathname).toBe('/app/approve/req-7');
    act(() => setLanguage('ru'));
    const old = screen.getByText('Было').parentElement!;
    const current = screen.getByText('Стало').parentElement!;
    expect(within(old).getByText('Команда')).toBeVisible();
    expect(within(old).getByText('informe-old')).toBeVisible();
    expect(within(current).getByText('Аргументы')).toBeVisible();
    expect(within(current).getByText('informe-{id}')).toBeVisible();
    const allow = screen.getByRole('button', { name: 'Разрешить доступ' });
    await waitFor(() => expect(allow).toBeEnabled());
    expect(current.compareDocumentPosition(allow) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(writes).toEqual([]);
    await user.click(allow);
    await waitFor(() => expect(writes).toEqual(['/api/access-requests/req-7/approve']));
    await waitFor(() => expect(screen.queryByText('informe-old')).toBeNull());
  });

  it('changes a confirmation in place without changing the target or exposing a filtered grant', async () => {
    const writes: string[] = [];
    server.use(
      http.get('/api/grants', () => HttpResponse.json([
        { ...fixture, id: 'other', mcpServerId: 'other-key', serverName: 'Other service' },
        { ...fixture, status: writes.length ? 'Revoked' : 'Active' },
      ])),
      http.post('/api/grants/:id/revoke', ({ request }) => {
        writes.push(new URL(request.url).pathname);
        return new HttpResponse(null, { status: 204 });
      }),
    );
    setLanguage('ru');
    const { user, history } = open();
    await user.click(await screen.findByRole('button', {
      name: 'Отозвать у клиента «Equipo {server}» доступ к серверу «Отчёты · julio»',
    }));
    const dialog = screen.getByRole('dialog');
    expect(dialog).toHaveAccessibleName('Отозвать у клиента «Equipo {server}» доступ к серверу «Отчёты · julio»?');
    expect(within(dialog).getByText('g-1')).toBeVisible();
    expect(screen.queryByText('Other service')).toBeNull();
    act(() => setLanguage('es'));
    expect(screen.getByRole('dialog')).toBe(dialog);
    expect(dialog).toHaveAccessibleName('¿Revocar el acceso de Equipo {server} a Отчёты · julio?');
    expect(within(dialog).getByText('g-1')).toBeVisible();
    expect(within(dialog).getByText('source-key')).toBeVisible();
    expect(writes).toEqual([]);
    expect(history.location.href).toBe(grants);
    await user.click(within(dialog).getByRole('button', { name: 'Revocar' }));
    expect(await screen.findByText('Revocado')).toBeVisible();
    expect(screen.queryByRole('button', { name: /^Revocar\b/ })).toBeNull();
    expect(writes).toEqual(['/api/grants/g-1/revoke']);
  });

  it('drops a stale revoke prompt on interrupted verification and requires a new choice', async () => {
    server.use(http.get('/api/grants', () => HttpResponse.json([fixture])));
    setLanguage('es');
    const { user, client } = open();
    await user.click(await screen.findByRole('button', {
      name: 'Revocar el acceso de Equipo {server} a Отчёты · julio',
    }));
    expect(screen.getByRole('dialog')).toBeVisible();
    act(() => onlineManager.setOnline(false));
    await act(async () => { await client.refetchQueries({ queryKey: queryKeys.grants.all }); });
    expect(await screen.findByRole('alert')).toHaveTextContent('Sin conexión');
    expect(screen.queryByText(agent)).toBeNull();
    expect(screen.queryByRole('dialog')).toBeNull();
    act(() => onlineManager.setOnline(true));
    expect(await screen.findByText(agent)).toBeVisible();
    expect(screen.getByRole('button', { name: 'Revocar el acceso de Equipo {server} a Отчёты · julio' })).toBeEnabled();
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it.each([
    { locale: 'es', action: 'Permitir acceso', suffix: 'approve', result: 'Solicitud aprobada' },
    { locale: 'ru', action: 'Отклонить', suffix: 'deny', result: 'Заявка отклонена' },
  ] as const)('keeps $action bound to the correct request and outcome', async ({ locale, action, suffix, result }) => {
    const writes: string[] = [];
    server.use(
      http.get('/api/access-requests/req-7', () => HttpResponse.json({
        id: 'req-7', agentClientId: 'client-key', agentNodeId: 'agent', agentNodeName: agent,
        mcpServerId: 'source-key', mcpServerName: service, publisherNodeId: null, publisherNodeName: null,
        status: writes.length ? (writes[0].endsWith('/approve') ? 'Approved' : 'Denied') : 'Pending',
        requestedAt: new Date().toISOString(),
      })),
      http.post('/api/access-requests/:id/:action', ({ request }) => {
        writes.push(new URL(request.url).pathname);
        return HttpResponse.json({});
      }),
    );
    setLanguage(locale);
    const { user } = open('/app/approve/req-7');
    const button = await screen.findByRole('button', { name: action });
    const heading = screen.getByRole('heading', { level: 1 });
    expect(heading).toHaveTextContent(agent);
    expect(heading).toHaveTextContent(service);
    await user.click(button);
    await waitFor(() => expect(writes).toEqual(['/api/access-requests/req-7/' + suffix]));
    expect(await screen.findByRole('heading', { name: result, level: 1 })).toBeVisible();
    expect(screen.queryByRole('button', { name: action })).toBeNull();
  });
});
