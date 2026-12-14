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
    await user.click(await screen.findByRole('button', { name: 'Отозвать' }));
    const dialog = screen.getByRole('dialog');
    expect(dialog).toHaveAccessibleName('Отозвать у клиента «Equipo {server}» доступ к серверу «Отчёты · julio»?');
    expect(screen.queryByText('Other service')).toBeNull();
    act(() => setLanguage('es'));
    expect(screen.getByRole('dialog')).toBe(dialog);
    expect(dialog).toHaveAccessibleName('¿Revocar el acceso de Equipo {server} a Отчёты · julio?');
    expect(writes).toEqual([]);
    expect(history.location.href).toBe(grants);
    await user.click(within(dialog).getByRole('button', { name: 'Revocar' }));
    expect(await screen.findByText('Revocado')).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Revocar' })).toBeNull();
    expect(writes).toEqual(['/api/grants/g-1/revoke']);
  });

  it('drops a stale revoke prompt on interrupted verification and requires a new choice', async () => {
    server.use(http.get('/api/grants', () => HttpResponse.json([fixture])));
    setLanguage('es');
    const { user, client } = open();
    await user.click(await screen.findByRole('button', { name: 'Revocar' }));
    expect(screen.getByRole('dialog')).toBeVisible();
    act(() => onlineManager.setOnline(false));
    await act(async () => { await client.refetchQueries({ queryKey: queryKeys.grants.all }); });
    expect(await screen.findByRole('alert')).toHaveTextContent('Sin conexión');
    expect(screen.queryByText(agent)).toBeNull();
    expect(screen.queryByRole('dialog')).toBeNull();
    act(() => onlineManager.setOnline(true));
    expect(await screen.findByText(agent)).toBeVisible();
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
    const heading = screen.getByRole('heading', { level: 2 });
    expect(heading).toHaveTextContent(agent);
    expect(heading).toHaveTextContent(service);
    await user.click(button);
    await waitFor(() => expect(writes).toEqual(['/api/access-requests/req-7/' + suffix]));
    expect(await screen.findByRole('heading', { name: result })).toBeVisible();
    expect(screen.queryByRole('button', { name: action })).toBeNull();
  });
});
