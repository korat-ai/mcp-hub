import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { http, HttpResponse } from 'msw';
import { server } from '../../../tests/setup';
import { SignOutProvider, UserMenu } from '@/components/UserMenu';
import { createMemoryHistory, createRouter, createRootRoute, createRoute, RouterProvider, Outlet } from '@tanstack/react-router';
import { setLanguage } from '@/i18n';
import { ConsoleNavigation } from './MobileTabBar';
import { agentPlatformEnabled } from '@/lib/features';

let pendingCount = 0;
vi.mock('@/hooks/useSpace', () => ({
  useSpace: () => ({ data: { pendingAccessRequests: Array.from({ length: pendingCount }) } }),
}));

const routes = ['/', '/catalog', '/nodes', '/servers', '/servers/$serverId', '/grants', '/connected-apps', '/sessions', '/approve/$requestId', '/signin', '/inference', '/agents', '/channels', '/rooms'] as const;

function renderAt(initialPath: string, compact = true, includeDesktopMenu = false) {
  vi.stubGlobal('matchMedia', (media: string) => ({
    matches: media === '(max-width: 719px)' && compact,
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
  }));
  const rootRoute = createRootRoute({ component: () => (
    <SignOutProvider>
      {includeDesktopMenu && <UserMenu />}
      <ConsoleNavigation /><Outlet />
    </SignOutProvider>
  ) });
  const children = routes.map(path => createRoute({
    getParentRoute: () => rootRoute,
    path,
    component: () => <div data-testid="current-page" />,
  }));
  const history = createMemoryHistory({ initialEntries: [`/app${initialPath}`] });
  const router = createRouter({ routeTree: rootRoute.addChildren(children), basepath: '/app', history });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
  render(<QueryClientProvider client={client}><RouterProvider router={router} /></QueryClientProvider>);
  return { history, user: userEvent.setup() };
}

beforeEach(() => {
  setLanguage('en');
  pendingCount = 0;
});
afterEach(() => {
  cleanup();
  setLanguage('auto');
  vi.unstubAllGlobals();
});

const coreLabels = ['Overview', 'Servers', 'Catalog', 'Access', 'Activity', 'Runtimes'];
const optionalLabels = ['Inference', 'Agents', 'Channels', 'Rooms'];

function expectedLabels() {
  return agentPlatformEnabled ? [...coreLabels, ...optionalLabels] : coreLabels;
}

