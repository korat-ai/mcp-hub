import { render } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { routeTree } from '@/routeTree.gen';
import type { McpServerDto, SpaceDto } from '@/types/api';
import { server } from './setup';

/** Mounts the real route tree at a browser path, signed in as a synthetic owner. */
export function renderApp(path: string) {
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: 'test-owner', displayName: 'Test owner', email: 'owner@example.test', providers: [],
      pendingEmailChange: null,
    })),
    http.get('/api/version', () => HttpResponse.json({})),
    http.get('/downloads/v1/manifest.json', () => new HttpResponse(null, { status: 404 })),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const history = createMemoryHistory({ initialEntries: [path] });
  const router = createRouter({ routeTree, basepath: '/app', history });
  render(
    <ThemeProvider>
      <QueryClientProvider client={client}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
  return { client, history, user: userEvent.setup() };
}

export function httpServer(overrides: Partial<McpServerDto> = {}): McpServerDto {
  return {
    id: { value: 'notes' }, displayName: 'Synthetic notes', status: 'Published', transport: 'http_cloud',
    isAsserted: true, lastSeenAt: null, publisherNodeId: null, publisherNodeName: null,
    publisherNodeLastSeenAt: null, publisherNodeStatus: null, ...overrides,
  };
}

export function space(overrides: Partial<SpaceDto> = {}): SpaceDto {
  return {
    id: { value: 'demo-space' }, displayName: 'Test Space', nodes: [], mcpServers: [httpServer()],
    pendingAccessRequests: [], serverTime: new Date().toISOString(), presenceStaleSeconds: 90, ...overrides,
  };
}
