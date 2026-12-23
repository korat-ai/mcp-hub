import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { SpaceDto } from '@/types/api';
import { server } from '../setup';

const ownerA = '11111111-1111-4111-8111-111111111111';
const ownerB = '22222222-2222-4222-8222-222222222222';
const draft = 'Synthetic display name';

function space(viewerId = ownerA, spaceId = `${viewerId}-space`): SpaceDto {
  return {
    id: { value: spaceId }, viewerId, displayName: 'Synthetic Space',
    nodes: [], mcpServers: [], pendingAccessRequests: [],
  };
}

function profile(userId = ownerA) {
  return HttpResponse.json({ userId, displayName: 'Synthetic owner', providers: [] });
}

function holdResponse() {
  let release!: () => void;
  const pending = new Promise<void>(resolve => { release = resolve; });
  return { pending, release };
}

function restoreTab() {
  act(() => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true })));
}

async function openDraft() {
  const writes: string[] = [];
  server.use(
    http.get('/api/space', () => HttpResponse.json(space())),
    http.get('/api/auth/me', () => profile()),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get('/downloads/v1/manifest.json', () => new HttpResponse(null, { status: 404 })),
    http.post('/api/mcp-servers', () => {
      writes.push('create');
      return new HttpResponse(null, { status: 500 });
    }),
    http.post('/api/mcp-servers/detect-auth', () => {
      writes.push('detect');
      return new HttpResponse(null, { status: 500 });
    }),
  );
  setLanguage('en');
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const history = createMemoryHistory({ initialEntries: ['/app/servers/new'] });
  const router = createRouter({ routeTree, basepath: '/app', history });
  render(
    <ThemeProvider>
      <QueryClientProvider client={client}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
  const user = userEvent.setup();
  await user.type(await screen.findByLabelText('Name'), draft);
  expect(screen.getByLabelText('Name')).toHaveValue(draft);
  return { user, client, history, writes };
}

afterEach(() => {
  act(() => {
    onlineManager.setOnline(true);
    setLanguage('auto');
  });
});

describe('HTTP server draft after workspace revalidation', () => {
  it('restores the same name after a failed poll and Retry', async () => {
    const { user, history, writes } = await openDraft();
    let profileReads = 0;
    server.use(
      http.get('/api/space', () => new HttpResponse(null, { status: 403 })),
      http.get('/api/auth/me', () => { profileReads++; return profile(); }),
    );
    restoreTab();
    expect(await screen.findByText('Could not load servers')).toBeVisible();
    await waitFor(() => expect(profileReads).toBeGreaterThan(0));
    expect(screen.queryByLabelText('Name')).toBeNull();

    const recovery = holdResponse();
    try {
      server.use(http.get('/api/space', async () => {
        await recovery.pending;
        return HttpResponse.json(space());
      }));
      await user.click(screen.getByRole('button', { name: 'Retry' }));
      expect(screen.queryByLabelText('Name')).toBeNull();
      recovery.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(history.location.pathname).toBe('/app/servers/new');
      expect(writes).toEqual([]);
    } finally {
      recovery.release();
    }
  });

  it.each(['tab return', 'paused poll'] as const)('restores the same name after offline %s only when both reads recover', async trigger => {
    const { client, history, writes } = await openDraft();
    const freshSpace = holdResponse();
    const freshProfile = holdResponse();
    try {
      server.use(
        http.get('/api/space', async () => { await freshSpace.pending; return HttpResponse.json(space()); }),
        http.get('/api/auth/me', async () => { await freshProfile.pending; return profile(); }),
      );
      act(() => onlineManager.setOnline(false));
      if (trigger === 'tab return') restoreTab();
      else act(() => { void client.refetchQueries({ queryKey: queryKeys.space.all }); });
      expect(await screen.findByText('You are offline. Reconnect and refresh to see current information.')).toBeVisible();
      expect(screen.queryByLabelText('Name')).toBeNull();

      act(() => onlineManager.setOnline(true));
      freshSpace.release();
      await waitFor(() => expect(client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('idle'));
      expect(screen.queryByLabelText('Name')).toBeNull();
      freshProfile.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(history.location.pathname).toBe('/app/servers/new');
      expect(writes).toEqual([]);
    } finally {
      freshSpace.release();
      freshProfile.release();
    }
  });

  it('withholds the form during a successful same-owner refresh and restores the typed name', async () => {
    const { history, writes } = await openDraft();
    const fresh = holdResponse();
    let reads = 0;
    try {
      server.use(
        http.get('/api/space', async () => { reads++; await fresh.pending; return HttpResponse.json(space()); }),
        http.get('/api/auth/me', async () => { reads++; await fresh.pending; return profile(); }),
      );
      restoreTab();
      await waitFor(() => expect(reads).toBe(2));
      expect(screen.queryByLabelText('Name')).toBeNull();
      expect(screen.queryByRole('button', { name: 'Add HTTP MCP server' })).toBeNull();
      fresh.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(history.location.pathname).toBe('/app/servers/new');
      expect(writes).toEqual([]);
    } finally {
      fresh.release();
    }
  });

  it('keeps the draft hidden after a failed profile read and waits for both Retry responses', async () => {
    const { user, client, writes } = await openDraft();
    server.use(http.get('/api/auth/me', () => new HttpResponse(null, { status: 403 })));
    restoreTab();
    const dialog = within(await screen.findByRole('dialog'));
    expect(await dialog.findByText('Could not load space')).toBeVisible();
    expect(screen.queryByLabelText('Name')).toBeNull();
    const freshSpace = holdResponse();
    try {
      server.use(
        http.get('/api/space', async () => { await freshSpace.pending; return HttpResponse.json(space()); }),
        http.get('/api/auth/me', () => profile()),
      );
      await user.click(dialog.getByRole('button', { name: 'Retry' }));
      await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.status).toBe('success'));
      expect(screen.queryByLabelText('Name')).toBeNull();
      freshSpace.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(writes).toEqual([]);
    } finally {
      freshSpace.release();
    }
  });

  it.each([
    { title: 'a different owner', nextOwner: ownerB, nextSpace: 'different-owner-space' },
    { title: 'a replacement Space of the same owner', nextOwner: ownerA, nextSpace: 'replacement-space' },
  ])('clears the draft for $title after Retry', async ({ nextOwner, nextSpace }) => {
    const { user, client, history, writes } = await openDraft();
    await waitFor(() => expect(client.isFetching()).toBe(0));
    server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 })));
    restoreTab();
    expect(await screen.findByText('Could not load servers')).toBeVisible();
    const freshProfile = holdResponse();
    try {
      server.use(
        http.get('/api/space', () => HttpResponse.json(space(nextOwner, nextSpace))),
        http.get('/api/auth/me', async () => { await freshProfile.pending; return profile(nextOwner); }),
      );
      await user.click(screen.getByRole('button', { name: 'Retry' }));
      if (nextOwner !== ownerA) {
        await waitFor(() => expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.viewerId).toBe(nextOwner));
        expect(screen.queryByLabelText('Name')).toBeNull();
      }
      freshProfile.release();
      expect(await screen.findByLabelText('Name')).toHaveValue('');
      expect(history.location.pathname).toBe('/app/servers/new');
      expect(writes).toEqual([]);
    } finally {
      freshProfile.release();
    }
  });

  it('ignores a late response from the prior owner after another tab return', async () => {
    const { client, writes } = await openDraft();
    const stale = holdResponse();
    let staleReads = 0;
    let staleResponses = 0;
    try {
      server.use(
        http.get('/api/space', async () => {
          staleReads++;
          await stale.pending;
          staleResponses++;
          return HttpResponse.json(space());
        }),
        http.get('/api/auth/me', async () => {
          staleReads++;
          await stale.pending;
          staleResponses++;
          return profile();
        }),
      );
      restoreTab();
      await waitFor(() => expect(staleReads).toBe(2));
      expect(screen.queryByLabelText('Name')).toBeNull();
      server.use(
        http.get('/api/space', () => HttpResponse.json(space(ownerB))),
        http.get('/api/auth/me', () => profile(ownerB)),
      );
      restoreTab();
      expect(await screen.findByLabelText('Name')).toHaveValue('');
      expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.viewerId).toBe(ownerB);
      await act(async () => { stale.release(); await stale.pending; });
      await waitFor(() => expect(staleResponses).toBe(2));
      await waitFor(() => expect(client.isFetching()).toBe(0));
      expect(screen.getByLabelText('Name')).toHaveValue('');
      expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.viewerId).toBe(ownerB);
      expect(writes).toEqual([]);
    } finally {
      stale.release();
    }
  });

  it('reopens with an empty name after normal cancellation', async () => {
    const { user, history, writes } = await openDraft();
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Close' }));
    await waitFor(() => expect(history.location.pathname).toBe('/app/servers'));
    expect(screen.queryByLabelText('Name')).toBeNull();
    await user.click(screen.getByRole('link', { name: 'Add HTTP MCP server' }));
    expect(await screen.findByLabelText('Name')).toHaveValue('');
    expect(writes).toEqual([]);
  });

});
