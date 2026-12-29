import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { afterEach, expect, it } from 'vitest';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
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
  await user.click(await screen.findByRole('button', { name: new RegExp(`^${revoke}`, 'i') }));
  const dialog = within(await screen.findByRole('dialog'));
  await user.click(dialog.getByRole('button', { name: revoke }));

  const problem = await dialog.findByRole('alert');
  expect(problem).toHaveTextContent(title);
  expect(problem).toHaveTextContent(DETAIL);
  expect(dialog.getByRole('button', { name: retry })).toBeEnabled();

  // Closing the dialog does not lose the way back to it.
  await user.click(dialog.getByRole('button', { name: cancel }));
  await user.click(await screen.findByRole('button', { name: new RegExp(`^${retry}`, 'i') }));
  const again = within(await screen.findByRole('dialog'));
  expect(again.getByRole('alert')).toHaveTextContent(DETAIL);

  stuck.clear();
  await user.click(again.getByRole('button', { name: retry }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(revokes).toEqual(['g1', 'g1']);
  expect(screen.queryByRole('button', { name: new RegExp(`^${retry}`, 'i') })).toBeNull();
  expect(screen.queryByRole('button', { name: new RegExp(`^${revoke}`, 'i') })).toBeNull();
});

it('keeps each unfinished revoke retryable', async () => {
  setLanguage('en');
  serve([grant('g1', 'Notes'), grant('g2', 'Tickets')]);
  const { user } = renderApp('/app/grants');
  for (let left = 2; left > 0; left -= 1) {
    const buttons = await screen.findAllByRole('button', { name: /^Revoke / });
    expect(buttons).toHaveLength(left);
    await user.click(buttons[0]);
    const dialog = within(await screen.findByRole('dialog'));
    await user.click(dialog.getByRole('button', { name: 'Revoke' }));
    await dialog.findByRole('alert');
    await user.click(dialog.getByRole('button', { name: 'Cancel' }));
  }
  expect(await screen.findAllByRole('button', { name: /^Retry / })).toHaveLength(2);
});

it('needs no explanation from the server to say that the permission is revoked', async () => {
  setLanguage('en');
  serve([grant('g1', 'Notes')], { code: 'teardown_incomplete' });
  const { user } = renderApp('/app/grants');
  await user.click(await screen.findByRole('button', { name: /^Revoke / }));
  const dialog = within(await screen.findByRole('dialog'));
  await user.click(dialog.getByRole('button', { name: 'Revoke' }));
  expect(await dialog.findByRole('alert')).toHaveTextContent(/^The permission is revoked/);
  expect(dialog.getByRole('button', { name: 'Retry' })).toBeEnabled();
  expect(screen.queryByText(/revoke failed/)).toBeNull();
});

function deferred() {
  let release!: () => void;
  const pending = new Promise<void>(resolve => { release = resolve; });
  return { pending, release };
}

it('keeps the same confirmation through a revoked GET before an unfinished POST, and retries only on confirmation', async () => {
  setLanguage('en');
  const response = deferred();
  const original = grant('g1', 'Notes');
  let current = original;
  const writes: string[] = [];
  server.use(
    http.get('/api/space', () => HttpResponse.json(space({ viewerId: 'test-owner' }))),
    http.get('/api/grants', () => HttpResponse.json([current])),
    http.post('/api/grants/:id/revoke', async ({ params }) => {
      writes.push(String(params.id));
      current = { ...original, status: 'Revoked', revokedAt: new Date().toISOString() };
      if (writes.length === 1) {
        await response.pending;
        return HttpResponse.json(incomplete, { status: 503 });
      }
      return new HttpResponse(null, { status: 204 });
    }),
  );
  const { user, client } = renderApp('/app/grants');
  try {
    await user.click(await screen.findByRole('button', { name: /^Revoke / }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'Revoke' }));
    await waitFor(() => expect(writes).toEqual(['g1']));
    await act(() => client.refetchQueries({ queryKey: queryKeys.grants.all }));
    expect(client.getQueryData(queryKeys.grants.all)).toEqual([current]);
    expect(current.status).toBe('Revoked');
    expect(screen.getByRole('dialog')).toBe(dialog);
    expect(within(dialog).getByRole('button', { name: 'Revoke' })).toBeDisabled();

    response.release();
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(DETAIL);
    const retry = await within(dialog).findByRole('button', { name: 'Retry' });
    await waitFor(() => expect(retry).toBeEnabled());
    expect(screen.getByRole('dialog')).toBe(dialog);
    expect(writes).toEqual(['g1']);
    await user.click(retry);
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(writes).toEqual(['g1', 'g1']);
  } finally {
    response.release();
  }
});

it.each(['changed grant identity', 'replacement Space'] as const)('drops the old selection and never retries a late failure after %s', async (change) => {
  setLanguage('en');
  const response = deferred();
  const original = grant('g1', 'Notes');
  let current = original;
  let workspace = space({ viewerId: 'test-owner' });
  const writes: string[] = [];
  server.use(
    http.get('/api/space', () => HttpResponse.json(workspace)),
    http.get('/api/grants', () => HttpResponse.json([current])),
    http.post('/api/grants/:id/revoke', async ({ params }) => {
      writes.push(String(params.id));
      await response.pending;
      return HttpResponse.json(incomplete, { status: 503 });
    }),
  );
  const { user, client } = renderApp('/app/grants');
  try {
    await user.click(await screen.findByRole('button', { name: /^Revoke / }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'Revoke' }));
    await waitFor(() => expect(writes).toEqual(['g1']));
    if (change === 'changed grant identity') {
      current = { ...original, consumerId: 'replacement-client', status: 'Revoked' };
      await act(() => client.refetchQueries({ queryKey: queryKeys.grants.all }));
    } else {
      workspace = { ...workspace, id: { value: 'replacement-space' } };
      current = { ...original, status: 'Revoked' };
      await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
    }
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    response.release();
    await waitFor(() => expect(client.isMutating()).toBe(0));
    await act(() => client.refetchQueries({ queryKey: queryKeys.grants.all }));
    expect(await screen.findByText('Revoked')).toBeVisible();
    expect(screen.queryByRole('button', { name: /^Retry / })).toBeNull();
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(writes).toEqual(['g1']);
  } finally {
    response.release();
  }
});

