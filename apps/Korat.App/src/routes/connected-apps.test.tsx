import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import {
  createMemoryHistory, createRouter, createRootRoute, createRoute, RouterProvider, Outlet,
} from '@tanstack/react-router';
import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { formatMessage, locales, setLanguage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import type { OAuthConsentDto } from '@/types/api';
import { ConnectedAppsPage } from './connected-apps';

const { listConsents, revokeConsent } = vi.hoisted(() => ({
  listConsents: vi.fn<() => Promise<OAuthConsentDto[]>>(),
  revokeConsent: vi.fn<(id: string) => Promise<void>>(),
}));

vi.mock('@/lib/api', () => ({
  api: {
    oauthConsents: { list: listConsents, revoke: revokeConsent },
    auth: { me: vi.fn() },
  },
  ApiError: class ApiError extends Error {},
}));

vi.mock('@/lib/toast', () => ({ toastReceipt: vi.fn() }));

const primary = {
  id: 'consent-live-team',
  clientId: 'desktop-integration-release-operations-internal-build-2026-team-live',
  clientDisplayName: 'Release Notes {space}',
  spaceId: 'workspace-release-operations-department-south-region-production-live',
  spaceName: 'Runbooks {name}',
  createdAt: '2026-07-11T12:00:00Z',
} satisfies OAuthConsentDto;

const lookalike = {
  ...primary,
  id: 'consent-qa-team',
  clientId: 'desktop-integration-release-operations-internal-build-2026-team-stage',
  spaceId: 'workspace-release-operations-department-south-region-production-stage',
  createdAt: '2026-07-15T12:00:00Z',
} satisfies OAuthConsentDto;

const dateLabel = (consent: OAuthConsentDto, locale = 'en') =>
  consent.createdAt ? new Date(consent.createdAt).toLocaleString(locale) : '—';
const rowAction = { name: /^revoke/i };
const confirmAction = { name: /^revoke access$/i };

function renderPage() {
  const rootRoute = createRootRoute({ component: () => <Outlet /> });
  const route = createRoute({
    getParentRoute: () => rootRoute,
    path: '/connected-apps',
    component: ConnectedAppsPage,
  });
  const router = createRouter({
    routeTree: rootRoute.addChildren([route]),
    history: createMemoryHistory({ initialEntries: ['/connected-apps'] }),
  });
  const queryClient = new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: 0 },
      mutations: { retry: false },
    },
  });
  render(
    <QueryClientProvider client={queryClient}>
      <RouterProvider router={router} />
    </QueryClientProvider>,
  );
  return { user: userEvent.setup(), queryClient, router };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>(done => { resolve = done; });
  return { promise, resolve };
}

async function refresh(queryClient: QueryClient, consents: OAuthConsentDto[]) {
  listConsents.mockResolvedValue(consents);
  await act(async () => { await queryClient.refetchQueries(); });
}

