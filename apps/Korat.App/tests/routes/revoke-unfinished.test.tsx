import { act, screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { afterEach, expect, it } from 'vitest';
import { setLanguage } from '@/i18n';
import type { GrantDto } from '@/types/api';
import { renderApp, space } from '../render-app';
import { server } from '../setup';

const DETAIL = 'Closing 1 session was not confirmed.';

function grant(id: string, serverName: string): GrantDto {
  return {
    id, consumerId: 'planner', mcpServerId: id, agentName: 'Planner', serverName,
    status: 'Active', approvedAt: new Date().toISOString(), revokedAt: null,
  };
}

afterEach(() => act(() => setLanguage('auto')));

const incomplete = { code: 'teardown_incomplete', detail: DETAIL };

function serve(grants: GrantDto[], problem: object = incomplete) {
  const revokes: string[] = [];
  const stuck = new Set(grants.map(({ id }) => String(id)));
  server.use(
    http.get('/api/space', () => HttpResponse.json(space())),
    http.get('/api/grants', () => HttpResponse.json(grants)),
    http.get('/api/organization-sharing/service-requests', () => new HttpResponse(null, { status: 404 })),
    http.post('/api/grants/:id/revoke', ({ params }) => {
      const id = String(params.id);
      revokes.push(id);
      grants = grants.map((g) => g.id === id ? { ...g, status: 'Revoked', revokedAt: new Date().toISOString() } : g);
      return stuck.has(id)
        ? HttpResponse.json(problem,
          { status: 503, headers: { 'Content-Type': 'application/problem+json' } })
        : new HttpResponse(null, { status: 204 });
    }),
  );
  return { revokes, stuck };
}

it.each([
  ['en', 'Revoke', 'Retry', 'Cancel', 'The permission is revoked, but some sessions may still be open.'],
  ['ru', 'Отозвать', 'Повторить', 'Отмена', 'Разрешение отозвано, но некоторые сеансы могли остаться открытыми.'],
  ['es', 'Revocar', 'Reintentar', 'Cancelar', 'El permiso está revocado, pero puede que algunas sesiones sigan abiertas.'],
] as const)('lets the owner finish a revoke that left sessions open (%s)', async (locale, revoke, retry, cancel, title) => {
  setLanguage(locale);
  const { revokes, stuck } = serve([grant('g1', 'Notes')]);
  const { user } = renderApp('/app/grants');
  await user.click(await screen.findByRole('button', { name: revoke }));
  const dialog = within(await screen.findByRole('dialog'));
  await user.click(dialog.getByRole('button', { name: revoke }));

  const problem = await dialog.findByRole('alert');
  expect(problem).toHaveTextContent(title);
  expect(problem).toHaveTextContent(DETAIL);
  expect(dialog.getByRole('button', { name: retry })).toBeEnabled();

  // Closing the dialog does not lose the way back to it.
  await user.click(dialog.getByRole('button', { name: cancel }));
  await user.click(await screen.findByRole('button', { name: retry }));
  const again = within(await screen.findByRole('dialog'));
  expect(again.getByRole('alert')).toHaveTextContent(DETAIL);

  stuck.clear();
  await user.click(again.getByRole('button', { name: retry }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(revokes).toEqual(['g1', 'g1']);
  expect(screen.queryByRole('button', { name: retry })).toBeNull();
  expect(screen.queryByRole('button', { name: revoke })).toBeNull();
});

it('keeps each unfinished revoke retryable', async () => {
  setLanguage('en');
  serve([grant('g1', 'Notes'), grant('g2', 'Tickets')]);
  const { user } = renderApp('/app/grants');
  for (let left = 2; left > 0; left -= 1) {
    const buttons = await screen.findAllByRole('button', { name: 'Revoke' });
    expect(buttons).toHaveLength(left);
    await user.click(buttons[0]);
    const dialog = within(await screen.findByRole('dialog'));
    await user.click(dialog.getByRole('button', { name: 'Revoke' }));
    await dialog.findByRole('alert');
    await user.click(dialog.getByRole('button', { name: 'Cancel' }));
  }
  expect(await screen.findAllByRole('button', { name: 'Retry' })).toHaveLength(2);
});

it('needs no explanation from the server to say that the permission is revoked', async () => {
  setLanguage('en');
  serve([grant('g1', 'Notes')], { code: 'teardown_incomplete' });
  const { user } = renderApp('/app/grants');
  await user.click(await screen.findByRole('button', { name: 'Revoke' }));
  const dialog = within(await screen.findByRole('dialog'));
  await user.click(dialog.getByRole('button', { name: 'Revoke' }));
  expect(await dialog.findByRole('alert')).toHaveTextContent(/^The permission is revoked/);
  expect(dialog.getByRole('button', { name: 'Retry' })).toBeEnabled();
  expect(screen.queryByText(/revoke failed/)).toBeNull();
});