it('rejects the old confirmation against a replacement Space before the UI rerenders', async () => {
  setLanguage('en');
  const workspace = space({ viewerId: 'test-owner' });
  const original = grant('g1', 'Notes');
  const writes: string[] = [];
  server.use(
    http.get('/api/space', () => HttpResponse.json(workspace)),
    http.get('/api/grants', () => HttpResponse.json([original])),
    http.post('/api/grants/:id/revoke', ({ params }) => {
      writes.push(String(params.id));
      return new HttpResponse(null, { status: 204 });
    }),
  );
  const { user, client } = renderApp('/app/grants');
  await user.click(await screen.findByRole('button', { name: /^Revoke / }));
  const confirm = within(await screen.findByRole('dialog')).getByRole('button', { name: 'Revoke' });
  act(() => {
    client.setQueryData(queryKeys.space.all, { ...workspace, id: { value: 'replacement-space' } });
    fireEvent.click(confirm);
  });
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(writes).toEqual([]);
});

it('identifies the selected same-named client even when the other client is filtered out', async () => {
  setLanguage('en');
  const first = { ...grant('g1', 'Notes'), consumerId: 'a-1', agentName: 'Alice' };
  const second = { ...grant('g2', 'Tickets'), consumerId: 'a-2', agentName: 'Alice' };
  serve([first, second]);
  renderApp('/app/grants?agent=a-2');
  const chip = await screen.findByTestId('active-filter-chip');
  expect(chip).toHaveTextContent('Alice (a-2)');
  expect(screen.queryByText('Notes')).toBeNull();
});

it.each(['replacement Space', 'replacement viewer'] as const)('requires a fresh grant list before selecting again in a %s', async (change) => {
  setLanguage('en');
  const listReply = deferred();
  const profileReply = deferred();
  let workspace = space({ viewerId: 'test-owner' });
  const original = { ...grant('g1', 'Old notes'), mcpServerId: 'server-reused', agentName: 'Old client' };
  const replacement = { ...original, agentName: 'New client', serverName: 'New notes' };
  let switched = false;
  let replacementReads = 0;
  const writes: string[] = [];
  server.use(
    http.get('/api/space', () => HttpResponse.json(workspace)),
    http.get('/api/grants', async () => {
      if (!switched) return HttpResponse.json([original]);
      replacementReads += 1;
      await listReply.pending;
      return HttpResponse.json([replacement]);
    }),
    http.post('/api/grants/:id/revoke', ({ params }) => {
      writes.push(String(params.id));
      return new HttpResponse(null, { status: 204 });
    }),
  );
  const { user, client } = renderApp('/app/grants');
  try {
    await user.click(await screen.findByRole('button', { name: /^Revoke access for Old client/ }));
    const oldDialog = await screen.findByRole('dialog', { name: /Old client/ });
    const oldConfirm = within(oldDialog).getByRole('button', { name: 'Revoke' });
    switched = true;
    if (change === 'replacement Space') {
      workspace = { ...workspace, id: { value: 'replacement-space' } };
    } else {
      workspace = { ...workspace, viewerId: 'replacement-owner' };
      server.use(http.get('/api/auth/me', async () => {
        await profileReply.pending;
        return HttpResponse.json({
          userId: 'replacement-owner', displayName: 'Replacement owner', email: 'replacement@example.test',
          providers: [], pendingEmailChange: null,
        });
      }));
    }
    await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
    await waitFor(() => expect(replacementReads).toBeGreaterThan(0));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(client.getQueryData(queryKeys.grants.all)).toBeUndefined();
    expect(screen.queryByRole('button', { name: /^Revoke access for Old client/ })).toBeNull();
    expect(screen.queryByText('Old notes')).toBeNull();
    fireEvent.click(oldConfirm);
    expect(writes).toEqual([]);

    profileReply.release();
    await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('idle'));
    expect(screen.queryByRole('button', { name: /^Revoke access for Old client/ })).toBeNull();
    expect(screen.queryByRole('button', { name: /^Revoke access for New client/ })).toBeNull();
    listReply.release();
    await user.click(await screen.findByRole('button', { name: /^Revoke access for New client/ }));
    const currentDialog = await screen.findByRole('dialog', { name: /New client.*New notes/ });
    expect(within(currentDialog).getByText('g1')).toBeVisible();
    expect(currentDialog).not.toHaveTextContent('Old client');
    expect(currentDialog).not.toHaveTextContent('Old notes');
    expect(writes).toEqual([]);
    await user.click(within(currentDialog).getByRole('button', { name: 'Revoke' }));
    await waitFor(() => expect(writes).toEqual(['g1']));
  } finally {
    listReply.release();
    profileReply.release();
  }
});