describe('ConsoleNavigation', () => {
  it('shows all enabled sections on desktop', async () => {
    renderAt('/', false);
    await screen.findByTestId('current-page');
    const nav = within(screen.getByRole('navigation', { name: 'Main' }));
    expect(nav.getAllByRole('link').map(link => link.textContent)).toEqual(expectedLabels());
    expect(nav.getByRole('link', { name: 'Overview' })).toHaveAttribute('aria-current', 'page');
    expect(nav.queryByRole('button')).toBeNull();
  });

  it('discloses all enabled sections and supports keyboard dismissal', async () => {
    const { user } = renderAt('/');
    await screen.findByTestId('current-page');
    const nav = within(screen.getByRole('navigation', { name: 'Mobile navigation' }));
    expect(nav.getAllByRole('link').map(link => link.textContent)).toEqual(coreLabels.slice(0, 2));
    const more = nav.getByRole('button', { name: 'More' });
    expect(more).toHaveAttribute('aria-expanded', 'false');
    more.focus();
    await user.keyboard('{Enter}');
    expect(more).toHaveAttribute('aria-expanded', 'true');
    expect(nav.getAllByRole('link').map(link => link.textContent)).toEqual(expectedLabels());
    await user.tab();
    expect(nav.getByRole('link', { name: 'Catalog' })).toHaveFocus();
    await user.keyboard('{Escape}');
    expect(more).toHaveAttribute('aria-expanded', 'false');
    expect(more).toHaveFocus();
    expect(nav.queryByRole('link', { name: 'Catalog' })).toBeNull();
  });

  it('retains pending count on Overview and indicates a hidden active section after navigation', async () => {
    pendingCount = 3;
    const { history, user } = renderAt('/servers');
    await screen.findByTestId('current-page');
    const nav = within(screen.getByRole('navigation', { name: 'Mobile navigation' }));
    const badge = nav.getByLabelText('3 pending access requests');
    expect(nav.getByRole('link', { name: /Overview/ })).toContainElement(badge);
    expect(nav.getByRole('link', { name: 'Servers' })).toHaveAttribute('aria-current', 'page');
    const more = nav.getByRole('button', { name: 'More' });
    await user.click(more);
    await user.click(nav.getByRole('link', { name: 'Catalog' }));
    expect(history.location.href).toBe('/app/catalog');
    expect(more).toHaveAttribute('aria-expanded', 'false');
    expect(more).toHaveAttribute('data-active', 'true');
    expect(more).toHaveAttribute('aria-current', 'location');
    expect(more).toHaveAccessibleName('More · Catalog');
    expect(more).toHaveFocus();
    await user.click(more);
    expect(nav.getByRole('link', { name: 'Catalog' })).toHaveAttribute('aria-current', 'page');
    expect(nav.getByRole('link', { name: 'Servers' })).not.toHaveAttribute('aria-current');
  });

  it.each(['/servers/server-1', '/connected-apps', '/approve/request-1'] as const)('marks the containing section active at %s', async path => {
    renderAt(path, false);
    await screen.findByTestId('current-page');
    const nav = within(screen.getByRole('navigation', { name: 'Main' }));
    const active = path.startsWith('/servers/') ? 'Servers' : path === '/connected-apps' ? 'Access' : 'Overview';
    const activeLinks = nav.getAllByRole('link').filter(link => link.hasAttribute('aria-current'));
    expect(activeLinks).toHaveLength(1);
    expect(activeLinks[0]).toHaveAttribute('aria-current', path === '/connected-apps' ? 'location' : 'page');
    expect(activeLinks[0]).toHaveTextContent(active);
    expect(activeLinks[0]).toHaveAttribute('data-active', 'true');
  });

  it('does not show a count for zero requests', async () => {
    renderAt('/');
    await screen.findByTestId('current-page');
    expect(screen.queryByLabelText(/pending access requests/i)).toBeNull();
  });

  it('uses the existing sign-out endpoint exactly once and shares its pending state with the desktop button', async () => {
    let release!: () => void;
    const responseReady = new Promise<void>(resolve => { release = resolve; });
    const handler = vi.fn(async () => {
      await responseReady;
      return new HttpResponse(null, { status: 204 });
    });
    server.use(http.post('/api/auth/signout', handler));
    const { history, user } = renderAt('/', true, true);
    await screen.findByTestId('current-page');
    const nav = within(screen.getByRole('navigation', { name: 'Mobile navigation' }));
    await user.click(nav.getByRole('button', { name: 'More' }));
    const signOut = nav.getByRole('button', { name: 'Sign out' });
    await user.click(signOut);
    await waitFor(() => expect(handler).toHaveBeenCalledOnce());
    const buttons = screen.getAllByRole('button', { name: 'Sign out' });
    expect(buttons).toHaveLength(2);
    expect(buttons.every(button => (button as HTMLButtonElement).disabled)).toBe(true);
    await user.click(buttons[0]);
    await user.click(signOut);
    release();
    await waitFor(() => expect(history.location.href).toBe('/app/signin'));
    expect(handler).toHaveBeenCalledOnce();
  });

  it('caps the displayed count without dropping the accessible pending total', async () => {
    pendingCount = 200;
    renderAt('/');
    await screen.findByTestId('current-page');
    expect(screen.getByLabelText('200 pending access requests')).toHaveTextContent('99+');
  });

  it.each([
    { locale: 'ru', nav: 'Мобильная навигация', more: 'Ещё · Журнал', activity: 'Журнал' },
    { locale: 'es', nav: 'Navegación móvil', more: 'Más · Actividad', activity: 'Actividad' },
  ] as const)('localizes overflow navigation in $locale', async ({ locale, nav, more, activity }) => {
    setLanguage(locale);
    const { user } = renderAt('/sessions');
    await screen.findByTestId('current-page');
    const region = within(screen.getByRole('navigation', { name: nav }));
    await user.click(region.getByRole('button', { name: more }));
    expect(region.getByRole('link', { name: activity })).toHaveAttribute('aria-current', 'page');
  });

  it.each([
    ['/SESSIONS/', 'Activity'], ['/Sessions', 'Activity'], ['/CATALOG', 'Catalog'],
    ['/GRANTS', 'Access'], ['/CONNECTED-APPS', 'Access'],
  ])('names the current group in More after following %s', async (path, section) => {
    renderAt(path);
    await screen.findByTestId('current-page');
    const nav = within(screen.getByRole('navigation', { name: 'Mobile navigation' }));
    expect(nav.getByRole('button', { name: 'More · ' + section })).toHaveAttribute('aria-current', 'location');
  });
});
