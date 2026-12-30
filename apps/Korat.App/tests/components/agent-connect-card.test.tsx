import { afterEach, describe, it, expect, vi } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { AgentConnectCard } from '@/components/domain/AgentConnectCard';

// ---------------------------------------------------------------------------
// Minimal router harness — AgentConnectCard uses <Link to="/servers/how_to_connect">
// ---------------------------------------------------------------------------

import { setLanguage } from '@/i18n';
import { serversMessages } from '@/i18n/servers';

const endpoint = location.origin + '/mcp';

afterEach(() => { act(() => setLanguage('auto')); });

function makeRouter() {
  const rootRoute = createRootRoute();
  const cardRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/',
    component: () => <AgentConnectCard endpoint={endpoint} />,
  });
  const connectRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/servers/how_to_connect',
    component: () => <div>connect modal</div>,
  });
  return createRouter({
    history: createMemoryHistory({ initialEntries: ['/'] }),
    routeTree: rootRoute.addChildren([cardRoute, connectRoute]),
  });
}

describe('AgentConnectCard', () => {
  it.each(['en', 'ru', 'es'] as const)('renders the title and copy action in %s', async locale => {
    setLanguage(locale);
    render(<RouterProvider router={makeRouter()} />);
    expect(await screen.findByText(serversMessages[locale].connectCardTitle)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: serversMessages[locale].copyEndpoint })).toBeInTheDocument();
  });

  it('renders the MCP endpoint', async () => {
    render(<RouterProvider router={makeRouter()} />);
    expect(await screen.findByText(endpoint)).toBeInTheDocument();
  });

  it('renders the Details link pointing to /servers/how_to_connect', async () => {
    render(<RouterProvider router={makeRouter()} />);
    const link = await screen.findByRole('link', { name: /details/i });
    expect(link).toBeInTheDocument();
    expect(link.getAttribute('href')).toBe('/servers/how_to_connect');
  });

  it('clicking the copy button calls navigator.clipboard.writeText with the endpoint', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.assign(navigator, { clipboard: { writeText } });

    render(<RouterProvider router={makeRouter()} />);
    const copyButton = await screen.findByRole('button', { name: /copy MCP endpoint/i });
    await userEvent.click(copyButton);

    expect(writeText).toHaveBeenCalledWith(endpoint);
  });
});
