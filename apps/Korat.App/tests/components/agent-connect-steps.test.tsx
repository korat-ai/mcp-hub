import { describe, it, expect, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterProvider } from '@tanstack/react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ConnectAgentModal } from '@/routes/servers.how_to_connect';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

vi.mock('@/lib/toast', () => ({ toastReceipt: vi.fn() }));

function mount() {
  const client = new QueryClient();
  function space(id: string, populated = false) {
    client.setQueryData(queryKeys.space.all, {
      id: { value: id }, displayName: 'Project ' + id, mcpServers: populated ? [{ id: 'docs' }] : [],
      nodes: [], pendingAccessRequests: [],
    });
  }
  space('alpha');
  const root = createRootRoute();
  const routes = ['/servers/how_to_connect', '/servers', '/grants', '/connected-apps', '/'].map(path =>
    createRoute({ getParentRoute: () => root, path,
      component: path === '/servers/how_to_connect' ? ConnectAgentModal : () => <div>{path}</div> }));
  const router = createRouter({
    basepath: '/app',
    history: createMemoryHistory({ initialEntries: ['/app/servers/how_to_connect'] }),
    routeTree: root.addChildren(routes),
  });
  render(<QueryClientProvider client={client}><RouterProvider router={router} /></QueryClientProvider>);
  return space;
}

describe('Space connection wizard', () => {
  it('copies only the active Space config and refreshes it when the Space changes', async () => {
    const user = userEvent.setup();
    const space = mount();
    expect(await screen.findByText('Project alpha')).toBeInTheDocument();
    expect(screen.getByText(/no servers yet/)).toBeInTheDocument();
    expect(screen.getByText(/separate permission/)).toBeInTheDocument();
    await user.click(screen.getByText('Configure with TOML instead'));
    await user.click(screen.getByRole('button', { name: 'Copy TOML' }));
    expect(await navigator.clipboard.readText()).toBe(
      `[mcp_servers.korat_alpha]\nurl = "${location.origin}/mcp/alpha"`);
    space('beta-2', true);
    expect(await screen.findByText('Project beta-2')).toBeInTheDocument();
    expect(screen.queryByText(/no servers yet/)).not.toBeInTheDocument();
    expect(screen.queryByText(/alpha/)).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Copy TOML' }));
    expect(await navigator.clipboard.readText()).toBe(
      `[mcp_servers.korat_beta-2]\nurl = "${location.origin}/mcp/beta-2"`);
    await user.click(screen.getByRole('button', { name: 'Other MCP clients' }));
    await user.click(screen.getByRole('button', { name: 'Copy JSON' }));
    expect(JSON.parse(await navigator.clipboard.readText())).toEqual({
      mcpServers: { korat: { type: 'http', url: location.origin + '/mcp/beta-2' } },
    });
  });

  it('points to the actual request, app and grant routes, and reports denied clipboard access', async () => {
    const user = userEvent.setup();
    mount();
    const url = await screen.findByRole('button', { name: 'Copy URL' });
    expect(screen.getByRole('link', { name: 'Pending requests' })).toHaveAttribute('href', '/app/');
    expect(screen.getByRole('link', { name: /disconnect apps/ })).toHaveAttribute('href', '/app/connected-apps');
    expect(screen.getByRole('link', { name: /revoke permissions/ })).toHaveAttribute('href', '/app/grants');
    vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValueOnce(new Error('unavailable'));
    await user.click(url);
    expect(toastReceipt).toHaveBeenLastCalledWith('bad', 'Could not copy', 'URL');
  });
});
