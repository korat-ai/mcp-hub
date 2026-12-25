import { onlineManager } from '@tanstack/react-query';
import { act, screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import type { NodeDto } from '@/types/api';
import { renderApp, space } from '../render-app';
import { server } from '../setup';

const runtime: NodeDto = {
  id: { value: 'studio' }, displayName: 'Studio Mac', status: 'Online',
  lastSeenAt: new Date().toISOString(), note: null,
};
let reachable = true;

beforeEach(() => {
  reachable = true;
  act(() => setLanguage('en'));
  server.use(http.get('/api/space', () => reachable
    ? HttpResponse.json(space({ nodes: [runtime] }))
    : HttpResponse.error()));
});
afterEach(() => act(() => {
  onlineManager.setOnline(true);
  setLanguage('auto');
}));

type App = ReturnType<typeof renderApp>;

/** The regular 5s poll, without waiting for it. */
async function poll({ client }: App) {
  await act(() => client.refetchQueries({ queryKey: queryKeys.space.all }));
}

const interruptions = {
  'a failed poll': async (app: App) => {
    reachable = false;
    await poll(app);
    await screen.findByText(/^Could not load/);
  },
  'a lost connection': async ({ client }: App) => {
    act(() => onlineManager.setOnline(false));
    act(() => { void client.refetchQueries({ queryKey: queryKeys.space.all }); });
    await screen.findByText(/^You are offline/);
  },
};
const each = Object.entries(interruptions).map(([name, interrupt]) => ({ name, interrupt }));

async function recover(app: App) {
  reachable = true;
  act(() => onlineManager.setOnline(true));
  await poll(app);
}

describe('what the owner is typing', () => {
  it.each(each)('stays in the new server form through $name', async ({ interrupt }) => {
    const app = renderApp('/app/servers/new');
    const dialog = await screen.findByRole('dialog');
    const form = within(dialog);
    await app.user.type(form.getByLabelText('Name'), 'Team notes');
    await app.user.selectOptions(form.getByLabelText('Auth'), 'bearer');
    await app.user.type(form.getByLabelText('Secret'), 'synthetic-secret');

    await interrupt(app);
    expect(screen.getByRole('dialog')).toBe(dialog);
    // The list behind the dialog is hidden, because it is no longer current.
    expect(screen.queryByText('Synthetic notes')).toBeNull();

    await recover(app);
    expect(screen.getByRole('dialog')).toBe(dialog);
    expect(form.getByLabelText('Name')).toHaveValue('Team notes');
    expect(form.getByLabelText('Secret')).toHaveValue('synthetic-secret');
  });

  it('opens the created server although a poll failed while it was being created', async () => {
    let finish!: () => void;
    const creating = new Promise<void>((resolve) => { finish = resolve; });
    let posts = 0;
    server.use(
      http.post('/api/mcp-servers/detect-auth', () => HttpResponse.json({ authMode: 'none' })),
      http.post('/api/mcp-servers', async () => {
        posts += 1;
        await creating;
        return HttpResponse.json({ id: 'created', displayName: 'Team notes', status: 'Published' }, { status: 201 });
      }),
    );
    const app = renderApp('/app/servers/new');
    const form = within(await screen.findByRole('dialog'));
    await app.user.type(form.getByLabelText('Name'), 'Team notes');
    await app.user.type(form.getByLabelText('Remote URL'), 'https://mcp.example.test/mcp');
    await app.user.click(form.getByRole('button', { name: 'Add HTTP MCP server' }));
    await waitFor(() => expect(posts).toBe(1));

    await interruptions['a failed poll'](app);
    reachable = true;
    finish();
    await waitFor(() => expect(app.history.location.pathname).toBe('/app/servers/created'));
  });

  it('keeps the runtime setup dialog open through a failed poll', async () => {
    const app = renderApp('/app/nodes/how_to_add');
    const dialog = await screen.findByRole('dialog');
    await interruptions['a failed poll'](app);
    expect(screen.getByRole('dialog')).toBe(dialog);
    expect(screen.queryByText('Studio Mac')).toBeNull();
  });

  it.each(each)('stays in a runtime note through $name', async ({ interrupt }) => {
    const app = renderApp('/app/nodes/studio');
    await app.user.click(await screen.findByRole('button', { name: 'Add note' }));
    const note = screen.getByRole('textbox');
    await app.user.type(note, 'Under the desk');

    await interrupt(app);
    expect(screen.queryByText('Studio Mac')).toBeNull();
    expect(screen.getByRole('textbox')).toBe(note);
    await app.user.type(note, ' in the studio');

    await recover(app);
    expect(await screen.findByRole('heading', { name: 'Studio Mac' })).toBeVisible();
    expect(screen.getByRole('textbox')).toBe(note);
    expect(note).toHaveValue('Under the desk in the studio');
  });
});