describe('Connected apps', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    setLanguage('en');
    onlineManager.setOnline(true);
    listConsents.mockResolvedValue([primary]);
    revokeConsent.mockResolvedValue(undefined);
  });

  afterEach(() => {
    cleanup();
    setLanguage('auto');
    onlineManager.setOnline(true);
  });

  it('explains the saved consent and how to reconnect from the app without changing access', async () => {
    const { user } = renderPage();

    expect(await screen.findByText(primary.clientDisplayName)).toBeVisible();
    expect(screen.getByRole('list', { name: 'Connected apps' })).toContainElement(screen.getByText(primary.spaceName));
    expect(screen.getByText(primary.spaceName)).toBeVisible();
    expect(screen.getByText(dateLabel(primary))).toBeVisible();
    expect(screen.getByText(/consent created/i)).toBeVisible();
    expect(screen.getByText(/connection status.*in the app/i)).toBeVisible();
    await user.click(screen.getByText(/reconnect from the app/i));
    expect(screen.getByText(/same account and space/i)).toBeVisible();
    expect(screen.getByText(/without revoking|does not require revoking|do not need to revoke/i)).toBeVisible();
    expect(screen.getByText(/creation date may stay the same/i)).toBeVisible();
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('shows an empty list without presenting a revoke action', async () => {
    listConsents.mockResolvedValue([]);
    renderPage();

    expect(await screen.findByText(/no connected apps/i)).toBeVisible();
    expect(screen.queryByRole('searchbox')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', rowAction)).not.toBeInTheDocument();
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it.each(locales)('filters the saved list and clears by keyboard in %s without requests', async (locale) => {
    setLanguage(locale);
    const t = accessMessages[locale];
    const matching = { ...primary, clientDisplayName: 'Re\u0301sumé   Desktop', spaceName: 'Atlas   Operations' };
    const sameApp = { ...lookalike, clientDisplayName: matching.clientDisplayName, spaceName: 'Pilot' };
    const sameSpace = {
      ...matching, id: 'consent-only-ci', clientDisplayName: 'Build Agent', clientId: 'ci-agent',
    };
    listConsents.mockResolvedValue([sameApp, matching, sameSpace]);
    const { user, router } = renderPage();

    const search = await screen.findByRole('searchbox', { name: t.searchApps });
    expect(screen.getByText(t.savedConsents)).toBeVisible();
    expect(screen.getByText(t.reconnectTitle)).toBeVisible();
    const initialRows = screen.getAllByRole('listitem');
    expect(within(initialRows[0]).getByText(sameApp.clientId)).toBeVisible();
    expect(within(initialRows[1]).getByText(matching.clientId)).toBeVisible();
    expect(within(initialRows[1]).getByText(dateLabel(matching, locale))).toBeVisible();
    expect(within(initialRows[2]).getByText(sameSpace.clientId)).toBeVisible();
    const storage = { ...window.localStorage };

    await user.type(search, '  RÉSUMÉ   desktop  ATLAS ');
    expect(search).toHaveValue('  RÉSUMÉ   desktop  ATLAS ');
    expect(screen.getAllByRole('listitem')).toHaveLength(1);
    expect(screen.getByText(matching.clientId)).toBeVisible();
    expect(screen.getByRole('status')).toHaveTextContent(formatMessage(t.appSearchResults, { count: 1, total: 3 }));
    expect(router.state.location.href).toBe('/connected-apps');
    expect({ ...window.localStorage }).toEqual(storage);

    await user.clear(search);
    await user.type(search, `${sameSpace.clientId} ${sameSpace.spaceId}`);
    expect(screen.getAllByRole('listitem')).toHaveLength(1);
    expect(screen.getByText(sameSpace.clientId)).toBeVisible();

    for (const term of [sameSpace.id, dateLabel(matching, locale)]) {
      await user.clear(search);
      await user.type(search, term);
      expect(screen.queryByRole('listitem')).not.toBeInTheDocument();
      expect(screen.getByText(t.noAppMatches)).toBeVisible();
      expect(screen.queryByText(t.noApps)).not.toBeInTheDocument();
      expect(screen.getByText(t.reconnectTitle)).toBeVisible();
    }

    await user.tab();
    const clear = screen.getByRole('button', { name: t.clearAppSearch });
    expect(clear).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(search).toHaveValue('');
    expect(search).toHaveFocus();
    const restored = screen.getAllByRole('listitem');
    expect(within(restored[0]).getByText(sameApp.clientId)).toBeVisible();
    expect(within(restored[1]).getByText(matching.clientId)).toBeVisible();
    expect(within(restored[2]).getByText(sameSpace.clientId)).toBeVisible();
    expect(router.state.location.href).toBe('/connected-apps');
    expect({ ...window.localStorage }).toEqual(storage);
    expect(listConsents.mock.calls).toEqual([[]]);
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('matches Unicode casing and canonical accents while treating punctuation literally', async () => {
    const matching = { ...primary, clientDisplayName: '[ΟΣ] Cafe\u0301+ Straße' };
    const other = { ...lookalike, clientDisplayName: '[ΟΣ] Cafés' };
    listConsents.mockResolvedValue([matching, other]);
    const { user } = renderPage();

    const search = await screen.findByRole('searchbox');
    await user.type(search, 'σ] CAFÉ+');
    expect(screen.getAllByRole('listitem')).toHaveLength(1);
    expect(screen.getByText(matching.clientId)).toBeVisible();

    await user.clear(search);
    await user.type(search, 'STRAẞE');
    expect(screen.getByText(matching.clientId)).toBeVisible();

    await user.clear(search);
    await user.type(search, '.');
    expect(screen.queryByRole('listitem')).not.toBeInTheDocument();
    expect(screen.getByText(accessMessages.en.noAppMatches)).toBeVisible();
  });

  it('finds both registrations with copied direction marks and reviews only the chosen IDs', async () => {
    const first = { ...primary, clientDisplayName: 'Atlas', spaceName: 'Payments' };
    const second = { ...lookalike, clientDisplayName: 'At\u200Elas', spaceName: 'Pay\u200Fments' };
    const other = { ...first, id: 'unrelated', spaceName: 'Dispatch', spaceId: 'dispatch' };
    listConsents.mockResolvedValue([first, other, second]);
    const { user } = renderPage();

    const search = await screen.findByRole('searchbox');
    await user.type(search, 'atlas payments');
    expect(screen.getAllByRole('listitem')).toHaveLength(2);
    await user.clear(search);
    await user.paste('\u2068Atlas\u2069 \u061CPayments');
    expect(screen.getAllByRole('listitem')).toHaveLength(2);
    expect(listConsents.mock.calls).toEqual([[]]);

    await user.type(search, ' ' + second.clientId);
    const row = screen.getByRole('listitem');
    expect(within(row).getByText(second.clientId)).toBeVisible();
    await user.click(within(row).getByRole('button', rowAction));
    const dialog = within(await screen.findByRole('dialog'));
    for (const label of [second.clientDisplayName, second.clientId, second.spaceName, second.spaceId]) {
      expect(dialog.getByText(label)).toBeVisible();
    }
    await user.keyboard('{Escape}');
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it.each([
    // A direction mark between accents must not prevent canonical reordering before uppercasing.
    { query: 'ᾴ', match: 'α\u0345\u200E\u0301', other: 'ΑΊ' },
    { query: '👩💻', match: '👩💻', other: '👩\u200D💻' },
    { query: 'نیم', match: 'نیم', other: 'نی\u200Cم' },
  ])('matches pasted $query while preserving meaningful joiners and accents', async ({ query, match, other }) => {
    listConsents.mockResolvedValue([
      { ...primary, clientDisplayName: match }, { ...lookalike, clientDisplayName: other },
    ]);
    const { user } = renderPage();
    await user.click(await screen.findByRole('searchbox'));
    await user.paste(query);
    expect(within(screen.getByRole('listitem')).getByText(primary.clientId)).toBeVisible();
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('reviews only the consent selected in the filtered list and never retargets it after a refresh', async () => {
    const replacement = { ...primary, id: 'consent-replacement' };
    listConsents.mockResolvedValue([lookalike, primary]);
    const { user, queryClient } = renderPage();

    const search = await screen.findByRole('searchbox');
    await user.type(search, `${primary.clientId} Runbooks`);
    const action = screen.getByRole('button', rowAction);
    await user.click(action);
    const dialog = await screen.findByRole('dialog');
    expect(dialog).toHaveTextContent(primary.clientId);
    expect(dialog).toHaveTextContent(primary.spaceId);
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
      expect(action).toHaveFocus();
    });
    expect(revokeConsent).not.toHaveBeenCalled();

    await user.click(action);
    await screen.findByRole('dialog');
    await refresh(queryClient, [replacement, lookalike]);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(search).toHaveValue(`${primary.clientId} Runbooks`);
    expect(revokeConsent).not.toHaveBeenCalled();

    await user.click(screen.getByRole('button', rowAction));
    const confirmation = within(await screen.findByRole('dialog')).getByRole('button', confirmAction);
    await waitFor(() => expect(confirmation).toBeEnabled());
    await user.click(confirmation);
    await waitFor(() => expect(revokeConsent.mock.calls).toEqual([[replacement.id]]));
  });

  it.each([
    { suffix: '00000002', ambiguous: false },
    { suffix: '00000001', ambiguous: true },
  ])('protects visually identical labels when filtered (ambiguous: $ambiguous)', async ({ suffix, ambiguous }) => {
    const first = { ...primary, id: 'consent-first-00000001', clientDisplayName: ' Atlas  ' };
    const second = { ...first, id: `consent-second-${suffix}`, clientDisplayName: 'Atlas' };
    listConsents.mockResolvedValue([first, lookalike, second]);
    const { user } = renderPage();

    function expectProtectedActions(firstAction: HTMLElement, secondAction: HTMLElement) {
      if (ambiguous) {
        expect(firstAction).toBeDisabled();
        expect(secondAction).toBeDisabled();
      } else {
        expect(firstAction).toBeEnabled();
        expect(secondAction).toBeEnabled();
        expect(firstAction).toHaveAccessibleDescription(/…00000001/);
        expect(secondAction).toHaveAccessibleDescription(/…00000002/);
      }
    }

    const [firstAction, otherAction, secondAction] = await screen.findAllByRole('button', rowAction);
    expectProtectedActions(firstAction, secondAction);
    expect(otherAction).toBeEnabled();

    const search = screen.getByRole('searchbox');
    await user.type(search, 'atlas');
    expect(screen.getAllByRole('listitem')).toHaveLength(2);
    const [filteredFirst, filteredSecond] = screen.getAllByRole('button', rowAction);
    expectProtectedActions(filteredFirst, filteredSecond);
    if (!ambiguous) {
      await user.clear(search);
      await user.type(search, '00000002');
      expect(screen.queryByRole('listitem')).not.toBeInTheDocument();
      expect(screen.getByText(accessMessages.en.noAppMatches)).toBeVisible();
    }
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('closes review when copied names look alike and their references match', async () => {
    const original = { ...primary, clientDisplayName: 'Atlas', id: 'first-12345678' };
    const copied = { ...original, clientDisplayName: 'A\u00adt\u200bl\u2060a\ufeffs', id: 'second-12345678' };
    listConsents.mockResolvedValue([original]);
    const { user, queryClient } = renderPage();
    await user.type(await screen.findByRole('searchbox'), 'atlas');
    await user.click(screen.getByRole('button', rowAction));
    await screen.findByRole('dialog');

    await refresh(queryClient, [original, copied]);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    const results = screen.getAllByRole('button', rowAction);
    expect(results).toHaveLength(2);
    for (const action of results) expect(action).toBeDisabled();
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('shows the load failure and retries the read without revoking anything', async () => {
    listConsents.mockRejectedValueOnce(new Error('synthetic list failure'));
    const { user } = renderPage();

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent(/could not load connected apps/i);
    expect(screen.queryByRole('button', rowAction)).not.toBeInTheDocument();
    await user.click(within(alert).getByRole('button', { name: 'Retry' }));
    expect(await screen.findByRole('button', rowAction)).toBeVisible();
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('shows offline with no revocation and loads the saved list when online again', async () => {
    onlineManager.setOnline(false);
    renderPage();

    expect(await screen.findByRole('alert')).toHaveTextContent(/offline/i);
    expect(screen.queryByRole('button', rowAction)).not.toBeInTheDocument();
    expect(listConsents).not.toHaveBeenCalled();

    act(() => onlineManager.setOnline(true));
    expect(await screen.findByRole('button', rowAction)).toBeVisible();
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('shows public identifiers for same-name apps and Spaces, and cancels without writing', async () => {
    listConsents.mockResolvedValue([lookalike, primary]);
    const { user } = renderPage();

    const action = await screen.findByRole('button', {
      name: name => name.includes(primary.clientId) && name.includes(primary.spaceId),
    });
    expect(action).toHaveAccessibleName(/Release Notes \{space\}/);
    expect(action).toHaveAccessibleName(/Runbooks \{name\}/);
    expect(screen.getByRole('button', {
      name: name => name.includes(lookalike.clientId) && name.includes(lookalike.spaceId),
    })).toBeVisible();
    expect(screen.getByText(primary.clientId)).toBeVisible();
    expect(screen.getByText(primary.spaceId)).toBeVisible();
    expect(screen.getByText(lookalike.clientId)).toBeVisible();
    expect(screen.getByText(lookalike.spaceId)).toBeVisible();

    await user.click(action);
    const dialog = await screen.findByRole('dialog', { name: 'Revoke access?' });
    expect(dialog).toHaveTextContent(primary.clientDisplayName);
    expect(dialog).toHaveTextContent(primary.spaceName);
    expect(dialog).toHaveTextContent(primary.clientId);
    expect(dialog).toHaveTextContent(primary.spaceId);
    expect(dialog).toHaveTextContent(dateLabel(primary));
    expect(dialog).not.toHaveTextContent(lookalike.clientId);
    expect(dialog).not.toHaveTextContent(lookalike.spaceId);
    expect(dialog).not.toHaveTextContent(dateLabel(lookalike));
    expect(dialog).toHaveAccessibleDescription(/revokes the selected consent.*other sessions.*may also close.*other consents remain/i);
    expect(revokeConsent).not.toHaveBeenCalled();

    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('uses the public identifiers when app and Space names are missing', async () => {
    const unnamed = { ...primary, clientDisplayName: null, spaceName: '' };
    listConsents.mockResolvedValue([unnamed]);
    const { user } = renderPage();

    expect(await screen.findByText(unnamed.clientId)).toBeVisible();
    expect(screen.getByText(unnamed.spaceId)).toBeVisible();
    await user.click(screen.getByRole('button', rowAction));
    const dialog = await screen.findByRole('dialog');
    expect(dialog).toHaveTextContent(unnamed.clientId);
    expect(dialog).toHaveTextContent(unnamed.spaceId);
    expect(dialog).toHaveTextContent(dateLabel(unnamed));
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('shows a missing app and date without inventing a date or promising that sessions end', async () => {
    const missing = { ...primary, clientDisplayName: null, clientId: null, createdAt: null };
    listConsents.mockResolvedValue([missing]);
    const { user } = renderPage();
    expect(await screen.findByText('Unknown application')).toBeVisible();
    expect(screen.getByText('—')).toBeVisible();
    await user.click(screen.getByRole('button', rowAction));
    const dialog = await screen.findByRole('dialog');
    expect(dialog).toHaveAccessibleDescription(/unknown application.*consent created.*—.*may also close/i);
    expect(document.body).not.toHaveTextContent(missing.id);
    expect(document.body).not.toHaveTextContent('1970');
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('keeps the selected consent through language and list order changes and writes exactly once on confirmation', async () => {
    listConsents.mockResolvedValue([primary, lookalike]);
    const pending = deferred<void>();
    revokeConsent.mockReturnValue(pending.promise);
    const { user, queryClient } = renderPage();

    const action = await screen.findByRole('button', {
      name: name => name.includes(primary.clientId) && name.includes(primary.spaceId),
    });
    await user.click(action);
    const dialog = await screen.findByRole('dialog', { name: 'Revoke access?' });
    expect(dialog).toHaveTextContent(dateLabel(primary, 'en'));

    await refresh(queryClient, [{ ...lookalike }, { ...primary }]);
    expect(screen.getByRole('dialog', { name: 'Revoke access?' })).toHaveTextContent(primary.clientId);

    act(() => setLanguage('ru'));
    const russian = screen.getByRole('dialog', { name: 'Отозвать доступ?' });
    expect(russian).toHaveTextContent(dateLabel(primary, 'ru'));
    expect(russian).toHaveTextContent(primary.spaceName);
    expect(russian).toHaveAccessibleDescription(/могут завершиться и другие сеансы.*остальные согласия сохранятся/i);
    expect(within(russian).getByRole('button', { name: 'Отмена' })).toBeVisible();

    act(() => setLanguage('es'));
    const spanish = screen.getByRole('dialog', { name: '¿Revocar el acceso?' });
    expect(spanish).toHaveTextContent(dateLabel(primary, 'es'));
    expect(spanish).toHaveTextContent(primary.clientDisplayName);
    expect(spanish).toHaveTextContent(primary.spaceId);
    expect(spanish).toHaveAccessibleDescription(/pueden cerrarse otras sesiones.*demás consentimientos seguirán vigentes/i);
    expect(within(spanish).getByRole('button', { name: 'Cancelar' })).toBeVisible();
    expect(revokeConsent).not.toHaveBeenCalled();

    const confirm = within(spanish).getByRole('button', { name: 'Revocar acceso' });
    await user.click(confirm);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    const otherAction = await screen.findByRole('button', {
      name: name => name.includes(lookalike.clientId) && name.includes(lookalike.spaceId),
    });
    expect(otherAction).toBeDisabled();
    await user.click(otherAction);
    expect(revokeConsent.mock.calls).toEqual([[primary.id]]);

    listConsents.mockResolvedValue([lookalike]);
    await act(async () => { pending.resolve(); });
    await waitFor(() => expect(otherAction).toBeEnabled());
    expect(revokeConsent.mock.calls).toEqual([[primary.id]]);
  });

  it.each([
    { change: 'disappears while another consent remains', next: [lookalike] },
    { change: 'is replaced by a consent with the same displayed details', next: [{ ...primary, id: 'consent-replacement' }] },
    { change: 'changes its application identifier', next: [{ ...primary, clientId: lookalike.clientId }] },
    { change: 'changes its Space identifier', next: [{ ...primary, spaceId: lookalike.spaceId }] },
    { change: 'changes its creation date', next: [{ ...primary, createdAt: lookalike.createdAt }] },
    { change: 'is renamed in the application list', next: [{ ...primary, clientDisplayName: 'Renamed app' }] },
    { change: 'belongs to a renamed Space', next: [{ ...primary, spaceName: 'Renamed Space' }] },
  ])('discards confirmation when the selected consent $change', async ({ next }) => {
    const { user, queryClient } = renderPage();

    await user.click(await screen.findByRole('button', rowAction));
    expect(await screen.findByRole('dialog')).toBeVisible();
    await refresh(queryClient, next);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

    await refresh(queryClient, [primary, lookalike]);
    await waitFor(() => expect(screen.getAllByRole('button', rowAction)).toHaveLength(2));
    expect(screen.queryByRole('button', confirmAction)).not.toBeInTheDocument();
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('does not restore a former confirmation after recovering from offline', async () => {
    const { user } = renderPage();

    await user.click(await screen.findByRole('button', rowAction));
    expect(await screen.findByRole('dialog')).toBeVisible();

    act(() => onlineManager.setOnline(false));
    expect(await screen.findByRole('alert')).toHaveTextContent(/offline/i);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();

    act(() => onlineManager.setOnline(true));
    expect(await screen.findByRole('button', rowAction)).toBeVisible();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('waits for an already running poll and keeps confirmation closed on a failed read', async () => {
    const { user, queryClient } = renderPage();
    const action = await screen.findByRole('button', rowAction);
    let rejectPoll!: (error: Error) => void;
    const poll = new Promise<OAuthConsentDto[]>((_, reject) => { rejectPoll = reject; });
    listConsents.mockReturnValueOnce(poll);
    let reading: Promise<void>;
    act(() => { reading = queryClient.refetchQueries(); });
    await waitFor(() => expect(queryClient.isFetching()).toBe(1));
    const reads = listConsents.mock.calls.length;
    await user.click(action);
    const dialog = await screen.findByRole('dialog');
    const confirm = within(dialog).getByRole('button', confirmAction);
    expect(confirm).toBeDisabled();
    expect(listConsents.mock.calls).toHaveLength(reads);
    await user.click(confirm);
    await act(async () => {
      rejectPoll(new Error('synthetic poll failure'));
      await reading;
    });
    expect(await screen.findByRole('alert')).toHaveTextContent(/could not load connected apps/i);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Retry' }));
    expect(await screen.findByRole('button', rowAction)).toBeEnabled();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('blocks confirmation during a refresh that could replace the selected consent', async () => {
    const { user, queryClient } = renderPage();

    await user.click(await screen.findByRole('button', rowAction));
    const dialog = await screen.findByRole('dialog');
    const confirm = within(dialog).getByRole('button', confirmAction);
    const pending = deferred<OAuthConsentDto[]>();
    listConsents.mockReturnValueOnce(pending.promise);
    let refetch: Promise<void> | undefined;
    act(() => { refetch = queryClient.refetchQueries(); });
    await waitFor(() => expect(confirm).toBeDisabled());
    await user.click(confirm);
    expect(revokeConsent).not.toHaveBeenCalled();

    await act(async () => {
      pending.resolve([lookalike]);
      await refetch;
    });
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('reads again on opening review and cancels if the earlier list became stale between polls', async () => {
    const { user } = renderPage();
    const action = await screen.findByRole('button', rowAction);
    const fresh = deferred<OAuthConsentDto[]>();
    listConsents.mockReturnValueOnce(fresh.promise);
    await user.click(action);
    const dialog = await screen.findByRole('dialog');
    const confirm = within(dialog).getByRole('button', confirmAction);
    await waitFor(() => expect(confirm).toBeDisabled());
    await user.click(confirm);
    await act(async () => fresh.resolve([{ ...primary, spaceName: 'New name' }]));
    expect(await screen.findByText('New name')).toBeVisible();
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('distinguishes consents created in the same displayed second and keeps the selected ID after sorting', async () => {
    const first = { ...primary, id: 'consent-00000001' };
    const second = { ...primary, id: 'consent-00000002', createdAt: '2026-07-11T12:00:00.111Z' };
    listConsents.mockResolvedValue([first, second]);
    const { user, queryClient } = renderPage();
    const buttons = await screen.findAllByRole('button', rowAction);
    expect(buttons[0]).toHaveAccessibleDescription(/Consent reference.*…00000001/i);
    expect(buttons[1]).toHaveAccessibleDescription(/Consent reference.*…00000002/i);
    await user.click(buttons[1]);
    const dialog = await screen.findByRole('dialog');
    expect(dialog).toHaveAccessibleDescription(/Consent reference.*…00000002/i);
    expect(dialog).not.toHaveTextContent('…00000001');
    expect(document.body).not.toHaveTextContent(second.id);
    await refresh(queryClient, [second, first]);
    expect(revokeConsent).not.toHaveBeenCalled();
    await user.click(within(dialog).getByRole('button', confirmAction));
    await waitFor(() => expect(revokeConsent.mock.calls).toEqual([[second.id]]));
  });

  it('closes confirmation and blocks only the indistinguishable consents if a duplicate arrives', async () => {
    const selected = { ...primary, clientId: null, id: 'consent-a-12345678' };
    const duplicate = { ...selected, id: 'consent-b-12345678' };
    listConsents.mockResolvedValue([selected]);
    const { user, queryClient } = renderPage();
    await user.click(await screen.findByRole('button', rowAction));
    expect(await screen.findByRole('dialog')).toBeVisible();

    await refresh(queryClient, [selected, duplicate, lookalike]);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());

    const duplicateActions = screen.getAllByRole('button', { name: name => name.includes(selected.spaceId) });
    expect(duplicateActions).toHaveLength(2);
    for (const action of duplicateActions) {
      expect(action).toBeDisabled();
    }
    expect(screen.getByRole('button', { name: name => name.includes(lookalike.clientId) })).toBeEnabled();
    expect(screen.queryByText(selected.id)).not.toBeInTheDocument();
    expect(screen.queryByText(duplicate.id)).not.toBeInTheDocument();
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('requires a fresh selection when a new match adds or removes a visible reference', async () => {
    const other = { ...primary, id: 'consent-99999999' };
    const { user, queryClient } = renderPage();
    await user.click(await screen.findByRole('button', rowAction));
    expect(await screen.findByRole('dialog')).toBeVisible();
    await refresh(queryClient, [primary, other]);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    const [action] = screen.getAllByRole('button', rowAction);
    expect(action).toBeEnabled();
    await user.click(action);
    expect(await screen.findByRole('dialog')).toHaveTextContent('…ive-team');
    await refresh(queryClient, [primary]);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(revokeConsent).not.toHaveBeenCalled();
  });

  it('identifies an already selected consent if a lookalike appears while the dialog is open', async () => {
    const { user, queryClient } = renderPage();

    await user.click(await screen.findByRole('button', rowAction));
    expect(await screen.findByRole('dialog')).toBeVisible();
    await refresh(queryClient, [lookalike, primary]);

    await waitFor(() => {
      const dialog = screen.queryByRole('dialog');
      if (dialog) {
        expect(dialog).toHaveTextContent(primary.clientId);
        expect(dialog).toHaveTextContent(primary.spaceId);
        expect(dialog).not.toHaveTextContent(lookalike.clientId);
        expect(dialog).not.toHaveTextContent(lookalike.spaceId);
      } else {
        expect(screen.getAllByRole('button', rowAction)).toHaveLength(2);
      }
    });
    expect(revokeConsent).not.toHaveBeenCalled();
  });
});
