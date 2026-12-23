import { focusManager, onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { toast } from 'sonner';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { GrantDto, MeDto } from '@/types/api';
import { server } from '../setup';

const owner = '22000000-1111-4111-a111-111111111111';
const other = '33000000-1111-4111-a111-111111111111';
const first: GrantDto = {
  id: 'grant-a', consumerId: 'agent-a', mcpServerId: 'server-a',
  agentName: 'First synthetic app', serverName: 'First synthetic service',
  status: 'Active', approvedAt: '2026-06-01T00:00:00Z', revokedAt: null,
};
const second: GrantDto = {
  ...first, id: 'grant-b', consumerId: 'agent-b', mcpServerId: 'server-b',
  agentName: 'Second synthetic app', serverName: 'Second synthetic service',
};
const subject = `${first.agentName} → ${first.serverName}`;

function deferred() {
  let release!: () => void;
  const pending = new Promise<void>(resolve => { release = resolve; });
  return { pending, release };
}

function renderGrants(status: 204 | 409 | 401, legacy = false) {
  let account = owner;
  let revoked = false;
  const post = deferred();
  const calls: string[] = [];
  const profile = vi.fn((): Response | Promise<Response> => HttpResponse.json({
    userId: account, primaryEmail: 'fixture@example.test', displayName: null,
    providers: [], pendingEmailChange: null,
  }));
  const grantsRead = vi.fn(() => HttpResponse.json(account === owner ? [
    revoked ? { ...first, status: 'Revoked' } : first,
  ] : [second]));
  const spaceRead = vi.fn(() => HttpResponse.json({
    id: { value: `space-${account}` }, viewerId: legacy ? undefined : account,
    displayName: 'Synthetic Space', nodes: [], mcpServers: [], pendingAccessRequests: [],
  }));
  server.use(
    http.get('/api/auth/me', () => profile()),
    http.get('/api/space', () => spaceRead()),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get('/api/catalog', () => HttpResponse.json({ error: 'no_default_space' }, { status: 403 })),
    http.get('/api/organization-sharing/service-requests', () => HttpResponse.json({
      accountId: account, sent: [], received: [],
    })),
    http.get('/api/grants', () => grantsRead()),
    http.post('/api/grants/:id/revoke', async ({ params }) => {
      calls.push(String(params.id));
      await post.pending;
      if (status === 204) revoked = true;
      return new HttpResponse(null, { status });
    }),
  );
  const client = new QueryClient({ defaultOptions: {
    queries: { retry: false, staleTime: 4000, refetchOnWindowFocus: true },
  } });
  const router = createRouter({
    routeTree, history: createMemoryHistory({ initialEntries: ['/app/signin', '/app/grants'] }), basepath: '/app',
  });
  const user = userEvent.setup();
  const previousToasts = toast.getHistory().length;
  vi.stubGlobal('matchMedia', (media: string) => ({ matches: false, media, addEventListener: vi.fn(), removeEventListener: vi.fn() }));
  render(<QueryClientProvider client={client}>
    <ThemeProvider><RouterProvider router={router} /></ThemeProvider>
  </QueryClientProvider>, { reactStrictMode: true });
  function receipts() {
    return toast.getHistory().slice(previousToasts).filter(entry =>
      'title' in entry && typeof entry.title === 'string' && entry.title.includes(subject));
  }
  async function submit(keyboard = false) {
    const button = await screen.findByRole('button', { name: /Revoke access for First synthetic app/ });
    if (keyboard) {
      button.focus();
      await user.keyboard('{Enter}');
    } else {
      await user.click(button);
    }
    const confirm = within(await screen.findByRole('dialog')).getByRole('button', { name: 'Revoke' });
    if (keyboard) {
      confirm.focus();
      await user.keyboard('{Enter}');
    } else {
      await user.click(confirm);
    }
    await waitFor(() => expect(calls).toEqual([first.id]));
    const [mutation] = client.getMutationCache().getAll();
    expect(mutation.state.status).toBe('pending');
    return async () => {
      await act(async () => post.release());
      await waitFor(() => expect(mutation.state.status).toBe(status === 204 ? 'success' : 'error'));
      expect(calls).toEqual([first.id]);
    };
  }
  async function switchAccount() {
    account = other;
    await act(async () => { await client.refetchQueries({ queryKey: queryKeys.auth.me() }); });
    await act(async () => { await client.refetchQueries({ queryKey: queryKeys.space.all }); });
    await waitFor(() => expect(client.isFetching()).toBe(0));
    expect(client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(other);
  }
  return { client, router, user, post, profile, grantsRead, spaceRead, calls, submit, receipts, switchAccount,
    changeAccount: (id: string) => { account = id; } };
}

async function returnWhileSpacePending(fixture: ReturnType<typeof renderGrants>, refresh: ReturnType<typeof deferred>) {
  await fixture.user.keyboard('{Escape}');
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(screen.getByLabelText(/^Notifications/)).toBeInTheDocument();
  const readsBefore = fixture.profile.mock.calls.length;
  server.use(http.get('/api/space', async () => {
    await refresh.pending;
    return fixture.spaceRead();
  }));
  act(() => document.dispatchEvent(new Event('visibilitychange')));
  await waitFor(() => expect(fixture.profile.mock.calls.length).toBeGreaterThan(readsBefore));
  await waitFor(() => expect(fixture.client.getQueryState(queryKeys.auth.me())).toMatchObject({
    status: 'success', fetchStatus: 'idle', data: { userId: owner },
  }));
  expect(fixture.client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('fetching');
  await waitFor(() => expect(screen.queryByLabelText(/^Notifications/)).toBeNull());
}

beforeEach(() => act(() => setLanguage('en')));
afterEach(() => {
  toast.dismiss();
  act(() => focusManager.setFocused(undefined));
  onlineManager.setOnline(true);
  act(() => setLanguage('auto'));
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('Personal permission receipts on Access', () => {
  it.each([204, 409] as const)('delivers one localized receipt only after the returning owner has a ready Space (%s)', async status => {
    const fixture = renderGrants(status);
    const refresh = deferred();
    try {
      const finish = await fixture.submit(true);
      await returnWhileSpacePending(fixture, refresh);
      await finish();
      expect.soft(fixture.receipts()).toEqual([]);
      expect.soft(document.body.textContent).not.toContain(subject);
      expect(screen.queryByLabelText(/^Notifications/)).toBeNull();
      if (status === 204) {
        expect(await screen.findByText('Revoked')).toBeVisible();
        expect(screen.queryByRole('button', { name: /Revoke access for First synthetic app/ })).toBeNull();
      } else {
        expect(screen.getByRole('button', { name: /Revoke access for First synthetic app/ })).toBeEnabled();
      }

      // The result belongs to the authenticated area, even if Access unmounts.
      await act(() => fixture.router.navigate({ to: '/sessions' }));
      act(() => setLanguage('es'));
      await act(async () => refresh.release());
      await waitFor(() => expect(fixture.client.isFetching()).toBe(0));
      const message = accessMessages.es[status === 204 ? 'grantRevoked' : 'grantFailed'];
      await waitFor(() => expect(document.querySelector('[data-sonner-toast]')).toHaveTextContent(`${message} · ${subject}`));
      expect(fixture.receipts()).toHaveLength(1);
      expect(fixture.router.state.location.pathname).toBe('/sessions');
      expect(fixture.calls).toEqual([first.id]);
    } finally { refresh.release(); fixture.post.release(); }
  });

  it.each([204, 409] as const)('drops a deferred receipt if Space returns another owner (%s)', async status => {
    const fixture = renderGrants(status);
    const refresh = deferred();
    try {
      const finish = await fixture.submit(true);
      await returnWhileSpacePending(fixture, refresh);
      await finish();
      expect(fixture.receipts()).toEqual([]);
      fixture.changeAccount(other);
      await act(async () => refresh.release());
      await waitFor(() => expect(fixture.client.getQueryState(queryKeys.auth.me())).toMatchObject({
        status: 'success', fetchStatus: 'idle', data: { userId: other },
      }));
      expect(await screen.findByText(second.agentName!)).toBeVisible();
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
    } finally { refresh.release(); fixture.post.release(); }
  });

  it('drops a deferred receipt if the same owner returns to a different Space', async () => {
    const fixture = renderGrants(409);
    const refresh = deferred();
    try {
      const finish = await fixture.submit(true);
      await returnWhileSpacePending(fixture, refresh);
      await finish();
      expect(fixture.receipts()).toEqual([]);
      fixture.spaceRead.mockReturnValue(HttpResponse.json({
        id: { value: 'replacement-space' }, viewerId: owner,
        displayName: 'Replacement Space', nodes: [], mcpServers: [], pendingAccessRequests: [],
      }));
      await act(async () => refresh.release());
      await waitFor(() => expect(fixture.client.getQueryData(queryKeys.space.all)).toMatchObject({
        id: { value: 'replacement-space' }, viewerId: owner,
      }));
      await screen.findByLabelText(/^Notifications/);
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
    } finally { refresh.release(); fixture.post.release(); }
  });

  it.each([204, 409] as const)('drops a deferred receipt after an unsuccessful Space read and retry (%s)', async status => {
    const fixture = renderGrants(status);
    const refresh = deferred();
    try {
      const finish = await fixture.submit(true);
      await returnWhileSpacePending(fixture, refresh);
      await finish();
      expect(fixture.receipts()).toEqual([]);
      const read = fixture.spaceRead.getMockImplementation()!;
      fixture.spaceRead.mockReturnValue(new HttpResponse(null, { status: 403 }));
      await act(async () => refresh.release());
      await waitFor(() => expect(fixture.client.getQueryState(queryKeys.space.all)?.status).toBe('error'));
      expect(fixture.receipts()).toEqual([]);
      fixture.spaceRead.mockImplementation(read);
      await act(async () => { await fixture.client.refetchQueries({ queryKey: queryKeys.space.all }); });
      await screen.findByLabelText(/^Notifications/);
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
    } finally { refresh.release(); fixture.post.release(); }
  });

  it('drops a deferred receipt if a later profile check fails before Space returns', async () => {
    const fixture = renderGrants(409);
    const refresh = deferred();
    try {
      const finish = await fixture.submit(true);
      await returnWhileSpacePending(fixture, refresh);
      await finish();
      expect(fixture.receipts()).toEqual([]);
      fixture.profile.mockReturnValueOnce(new HttpResponse(null, { status: 403 }));
      await act(async () => { await fixture.client.refetchQueries({ queryKey: queryKeys.auth.me() }); });
      expect(fixture.client.getQueryState(queryKeys.auth.me())?.status).toBe('error');
      await act(async () => { await fixture.client.refetchQueries({ queryKey: queryKeys.auth.me() }); });
      await act(async () => refresh.release());
      await screen.findByLabelText(/^Notifications/);
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
    } finally { refresh.release(); fixture.post.release(); }
  });

  it('drops a deferred receipt if Space returns 401 and the owner signs in again', async () => {
    const fixture = renderGrants(409);
    const refresh = deferred();
    try {
      const finish = await fixture.submit(true);
      await returnWhileSpacePending(fixture, refresh);
      await finish();
      expect(fixture.receipts()).toEqual([]);
      fixture.spaceRead.mockReturnValueOnce(new HttpResponse(null, { status: 401 }));
      await act(async () => refresh.release());
      await waitFor(() => expect(document.querySelector('.signin-panel')).toBeVisible());
      expect(fixture.receipts()).toEqual([]);
      // A fresh sign-in reloads the workspace with the same account.
      await act(async () => fixture.client.clear());
      await act(async () => fixture.router.navigate({ to: '/grants' }));
      expect(await screen.findByText(first.agentName!)).toBeVisible();
      await screen.findByLabelText(/^Notifications/);
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
    } finally { refresh.release(); fixture.post.release(); }
  });

  it.each([204, 409] as const)('drops a deferred receipt on leaving and returning to the authenticated area (%s)', async status => {
    const fixture = renderGrants(status);
    const refresh = deferred();
    try {
      const finish = await fixture.submit(true);
      await returnWhileSpacePending(fixture, refresh);
      await finish();
      expect(fixture.receipts()).toEqual([]);
      await act(async () => { fixture.router.history.back(); });
      await waitFor(() => expect(document.querySelector('.signin-panel')).toBeVisible());
      await act(async () => refresh.release());
      await act(async () => { fixture.router.history.forward(); });
      await waitFor(() => expect(fixture.router.state.location.pathname).toBe('/grants'));
      await screen.findByLabelText(/^Notifications/);
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
    } finally { refresh.release(); fixture.post.release(); }
  });

  it.each([204, 409] as const)('delivers after a quick tab-return refresh completes in one batch (%s)', async status => {
    const fixture = renderGrants(status);
    try {
      const finish = await fixture.submit(true);
      await fixture.user.keyboard('{Escape}');
      const readsBefore = fixture.profile.mock.calls.length;
      await act(async () => {
        document.dispatchEvent(new Event('visibilitychange'));
        const cache = fixture.client.getQueryCache();
        await Promise.all([
          cache.find({ queryKey: queryKeys.auth.me() })?.promise,
          cache.find({ queryKey: queryKeys.space.all })?.promise,
        ]);
      });
      expect(fixture.profile.mock.calls.length).toBeGreaterThan(readsBefore);
      await screen.findByLabelText(/^Notifications/);
      await finish();
      await waitFor(() => expect(document.querySelector('[data-sonner-toast]')).toHaveTextContent(subject));
      expect(fixture.receipts()).toHaveLength(1);
    } finally { fixture.post.release(); }
  });

  it.each([204, 409] as const)('does not delay a same-owner receipt during ordinary background polling (%s)', async status => {
    const fixture = renderGrants(status);
    const refresh = deferred();
    try {
      const finish = await fixture.submit(true);
      await fixture.user.keyboard('{Escape}');
      server.use(http.get('/api/space', async () => {
        await refresh.pending;
        return fixture.spaceRead();
      }));
      act(() => { void fixture.client.refetchQueries({ queryKey: queryKeys.space.all }); });
      await waitFor(() => expect(fixture.client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('fetching'));
      expect(screen.getByLabelText(/^Notifications/)).toBeInTheDocument();
      await finish();
      expect(fixture.client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('fetching');
      await waitFor(() => expect(document.querySelector('[data-sonner-toast]')).toHaveTextContent(subject));
      expect(fixture.receipts()).toHaveLength(1);
      await act(async () => refresh.release());
      await waitFor(() => expect(fixture.client.isFetching()).toBe(0));
      expect(fixture.receipts()).toHaveLength(1);
    } finally { refresh.release(); fixture.post.release(); }
  });

  it.each([204, 409] as const)('shows the unchanged owner one localized receipt after %s', async status => {
    const fixture = renderGrants(status);
    try {
      const finish = await fixture.submit(true);
      const readsBefore = fixture.grantsRead.mock.calls.length;
      const spaceReadsBefore = fixture.spaceRead.mock.calls.length;
      act(() => setLanguage('es'));
      await finish();
      if (status === 204) {
        await waitFor(() => expect(fixture.grantsRead.mock.calls.length).toBeGreaterThan(readsBefore));
        await waitFor(() => expect(fixture.spaceRead.mock.calls.length).toBeGreaterThan(spaceReadsBefore));
        await waitFor(() => expect(screen.getByText('Revocado')).toBeVisible());
      }
      const message = accessMessages.es[status === 204 ? 'grantRevoked' : 'grantFailed'];
      expect(fixture.receipts()).toHaveLength(1);
      await waitFor(() => expect(document.querySelector('[data-sonner-toast]')).toHaveTextContent(`${message} · ${subject}`));
    } finally { fixture.post.release(); }
  });

  it.each([204, 409] as const)('withholds the previous owner receipt after switching accounts (%s)', async status => {
    const fixture = renderGrants(status);
    try {
      const finish = await fixture.submit();
      // Closing the dialog leaves the submitted write running. Navigate away
      // while it settles, then inspect the actual Access page for the new owner.
      await fixture.user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
      await act(() => fixture.router.navigate({ to: '/sessions' }));
      await fixture.switchAccount();
      await act(() => fixture.router.navigate({ to: '/grants' }));
      expect(await screen.findByText(second.agentName!)).toBeVisible();
      expect(screen.queryByText(first.agentName!)).toBeNull();
      const readsBefore = fixture.grantsRead.mock.calls.length;
      await finish();
      if (status === 204) await waitFor(() => expect(fixture.grantsRead.mock.calls.length).toBeGreaterThan(readsBefore));
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
      expect(screen.getByText(second.agentName!)).toBeVisible();
      expect(fixture.calls).toEqual([first.id]);
    } finally { fixture.post.release(); }
  });

  it.each([204, 409] as const)('withholds a receipt while the returning tab confirms the profile (%s)', async status => {
    const fixture = renderGrants(status);
    const refresh = deferred();
    try {
      const finish = await fixture.submit();
      const profileRead = fixture.profile.getMockImplementation()!;
      fixture.profile.mockImplementationOnce(async () => {
        await refresh.pending;
        return profileRead();
      });
      act(() => document.dispatchEvent(new Event('visibilitychange')));
      await waitFor(() => expect(fixture.client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('fetching'));
      expect(fixture.client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(owner);
      await finish();
      await act(async () => refresh.release());
      await waitFor(() => expect(fixture.client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('idle'));
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
    } finally { refresh.release(); fixture.post.release(); }
  });

  it('withholds a success receipt when a failed profile refresh retains the old owner', async () => {
    const fixture = renderGrants(204);
    try {
      const finish = await fixture.submit();
      fixture.profile.mockReturnValueOnce(new HttpResponse(null, { status: 503 }));
      await act(async () => { await fixture.client.refetchQueries({ queryKey: queryKeys.auth.me() }); });
      expect(fixture.client.getQueryState(queryKeys.auth.me())?.status).toBe('error');
      expect(fixture.client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(owner);
      await finish();
      expect(fixture.receipts()).toEqual([]);
    } finally { fixture.post.release(); }
  });

  it('withholds a receipt after the profile disappears from the cache', async () => {
    const fixture = renderGrants(409);
    try {
      const finish = await fixture.submit();
      act(() => fixture.client.removeQueries({ queryKey: queryKeys.auth.me(), exact: true }));
      expect(fixture.client.getQueryState(queryKeys.auth.me())).toBeUndefined();
      await finish();
      expect(fixture.receipts()).toEqual([]);
    } finally { fixture.post.release(); }
  });

  it('withholds an earlier receipt when a removed profile reappears with the same account ID', async () => {
    const fixture = renderGrants(204);
    try {
      const finish = await fixture.submit();
      const previous = fixture.client.getQueryData<MeDto>(queryKeys.auth.me());
      expect(previous?.userId).toBe(owner);
      act(() => {
        fixture.client.removeQueries({ queryKey: queryKeys.auth.me(), exact: true });
        fixture.client.setQueryData(queryKeys.auth.me(), previous);
      });
      expect(fixture.client.getQueryState(queryKeys.auth.me())).toMatchObject({
        status: 'success', fetchStatus: 'idle', data: { userId: owner },
      });
      await finish();
      expect(fixture.receipts()).toEqual([]);
    } finally { fixture.post.release(); }
  });

  it('withholds a delayed receipt as soon as the Space observes another owner', async () => {
    const fixture = renderGrants(409);
    const refresh = deferred();
    try {
      const finish = await fixture.submit();
      fixture.changeAccount(other);
      const profileRead = fixture.profile.getMockImplementation()!;
      fixture.profile.mockImplementationOnce(async () => {
        await refresh.pending;
        return profileRead();
      });
      await act(async () => { await fixture.client.refetchQueries({ queryKey: queryKeys.space.all }); });
      expect(fixture.client.getQueryData(queryKeys.space.all)).toMatchObject({ viewerId: other });
      expect(fixture.client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(owner);
      await finish();
      expect(fixture.receipts()).toEqual([]);
      await act(async () => refresh.release());
      expect(await screen.findByText(second.agentName!)).toBeVisible();
      expect(document.body.textContent).not.toContain(subject);
    } finally { refresh.release(); fixture.post.release(); }
  });

  it.each([204, 409] as const)('still shows a single receipt for the original owner after leaving Access (%s)', async status => {
    const fixture = renderGrants(status);
    try {
      const finish = await fixture.submit();
      await fixture.user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
      await act(() => fixture.router.navigate({ to: '/sessions' }));
      await finish();
      expect(fixture.receipts()).toHaveLength(1);
      await waitFor(() => expect(document.querySelector('[data-sonner-toast]')).toHaveTextContent(subject));
    } finally { fixture.post.release(); }
  });

  it.each([204, 409] as const)('withholds a pending receipt on the public sign-in page even with a cached profile (%s)', async status => {
    const fixture = renderGrants(status);
    try {
      const finish = await fixture.submit(true);
      await fixture.user.keyboard('{Escape}');
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      await act(async () => { fixture.router.history.back(); });
      await waitFor(() => expect(document.querySelector('.signin-panel')).toBeVisible());
      fixture.changeAccount(other);
      const profile = fixture.client.getQueryCache().find({ queryKey: queryKeys.auth.me() });
      expect(profile?.isActive()).toBe(false);
      expect(profile?.state).toMatchObject({ status: 'success', data: { userId: owner } });
      await finish();
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
    } finally { fixture.post.release(); }
  });

  it('withholds an earlier receipt after leaving and reopening the workspace before the cached profile is refreshed', async () => {
    const fixture = renderGrants(409);
    try {
      const finish = await fixture.submit(true);
      await fixture.user.keyboard('{Escape}');
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      await act(async () => { fixture.router.history.back(); });
      await waitFor(() => expect(document.querySelector('.signin-panel')).toBeVisible());
      fixture.changeAccount(other);
      const profileReads = fixture.profile.mock.calls.length;
      await act(async () => { fixture.router.history.forward(); });
      await waitFor(() => expect(fixture.router.state.location.pathname).toBe('/grants'));
      await waitFor(() => expect(fixture.client.getQueryCache().find({ queryKey: queryKeys.auth.me() })?.isActive()).toBe(true));
      expect(fixture.profile.mock.calls.length).toBe(profileReads);
      expect(fixture.client.getQueryState(queryKeys.auth.me())).toMatchObject({ status: 'success', data: { userId: owner } });
      await finish();
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
    } finally { fixture.post.release(); }
  });

  it('withholds the labels when the revoke endpoint itself rejects the session (401)', async () => {
    const fixture = renderGrants(401);
    try {
      const finish = await fixture.submit(true);
      await fixture.user.keyboard('{Escape}');
      expect(fixture.client.getQueryState(queryKeys.auth.me())).toMatchObject({ status: 'success', data: { userId: owner } });
      await finish();
      expect(fixture.receipts()).toEqual([]);
      expect(document.body.textContent).not.toContain(subject);
    } finally { fixture.post.release(); }
  });

  it('keeps a personal grant revocable when the optional profile read fails, without later adding labels to its receipt', async () => {
    const fixture = renderGrants(204, true);
    try {
      fixture.profile.mockReturnValueOnce(new HttpResponse(null, { status: 503 }));
      await waitFor(() => expect(fixture.client.getQueryState(queryKeys.auth.me())?.status).toBe('error'));
      const finish = await fixture.submit();
      await act(async () => { await fixture.client.refetchQueries({ queryKey: queryKeys.auth.me() }); });
      expect(fixture.client.getQueryData<MeDto>(queryKeys.auth.me())?.userId).toBe(owner);
      await finish();
      expect(fixture.receipts()).toEqual([]);
    } finally { fixture.post.release(); }
  });
});
