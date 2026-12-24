import type { ReactElement } from 'react';
import { describe, expect, it } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import {
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
  RouterProvider,
} from '@tanstack/react-router';
import { server } from '../setup';
import { withQueryClient } from '../test-utils';
import { AuthGate } from '@/components/layout/AuthGate';
import type { MeDto } from '@/types/api';

// ---------------------------------------------------------------------------
// Minimal router harness so AuthGate can call useNavigate / useRouterState.
// ---------------------------------------------------------------------------

function makeRouter(component: () => ReactElement, includeSignin = false) {
  const rootRoute = createRootRoute()
  const indexRoute = createRoute({
    getParentRoute: () => rootRoute,
    path: '/',
    component,
  })
  const children = includeSignin
    ? [
        indexRoute,
        createRoute({ getParentRoute: () => rootRoute, path: '/signin', component: () => <div>signin</div> }),
      ]
    : [indexRoute]
  return createRouter({
    routeTree: rootRoute.addChildren(children),
    history: createMemoryHistory({ initialEntries: ['/'] }),
  })
}

describe('AuthGate', () => {
  it('redirects to /signin when /api/space returns 401', async () => {
    server.use(http.get('/api/space', () => new HttpResponse('nope', { status: 401 })));
    const router = makeRouter(
      () => <AuthGate><div>protected</div></AuthGate>,
      true,
    )
    render(withQueryClient(<RouterProvider router={router} />))
    // After redirect, the signin stub should be visible.
    await waitFor(() => expect(screen.getByText('signin')).toBeInTheDocument())
    expect(screen.queryByText('protected')).not.toBeInTheDocument();
  });

  it('renders children when the Space and account profile match', async () => {
    const userId = '0d6dc4f94b20457b946f3dccd64cec80';
    server.use(
      http.get('/api/space', () => HttpResponse.json({
        id: { value: 'space-1' }, viewerId: userId, displayName: 'Test Space',
        nodes: [], mcpServers: [], pendingAccessRequests: [],
      })),
      http.get('/api/auth/me', () => HttpResponse.json<MeDto>({
        userId, displayName: 'Test User', primaryEmail: 'test@example.test',
        providers: [], pendingEmailChange: null,
      })),
    );
    const router = makeRouter(() => <AuthGate><div>protected</div></AuthGate>)
    render(withQueryClient(<RouterProvider router={router} />))
    await waitFor(() => expect(screen.getByText('protected')).toBeInTheDocument());
  });
});
