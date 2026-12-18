import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, Outlet, RouterProvider } from '@tanstack/react-router';
import { setLanguage } from '@/i18n';
import { ApiError, api } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import type { MeDto, SpaceDto } from '@/types/api';
import { AppShell } from './AppShell';

const me: MeDto = {
  userId: 'account-1',
  displayName: 'Мария O’Connor',
  primaryEmail: 'maria@example.test',
  pendingEmailChange: null,
};

const space: SpaceDto = {
  id: { value: 'space-1' },
  displayName: 'Release Team',
  nodes: [],
  mcpServers: [],
  pendingAccessRequests: [],
};

function renderShell() {
  const rootRoute = createRootRoute({
    component: () => <AppShell><Outlet /></AppShell>,
  });
  const home = createRoute({
    getParentRoute: () => rootRoute,
    path: '/',
    component: () => <p>Console content</p>,
  });
  const router = createRouter({
    routeTree: rootRoute.addChildren([home]),
    history: createMemoryHistory({ initialEntries: ['/'] }),
  });
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  });
  render(
    <QueryClientProvider client={queryClient}>
      <RouterProvider router={router} />
    </QueryClientProvider>,
  );
  return { queryClient, user: userEvent.setup() };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>(done => { resolve = done; });
  return { promise, resolve };
}

function sidebar() {
  return within(screen.getByRole('complementary'));
}

describe('Space title in the app shell', () => {
  beforeEach(() => {
    setLanguage('en');
    vi.spyOn(api.auth, 'me').mockResolvedValue(me);
    vi.spyOn(api.space, 'get').mockResolvedValue(space);
    vi.spyOn(api.meta, 'version').mockResolvedValue({
      commit: 'dev', environment: 'test', region: null, machineId: null,
      imageRef: null, serverTimeUtc: '2026-12-01T12:00:00Z',
    });
  });

  afterEach(() => {
    cleanup();
    vi.restoreAllMocks();
    setLanguage('auto');
  });

  it.each([
    'default',
    'Default',
    'DEFAULT',
    'My space',
    "Мария O’Connor's space",
    'Operaciones العربية {name}',
    'ReleaseTeam'.repeat(20),
  ])('shows the stored name %s in English, Russian and Spanish', async (name) => {
    vi.mocked(api.space.get).mockResolvedValue({ ...space, displayName: name });
    const { user } = renderShell();
    await screen.findByText('Console content');
    expect(await sidebar().findByText(name)).toHaveTextContent(name);
    expect(sidebar().getByText('Space')).toBeVisible();

    const mobileHeader = screen.getByLabelText('Mobile top bar');
    const desktopPicker = screen.getAllByRole('combobox', { name: 'Language' })
      .find(picker => !mobileHeader.contains(picker))!;
    await user.selectOptions(desktopPicker, 'ru');
    expect(sidebar().getByText('Пространство')).toBeVisible();
    expect(sidebar().getByText(name).textContent).toBe(name);

    // The compact mobile header also uses the same live language preference.
    expect(mobileHeader).toHaveAttribute('aria-label', 'Верхняя панель');
    await user.selectOptions(within(mobileHeader).getByRole('combobox', { name: 'Язык' }), 'es');
    expect(sidebar().getByText('Espacio')).toBeVisible();
    const title = sidebar().getByText(name);
    expect(title.textContent).toBe(name);
    expect(title.tagName).toBe('BDI');
    expect(title).toHaveClass('wrap-anywhere');
  });

  it('keeps the stored name after the profile name is removed and the email changes', async () => {
    vi.mocked(api.space.get).mockResolvedValue({ ...space, displayName: 'default' });
    const { queryClient } = renderShell();
    expect(await screen.findByText('default')).toBeVisible();

    const changed = { ...me, displayName: null, primaryEmail: 'different@example.test' };
    vi.mocked(api.auth.me).mockResolvedValue(changed);
    await act(async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.auth.me() });
    });
    expect(queryClient.getQueryData(queryKeys.auth.me())).toEqual(changed);
    expect(sidebar().getByText('default')).toBeVisible();
    expect(sidebar().queryByText(/maria|different|Мария/i)).not.toBeInTheDocument();
  });

  it('does not show a guessed name while the Space is loading', async () => {
    const pending = deferred<SpaceDto>();
    vi.mocked(api.space.get).mockReturnValue(pending.promise);
    const { queryClient } = renderShell();
    await screen.findByText('Console content');
    await waitFor(() => expect(queryClient.getQueryState(queryKeys.auth.me())?.status).toBe('success'));
    expect(sidebar().queryByText('Space')).not.toBeInTheDocument();
    expect(sidebar().queryByText(/default|Мария|maria/i)).not.toBeInTheDocument();

    await act(async () => pending.resolve(space));
    expect(await sidebar().findByText(space.displayName)).toBeVisible();
  });

  it.each(['', '   '])('suppresses a blank stored name (%j)', async (displayName) => {
    vi.mocked(api.space.get).mockResolvedValue({ ...space, displayName });
    const { queryClient } = renderShell();
    await screen.findByText('Console content');
    await waitFor(() => expect(queryClient.getQueryState(queryKeys.space.all)?.status).toBe('success'));
    await waitFor(() => expect(queryClient.getQueryState(queryKeys.auth.me())?.status).toBe('success'));
    expect(sidebar().queryByText('Space')).not.toBeInTheDocument();
    expect(sidebar().queryByText(/default|Мария|maria/i)).not.toBeInTheDocument();
  });

  it('does not disclose the stored Space name to an unauthenticated visitor', async () => {
    vi.mocked(api.auth.me).mockRejectedValue(new ApiError(401, ''));
    const { queryClient } = renderShell();
    await screen.findByText('Console content');
    await waitFor(() => expect(queryClient.getQueryState(queryKeys.auth.me())?.status).toBe('error'));
    await waitFor(() => expect(queryClient.getQueryState(queryKeys.space.all)?.status).toBe('success'));
    expect(sidebar().queryByText(space.displayName)).not.toBeInTheDocument();
    expect(sidebar().queryByText('Space')).not.toBeInTheDocument();
  });
});
