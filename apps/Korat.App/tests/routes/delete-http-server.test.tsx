import { act, screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it } from 'vitest';
import { setLanguage } from '@/i18n';
import { httpServer, renderApp, space } from '../render-app';
import { server } from '../setup';

afterEach(() => act(() => setLanguage('auto')));

describe('deleting an HTTP server', () => {
  it.each([
    ['Published', 'Disable'],
    ['Disabled', 'Enable'],
    ['NeedsReauth', 'Reconnect'],
  ] as const)('is offered next to the other action of a %s server and asks for confirmation', async (status, other) => {
    setLanguage('en');
    let servers = [httpServer({ status })];
    const deleted: string[] = [];
    server.use(
      http.get('/api/space', () => HttpResponse.json(space({ mcpServers: servers }))),
      http.delete('/api/mcp-servers/:id', ({ params }) => {
        deleted.push(String(params.id));
        servers = [];
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const { history, user } = renderApp('/app/servers/notes');
    expect(await screen.findByRole('button', { name: other })).toBeEnabled();
    await user.click(screen.getByRole('button', { name: 'Delete' }));

    const dialog = within(await screen.findByRole('dialog', { name: 'Delete "Synthetic notes"?' }));
    expect(deleted).toEqual([]);
    await user.click(dialog.getByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(history.location.pathname).toBe('/app/servers'));
    expect(deleted).toEqual(['notes']);
    expect(await screen.findByText('No MCP servers')).toBeVisible();
  });

  it('is not offered for a local server that is available', async () => {
    setLanguage('en');
    const now = new Date().toISOString();
    server.use(http.get('/api/space', () => HttpResponse.json(space({ mcpServers: [httpServer({
      transport: 'Stdio', publisherNodeId: { value: 'studio' }, publisherNodeName: 'Studio Mac',
      publisherNodeStatus: 'Online', publisherNodeLastSeenAt: now,
    })] }))));
    renderApp('/app/servers/notes');
    expect(await screen.findByRole('button', { name: 'Disable' })).toBeEnabled();
    expect(screen.queryByRole('button', { name: 'Delete' })).toBeNull();
  });
});
