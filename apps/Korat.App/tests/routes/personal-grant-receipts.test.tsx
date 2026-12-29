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
import type { AccessRequestDto, AccessRequestSummaryDto, GrantDto, MeDto, SpaceDto } from '@/types/api';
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
  const spaceRead = vi.fn((): Response => HttpResponse.json({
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
  it.each([
    ['overview', 204, 'same', 'both'],
    ['detail', 409, 'same', 'both'],
    ['overview', 409, 'same', 'profile'],
    ['detail', 204, 'same', 'profile'],
    ['overview', 204, 'same', 'space'],
    ['detail', 409, 'same', 'space'],
    ['overview', 409, 'viewer', 'both'],
    ['detail', 204, 'viewer', 'profile'],
    ['overview', 204, 'space', 'profile'],
    ['detail', 409, 'space', 'both'],
    ['overview', 204, 'same', 'again'],
    ['detail', 409, 'same', 'again'],
    ['overview', 204, 'shell', 'both'],
  ] as const)('rechecks the first tab return on %s (%s, %s, POST after %s)', async (route, status, change, finishAfter) => {
    const fixture = renderGrants(status);
    const latestProfile = deferred();
    const latestSpace = deferred();
    const request = {
      id: { value: 'request-1' }, consumerId: { value: 'client-1' },
      consumerDisplayName: 'Pending synthetic client', mcpServerId: { value: 'service-1' },
      mcpServerDisplayName: 'Synthetic service', publisherNodeName: null,
      status: 'Pending', requestedAt: new Date().toISOString(),
    } satisfies AccessRequestSummaryDto;
    const detail: AccessRequestDto = {
      id: request.id.value, consumerId: request.consumerId.value, agentNodeId: 'agent-1',
      agentNodeName: request.consumerDisplayName, mcpServerId: request.mcpServerId.value,
      mcpServerName: request.mcpServerDisplayName, publisherNodeId: null, publisherNodeName: null,
      status: 'Pending', requestedAt: request.requestedAt,
    };
    const workspace = (viewer: string, id = `space-${viewer}`) => ({
      id: { value: id }, viewerId: viewer, displayName: 'Synthetic Space',
      nodes: [], mcpServers: [], pendingAccessRequests: [request],
    } satisfies SpaceDto);
    fixture.spaceRead.mockImplementation(() => HttpResponse.json(workspace(owner)));
    const writes: string[] = [];
    const track = ({ request }: { request: Request }) => {
      if (request.method !== 'GET') writes.push(`${request.method} ${new URL(request.url).pathname}`);
    };
    server.events.on('request:start', track);
    server.use(
      http.get('/api/access-requests', () => HttpResponse.json([{ id: request.id }])),
      http.get('/api/access-requests/request-1', () => HttpResponse.json(detail)),
      http.get('/downloads/v1/manifest.json', () => new HttpResponse(null, { status: 404 })),
    );
    try {
      const finish = await fixture.submit(true);
      await fixture.user.keyboard('{Escape}');
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      if (route === 'overview') {
        const link = screen.getByRole('link', { name: /^Overview/ });
        link.focus();
        await fixture.user.keyboard('{Enter}');
      } else {
        await act(() => fixture.router.navigate({ to: '/approve/$requestId', params: { requestId: request.id.value } }));
      }
      const action = route === 'overview' ? 'Approve' : 'Allow access';
      const staleApprove = await screen.findByRole('button', { name: action });
      await waitFor(() => expect(staleApprove).toBeEnabled());
      await waitFor(() => expect(fixture.client.isFetching()).toBe(0));

      const viewer = change === 'viewer' ? other : owner;
      const freshSpace = workspace(viewer, change === 'space' ? 'replacement-space' : undefined);
      fixture.changeAccount(viewer);
      const readProfile = vi.fn(async () => { await latestProfile.pending; return fixture.profile(); });
      const readSpace = vi.fn(async () => { await latestSpace.pending; return HttpResponse.json(freshSpace); });
      server.use(http.get('/api/auth/me', readProfile), http.get('/api/space', readSpace));
      const visibility = vi.spyOn(document, 'visibilityState', 'get');
      visibility.mockReturnValue('hidden');
      act(() => document.dispatchEvent(new Event('visibilitychange')));
      visibility.mockReturnValue('visible');
      act(() => {
        document.dispatchEvent(new Event('visibilitychange'));
        expect(fixture.client.getQueryData(queryKeys.grants.all)).toBeUndefined();
        staleApprove.click();
      });
      await waitFor(() => expect(readProfile).toHaveBeenCalled());
      await waitFor(() => expect(readSpace).toHaveBeenCalled());
      function expectHidden() {
        expect(screen.queryByRole('button', { name: action })).toBeNull();
        expect(screen.queryByLabelText(/^Notifications/)).toBeNull();
        expect(fixture.receipts()).toEqual([]);
        expect(writes).toEqual(['POST /api/grants/grant-a/revoke']);
      }
      await waitFor(expectHidden);
      if (change === 'shell') {
        await act(() => fixture.router.navigate({ to: '/signin' }));
        await waitFor(() => expect(document.querySelector('.signin-panel')).toBeVisible());
        await act(async () => { latestSpace.release(); latestProfile.release(); });
        await finish();
        await act(() => fixture.router.navigate({ to: '/grants' }));
        await screen.findByLabelText(/^Notifications/);
        expect(fixture.receipts()).toEqual([]);
        expect(document.body.textContent).not.toContain(subject);
        expect(writes).toEqual(['POST /api/grants/grant-a/revoke']);
        return;
      }
      if (finishAfter === 'again') {
        const previousSpaceReads = readSpace.mock.calls.length;
        act(() => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true })));
        await waitFor(() => expect(readSpace.mock.calls.length).toBeGreaterThan(previousSpaceReads));
        expectHidden();
      }
      if (finishAfter === 'space' || finishAfter === 'again') {
        await act(async () => latestSpace.release());
        await waitFor(() => expect(fixture.client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('idle'));
      } else {
        await act(async () => latestProfile.release());
        await waitFor(() => expect(fixture.client.getQueryState(queryKeys.auth.me())).toMatchObject({
          status: 'success', fetchStatus: 'idle', data: { userId: viewer },
        }));
      }
      expectHidden();
      if (finishAfter !== 'both' && finishAfter !== 'again') {
        await finish();
        expectHidden();
      }
      await act(async () => { latestSpace.release(); latestProfile.release(); });
      await waitFor(() => expect(fixture.client.getQueryState(queryKeys.space.all)).toMatchObject({
        status: 'success', fetchStatus: 'idle', data: freshSpace,
      }));
      await waitFor(() => expect(screen.getByRole('button', { name: action })).toBeEnabled());
      await screen.findByLabelText(/^Notifications/);
      if (finishAfter === 'both' || finishAfter === 'again') await finish();
      await waitFor(() => expect(fixture.client.isFetching()).toBe(0));
      if (change === 'same' && finishAfter !== 'space') {
        const message = accessMessages.en[status === 204 ? 'grantRevoked' : 'grantFailed'];
        await waitFor(() => expect(document.querySelector('[data-sonner-toast]')).toHaveTextContent(`${message} · ${subject}`));
        expect(fixture.receipts()).toHaveLength(1);
      } else {
        expect(fixture.receipts()).toEqual([]);
        expect(document.body.textContent).not.toContain(subject);
      }
      expect(writes).toEqual(['POST /api/grants/grant-a/revoke']);
    } finally {
      server.events.removeListener('request:start', track);
      latestProfile.release(); latestSpace.release(); fixture.post.release();
    }
  });

  it.each([
    [204, 'overview'],
    [409, 'overview'],
    [204, 'detail'],
    [409, 'detail'],
  ] as const)('keeps a deferred %s receipt through another tab return on %s', async (status, route) => {
    const fixture = renderGrants(status);
    const earlier = deferred();
    const latestSpace = deferred();
    const latestProfile = deferred();
    const request = {
      id: { value: 'request-1' }, consumerId: { value: 'client-1' },
      consumerDisplayName: 'Earlier pending client', mcpServerId: { value: 'service-1' },
      mcpServerDisplayName: 'Synthetic service', publisherNodeName: null,
      status: 'Pending', requestedAt: new Date().toISOString(),
    } satisfies AccessRequestSummaryDto;
    const updated = { ...request, consumerDisplayName: 'Updated pending client' };
    function workspace(pending: AccessRequestSummaryDto): SpaceDto {
      return {
        id: { value: `space-${owner}` }, viewerId: owner, displayName: 'Synthetic Space',
        nodes: [], mcpServers: [], pendingAccessRequests: [pending],
      };
    }
    fixture.spaceRead.mockImplementation(() => HttpResponse.json(workspace(request)));
    const detail: AccessRequestDto = {
      id: request.id.value, consumerId: request.consumerId.value, agentNodeId: 'agent-1',
      agentNodeName: updated.consumerDisplayName, mcpServerId: request.mcpServerId.value,
      mcpServerName: request.mcpServerDisplayName, publisherNodeId: null, publisherNodeName: null,
      status: 'Pending', requestedAt: request.requestedAt,
    };
    const detailRead = vi.fn(() => HttpResponse.json(detail));
    server.use(
      http.get('/api/access-requests', () => HttpResponse.json([{ id: request.id }])),
      http.get('/api/access-requests/request-1', () => detailRead()),
      http.get('/downloads/v1/manifest.json', () => new HttpResponse(null, { status: 404 })),
    );
    function expectHiddenDecision() {
      expect(screen.queryAllByRole('button', { name: /^(Approve|Deny|Allow access|Deny access)$/ })).toHaveLength(0);
      expect(document.body.textContent).not.toContain(request.consumerDisplayName);
      expect(document.body.textContent).not.toContain(updated.consumerDisplayName);
      expect(screen.queryByLabelText(/^Notifications/)).toBeNull();
      expect(detailRead).not.toHaveBeenCalled();
      expect(fixture.receipts()).toEqual([]);
    }
    try {
      const finish = await fixture.submit(true);
      expect(fixture.client.getQueryData<SpaceDto>(queryKeys.space.all)?.pendingAccessRequests).toEqual([request]);
      await returnWhileSpacePending(fixture, earlier);
      await finish();
      expect(fixture.receipts()).toEqual([]);
      if (route === 'overview') {
        const link = screen.getByRole('link', { name: 'Overview' });
        link.focus();
        await fixture.user.keyboard('{Enter}');
        await waitFor(() => expect(fixture.router.state.location.pathname).toBe('/'));
      } else {
        await act(() => fixture.router.navigate({ to: '/approve/$requestId', params: { requestId: request.id.value } }));
      }
      await waitFor(expectHiddenDecision);

      const readSpace = vi.fn(async () => {
        await latestSpace.pending;
        return HttpResponse.json(workspace(updated));
      });
      const readProfile = vi.fn(async () => {
        await latestProfile.pending;
        return fixture.profile();
      });
      server.use(http.get('/api/space', readSpace), http.get('/api/auth/me', readProfile));
      const visibility = vi.spyOn(document, 'visibilityState', 'get');
      visibility.mockReturnValue('hidden');
      act(() => document.dispatchEvent(new Event('visibilitychange')));
      visibility.mockReturnValue('visible');
      act(() => document.dispatchEvent(new Event('visibilitychange')));
      await waitFor(() => expect(readSpace).toHaveBeenCalled());
      await waitFor(() => expect(readProfile).toHaveBeenCalled());
      expect(fixture.client.getQueryData(queryKeys.grants.all)).toBeUndefined();
      await act(async () => earlier.release());
      expect(fixture.client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('fetching');
      expectHiddenDecision();
      if (status === 204) {
        await act(async () => latestProfile.release());
        await waitFor(() => expect(fixture.client.getQueryState(queryKeys.auth.me())).toMatchObject({
          status: 'success', fetchStatus: 'idle', data: { userId: owner },
        }));
      } else {
        await act(async () => latestSpace.release());
        await waitFor(() => expect(fixture.client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('idle'));
      }
      expectHiddenDecision();
      await act(async () => { latestSpace.release(); latestProfile.release(); });
      await waitFor(() => expect(fixture.client.getQueryData<SpaceDto>(queryKeys.space.all)?.pendingAccessRequests).toEqual([updated]));
      const approve = route === 'overview' ? 'Approve' : 'Allow access';
      await waitFor(() => expect(screen.getByRole('button', { name: approve })).toBeEnabled());
      if (route === 'overview') {
        expect(await screen.findByRole('link', { name: updated.consumerDisplayName })).toBeVisible();
      } else {
        expect(await screen.findByRole('heading', { name: `${updated.consumerDisplayName} → ${request.mcpServerDisplayName}` })).toBeVisible();
      }
      expect(document.body.textContent).not.toContain(request.consumerDisplayName);
      const message = accessMessages.en[status === 204 ? 'grantRevoked' : 'grantFailed'];
      await waitFor(() => expect(document.querySelector('[data-sonner-toast]')).toHaveTextContent(`${message} · ${subject}`));
      expect(fixture.receipts()).toHaveLength(1);
      expect(fixture.calls).toEqual([first.id]);
    } finally {
      earlier.release(); latestSpace.release(); latestProfile.release(); fixture.post.release();
    }
  });

  it.each([false, true])('waits for the latest Space after two successful revokes and a conflict (owner changed: %s)', async changeOwner => {
    const fixture = renderGrants(204);
    const control = { ...first, id: 'grant-control', consumerId: 'agent-control', agentName: 'Control synthetic app' };
    const third = { ...first, id: 'grant-third', consumerId: 'agent-third', agentName: 'Third synthetic app' };
    const spaceReplies = [deferred(), deferred(), deferred()];
    const controlReply = deferred();
    const thirdReply = deferred();
    const posts: string[] = [];
    const prior = toast.getHistory().length;
    const subjects = [first, control, third].map(grant => `${grant.agentName} → ${grant.serverName}`);
    let spaceReads = 0;
    let firstRevoked = false;
    let controlRevoked = false;
    let switched = false;
    fixture.grantsRead.mockImplementation(() => HttpResponse.json(switched ? [second] : [
      firstRevoked ? { ...first, status: 'Revoked' } : first,
      controlRevoked ? { ...control, status: 'Revoked' } : control,
      third,
    ]));
    server.use(
      http.post('/api/grants/grant-control/revoke', async ({ request }) => {
        posts.push(request.body === null ? control.id : 'unexpected body');
        await controlReply.pending;
        controlRevoked = true;
        return new HttpResponse(null, { status: 204 });
      }),
      http.post('/api/grants/grant-third/revoke', async ({ request }) => {
        posts.push(request.body === null ? third.id : 'unexpected body');
        await thirdReply.pending;
        return new HttpResponse(null, { status: 409 });
      }),
    );
    function receiptTitles() {
      return toast.getHistory().slice(prior).flatMap(entry => {
        const title = 'title' in entry ? entry.title : undefined;
        return typeof title === 'string' && subjects.some(name => title.includes(name)) ? [title] : [];
      });
    }
    async function submitGrant(grant: GrantDto, count: number) {
      const button = await screen.findByRole('button', { name: new RegExp(`Revoke access for ${grant.agentName}`) });
      button.focus();
      await fixture.user.keyboard('{Enter}');
      const dialog = within(await screen.findByRole('dialog'));
      expect(dialog.getByText(String(grant.id))).toBeVisible();
      dialog.getByRole('button', { name: 'Revoke' }).focus();
      await fixture.user.keyboard('{Enter}');
      await waitFor(() => expect(posts).toHaveLength(count));
      await fixture.user.keyboard('{Escape}');
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    }
    try {
      const finish = await fixture.submit(true);
      await fixture.user.keyboard('{Escape}');
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      const profileReads = fixture.profile.mock.calls.length;
      server.use(http.get('/api/space', async () => {
        const reply = spaceReplies[Math.min(spaceReads++, spaceReplies.length - 1)];
        await reply.pending;
        return fixture.spaceRead();
      }));
      act(() => document.dispatchEvent(new Event('visibilitychange')));
      await waitFor(() => expect(spaceReads).toBe(1));
      await waitFor(() => expect(fixture.profile.mock.calls.length).toBeGreaterThan(profileReads));
      await waitFor(() => expect(fixture.client.getQueryState(queryKeys.auth.me())).toMatchObject({
        status: 'success', fetchStatus: 'idle', data: { userId: owner },
      }));

      firstRevoked = true;
      await finish();
      await waitFor(() => expect(spaceReads).toBe(2));
      await waitFor(() => expect(screen.getAllByText('Revoked')).toHaveLength(1));
      expect(receiptTitles()).toEqual([]);

      await submitGrant(control, 1);
      await act(async () => controlReply.release());
      await waitFor(() => expect(spaceReads).toBe(3));
      await waitFor(() => expect(fixture.client.isMutating()).toBe(0));
      await waitFor(() => expect(screen.getAllByText('Revoked')).toHaveLength(2));
      await act(async () => { spaceReplies[0].release(); spaceReplies[1].release(); });
      expect(fixture.client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('fetching');
      expect(receiptTitles()).toEqual([]);

      await submitGrant(third, 2);
      await act(async () => thirdReply.release());
      await waitFor(() => expect(fixture.client.isMutating()).toBe(0));
      expect(fixture.client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('fetching');
      expect(fixture.client.getQueryState(queryKeys.auth.me())).toMatchObject({
        status: 'success', fetchStatus: 'idle', data: { userId: owner },
      });
      expect.soft(receiptTitles()).toEqual([]);
      expect.soft(screen.queryByLabelText(/^Notifications/)).toBeNull();
      expect.soft(document.body.textContent).not.toContain(subjects[2]);

      if (changeOwner) {
        switched = true;
        fixture.changeAccount(other);
      }
      await act(async () => spaceReplies[2].release());
      expect(posts).toEqual([control.id, third.id]);
      expect(fixture.calls).toEqual([first.id]);
      if (changeOwner) {
        await waitFor(() => {
          expect(fixture.client.getQueryState(queryKeys.space.all)).toMatchObject({
            status: 'success', fetchStatus: 'idle', data: { viewerId: other },
          });
          expect(fixture.client.getQueryState(queryKeys.auth.me())).toMatchObject({
            status: 'success', fetchStatus: 'idle', data: { userId: other },
          });
          expect(screen.getByLabelText(/^Notifications/)).toBeInTheDocument();
          expect(screen.getByText(second.agentName!)).toBeVisible();
        });
        expect(receiptTitles()).toEqual([]);
        for (const subject of subjects) expect(document.body.textContent).not.toContain(subject);
      } else {
        await waitFor(() => expect(receiptTitles()).toHaveLength(3));
        expect(receiptTitles()).toEqual([
          expect.stringContaining(`permission revoked · ${subjects[0]}`),
          expect.stringContaining(`permission revoked · ${subjects[1]}`),
          expect.stringContaining(`permission revoke failed · ${subjects[2]}`),
        ]);
        await waitFor(() => {
          const notices = Array.from(document.querySelectorAll('[data-sonner-toast]'));
          expect(notices).toHaveLength(3);
          for (const subject of subjects) expect(notices.some(notice => notice.textContent?.includes(subject))).toBe(true);
        });
        expect(document.querySelector('[data-sonner-toast][data-front="true"]')).toHaveTextContent(subjects[2]);
      }
    } finally {
      spaceReplies.forEach(reply => reply.release());
      controlReply.release();
      thirdReply.release();
      fixture.post.release();
    }
  });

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
