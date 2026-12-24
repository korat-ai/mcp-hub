import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { beforeEach, describe, expect, it } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { routeTree } from '@/routeTree.gen';
import type { MeDto, ServiceRequestsDto } from '@/types/api';
import { server } from '../setup';

const serverName = 'openai-docs-smoke';
const agentName = 'Connected MCP client';
const agentClientId = 'mcp-client-1';
const mcpServerId = 'server-1';
const inboxAccountId = '0d6dc4f9-4b20-457b-946f-3dccd64cec80';
const ownerId = inboxAccountId.replaceAll('-', '');
const at = '2026-12-02T07:00:00Z';

// Keep the server's actual JSON names and ID shapes, not the UI DTO shapes.
const grant = {
  id: 'grant-1', agentClientId, agentName, mcpServerId, serverName,
  status: 'Active', approvedAt: at, revokedAt: null,
};
const session = {
  id: { value: 'session-1' }, agentClientId, agentName, mcpServerId, serverName,
  publisherNodeId: null, publisherNodeName: null, status: 'Active', effectiveStatus: 'Active',
  startedAt: at, endedAt: null, bytesClientToServer: 10, bytesServerToClient: 20, closeReason: null,
};

function renderRoute(path: string) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const router = createRouter({
    routeTree, basepath: '/app', history: createMemoryHistory({ initialEntries: [path] }),
  });
  render(
    <ThemeProvider>
      <QueryClientProvider client={queryClient}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
}

beforeEach(() => {
  server.use(
    http.get('/api/space', () => HttpResponse.json({
      id: { value: 'space-1' }, viewerId: ownerId, displayName: 'Test Space', nodes: [], pendingAccessRequests: [],
      mcpServers: [{
        id: { value: mcpServerId }, displayName: serverName, status: 'Published',
        publisherNodeId: null, publisherNodeName: null, publisherNodeStatus: null,
        publisherNodeLastSeenAt: null, lastSeenAt: null, isAsserted: true, transport: 'http_cloud',
      }],
    })),
    http.get('/api/auth/me', () => HttpResponse.json<MeDto>({
      userId: ownerId, displayName: 'Test User', primaryEmail: 'test@example.test',
      providers: [], pendingEmailChange: null,
    })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get('/api/grants', () => HttpResponse.json([grant])),
    http.get('/api/sessions', () => HttpResponse.json([session])),
  );
});

describe('owner console consumer ID wire contract', () => {
  it('shows a production-shaped grant through the consumer filter', async () => {
    server.use(http.get('/api/organization-sharing/service-requests', () => HttpResponse.json<ServiceRequestsDto>({
      accountId: inboxAccountId, sent: [], received: [],
    })));
    renderRoute('/app/grants?agent=mcp-client-1');
    const inbox = await screen.findByRole('region', { name: 'Service access requests' });
    expect(await within(inbox).findByText('There are no service requests currently available here.')).toBeVisible();
    expect(await screen.findByRole('link', { name: agentName }))
      .toHaveAttribute('href', '/app/grants?agent=mcp-client-1');
    expect(screen.getByRole('link', { name: serverName }))
      .toHaveAttribute('href', '/app/servers/server-1');
  });

  it('opens server details from the Sessions breadcrumb and renders both lists', async () => {
    const user = userEvent.setup();
    renderRoute('/app/sessions');
    const link = await screen.findByRole('link', { name: serverName });
    expect(link).toHaveAttribute('href', '/app/servers/server-1');
    expect(screen.getByText('cloud-terminated', { exact: true })).toBeVisible();
    await user.click(link);
    expect(await screen.findByRole('heading', { name: serverName })).toBeVisible();
    await waitFor(() => expect(screen.getAllByRole('link', { name: agentName })).toHaveLength(2));
  });

  it('preserves the consumer link on a pending access request', async () => {
    server.use(http.get('/api/access-requests/request-1', () => HttpResponse.json({
      id: 'request-1', status: 'Pending', agentClientId, agentNodeId: 'node-1',
      agentNodeName: agentName, mcpServerId, mcpServerName: serverName,
      publisherNodeId: null, publisherNodeName: null, requestedAt: at,
    })));
    renderRoute('/app/approve/request-1');
    expect(await screen.findByRole('link', { name: agentClientId }))
      .toHaveAttribute('href', '/app/grants?agent=mcp-client-1');
  });
});
