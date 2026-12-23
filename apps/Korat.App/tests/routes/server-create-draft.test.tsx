import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { SpaceDto } from '@/types/api';
import { server } from '../setup';

const ownerA = '11111111-1111-4111-8111-111111111111';
const ownerB = '22222222-2222-4222-8222-222222222222';
const draft = 'Synthetic display name';

function space(viewerId: string | null = ownerA, spaceId = `${viewerId ?? ownerA}-space`): SpaceDto {
  return {
    id: { value: spaceId }, ...(viewerId ? { viewerId } : {}), displayName: 'Synthetic Space',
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

function renderDraft({ legacy = false, profileFailed = false, strict = false } = {}) {
  const writes: string[] = [];
  server.use(
    http.get('/api/space', () => HttpResponse.json(space(legacy ? null : ownerA))),
    http.get('/api/auth/me', () => profileFailed ? new HttpResponse(null, { status: 403 }) : profile()),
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
  const queries = strict ? { refetchOnWindowFocus: true, retry: 1, staleTime: 4000 } : { retry: false };
  const client = new QueryClient({ defaultOptions: { queries } });
  const history = createMemoryHistory({ initialEntries: ['/app/servers/new'] });
  const router = createRouter({ routeTree, basepath: '/app', history });
  render(
    <ThemeProvider>
      <QueryClientProvider client={client}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>, { reactStrictMode: strict },
  );
  return { user: userEvent.setup(), client, history, writes };
}

async function openDraft(options?: Parameters<typeof renderDraft>[0]) {
  const context = renderDraft(options);
  await context.user.type(await screen.findByLabelText('Name'), draft);
  expect(screen.getByLabelText('Name')).toHaveValue(draft);
  return context;
}

afterEach(() => {
  act(() => {
    onlineManager.setOnline(true);
    setLanguage('auto');
  });
});

describe('HTTP server draft after workspace revalidation', () => {
  it('describes the direct connection in the active language before the user submits', async () => {
    const { writes } = await openDraft();
    const dialog = screen.getByRole('dialog');
    for (const locale of ['en', 'ru', 'es'] as const) {
      act(() => setLanguage(locale));
      expect(dialog).toHaveAccessibleName(serversMessages[locale].addHttp);
      expect(dialog).toHaveAccessibleDescription(serversMessages[locale].cloudTerminatedHint);
    }
    expect(writes).toEqual([]);
  });

  it.each([true, false])('allows a cold profile error to be retried (legacy contract: %s)', async legacy => {
    const { user, client, writes } = renderDraft({ legacy, profileFailed: true });
    await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.status).toBe('error'));
    expect(screen.queryByLabelText('Name')).toBeNull();
    const retry = await screen.findByRole('button', { name: 'Retry' });
    if (legacy) expect(screen.getByRole('dialog')).toBeVisible();
    server.use(http.get('/api/auth/me', () => profile()));
    await user.click(retry);
    expect(await screen.findByLabelText('Name')).toHaveValue('');
    expect(writes).toEqual([]);
  });

  it('allows the unknown-account form to close after a cold legacy profile error', async () => {
    const { user, history, writes } = renderDraft({ legacy: true, profileFailed: true });
    const dialog = within(await screen.findByRole('dialog'));
    expect(await dialog.findByText('Could not load space')).toBeVisible();
    expect(screen.queryByLabelText('Name')).toBeNull();
    await user.click(dialog.getByRole('button', { name: 'Close' }));
    await waitFor(() => expect(history.location.pathname).toBe('/app/servers'));
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(writes).toEqual([]);
  });

  it('waits for Space after an initially failed profile recovers first', async () => {
    const { user, client, writes } = renderDraft({ profileFailed: true });
    const freshSpace = holdResponse();
    try {
      const retry = await screen.findByRole('button', { name: 'Retry' });
      server.use(
        http.get('/api/auth/me', () => profile()),
        http.get('/api/space', async () => {
          await freshSpace.pending;
          return HttpResponse.json(space(ownerA, 'replacement-space'));
        }),
      );
      await user.click(retry);
      await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.status).toBe('success'));
      expect(await screen.findByRole('dialog')).toBeVisible();
      expect(client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('fetching');
      expect(screen.queryByLabelText('Name')).toBeNull();
      freshSpace.release();
      expect(await screen.findByLabelText('Name')).toHaveValue('');
      expect(writes).toEqual([]);
    } finally {
      freshSpace.release();
    }
  });

  it.each([true, false])('rechecks the profile on a Space Retry (legacy contract: %s)', async legacy => {
    const { user, client, writes } = await openDraft({ legacy });
    const freshProfile = holdResponse();
    let profileReads = 0;
    try {
      server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 })));
      restoreTab();
      const retry = await screen.findByRole('button', { name: 'Retry' });
      await waitFor(() => expect(client.isFetching()).toBe(0));
      server.use(
        http.get('/api/space', () => HttpResponse.json(space(legacy ? null : ownerA))),
        http.get('/api/auth/me', async () => { profileReads++; await freshProfile.pending; return profile(); }),
      );
      await user.click(retry);
      await waitFor(() => expect(client.getQueryState(queryKeys.space.all)?.status).toBe('success'));
      await waitFor(() => expect(profileReads).toBeGreaterThan(0));
      expect(screen.queryByLabelText('Name')).toBeNull();
      freshProfile.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(writes).toEqual([]);
    } finally {
      freshProfile.release();
    }
  });

  it.each([true, false])('finishes Retry when the next poll overlaps a slow profile (legacy contract: %s)', async legacy => {
    const { user, client, writes } = await openDraft({ legacy });
    const freshProfile = holdResponse();
    const nextPoll = holdResponse();
    let profileReads = 0;
    let spaceReads = 0;
    try {
      server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 })));
      restoreTab();
      const retry = await screen.findByRole('button', { name: 'Retry' });
      await waitFor(() => expect(client.isFetching()).toBe(0));
      server.use(
        http.get('/api/space', async () => {
          if (++spaceReads === 2) await nextPoll.pending;
          return HttpResponse.json(space(legacy ? null : ownerA));
        }),
        http.get('/api/auth/me', async () => {
          profileReads++;
          await freshProfile.pending;
          return profile();
        }),
      );
      await user.click(retry);
      await waitFor(() => expect(client.getQueryState(queryKeys.space.all)?.status).toBe('success'));
      // The next scheduled Space read begins after Retry received a fresh
      // workspace, but before its profile completes. No timer race is needed.
      act(() => { void client.refetchQueries({ queryKey: queryKeys.space.all, exact: true }); });
      await waitFor(() => expect(spaceReads).toBe(2));
      freshProfile.release();
      await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('idle'));
      expect(screen.queryByLabelText('Name')).toBeNull();
      nextPoll.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(profileReads).toBe(1);
      expect(spaceReads).toBe(2);
      expect(writes).toEqual([]);
    } finally {
      freshProfile.release();
      nextPoll.release();
    }
  });

  it('requires another profile if a later Space poll failed and recovered during Retry', async () => {
    const { user, client, writes } = await openDraft({ legacy: true });
    const delayedProfile = holdResponse();
    const laterProfile = holdResponse();
    let profileReads = 0;
    let spaceReads = 0;
    try {
      server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 })));
      restoreTab();
      const retry = await screen.findByRole('button', { name: 'Retry' });
      await waitFor(() => expect(client.isFetching()).toBe(0));
      server.use(
        http.get('/api/space', () => ++spaceReads === 2
          ? new HttpResponse(null, { status: 403 })
          : HttpResponse.json(space(null))),
        http.get('/api/auth/me', async () => {
          await (++profileReads === 1 ? delayedProfile : laterProfile).pending;
          return profile();
        }),
      );
      await user.click(retry);
      const query = { queryKey: queryKeys.space.all, exact: true };
      await waitFor(() => expect(client.getQueryState(query.queryKey)?.status).toBe('success'));
      await act(() => client.refetchQueries(query));
      expect(await screen.findByText('Could not load servers')).toBeVisible();
      await act(() => client.refetchQueries(query));
      expect(client.getQueryState(query.queryKey)?.status).toBe('success');
      delayedProfile.release();
      await waitFor(() => expect(profileReads).toBe(2));
      expect(screen.queryByLabelText('Name')).toBeNull();
      laterProfile.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(writes).toEqual([]);
    } finally {
      delayedProfile.release();
      laterProfile.release();
    }
  });

  it('keeps Retry focused and busy until a repeated profile failure completes', async () => {
    const { user, client, writes } = await openDraft();
    const response = holdResponse();
    try {
      server.use(http.get('/api/auth/me', () => new HttpResponse(null, { status: 403 })));
      restoreTab();
      const retry = await screen.findByRole('button', { name: 'Retry' });
      await waitFor(() => expect(client.isFetching()).toBe(0));
      server.use(http.get('/api/auth/me', async () => {
        await response.pending;
        return new HttpResponse(null, { status: 403 });
      }));
      act(() => retry.focus());
      await user.keyboard('{Enter}');
      await waitFor(() => expect(retry).toHaveAttribute('aria-busy', 'true'));
      expect(retry).toHaveAttribute('aria-disabled', 'true');
      expect(retry).toHaveFocus();
      expect(screen.queryByLabelText('Name')).toBeNull();
      response.release();
      await waitFor(() => expect(retry).toHaveAttribute('aria-busy', 'false'));
      expect(screen.getByRole('button', { name: 'Retry' })).toBe(retry);
      expect(retry).toHaveFocus();
      expect(retry).toHaveAttribute('aria-disabled', 'false');
      server.use(http.get('/api/auth/me', () => profile()));
      await user.keyboard('{Enter}');
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(writes).toEqual([]);
    } finally {
      response.release();
    }
  });

  it.each(['ordinary poll', 'failed tab refresh'] as const)('rechecks legacy identity after automatic recovery from a %s', async failure => {
    const { user, client, writes } = await openDraft({ legacy: true });
    const freshProfile = holdResponse();
    const firstProfile = holdResponse();
    let profileReads = 0;
    try {
      server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 })));
      if (failure === 'ordinary poll') {
        await act(() => client.refetchQueries({ queryKey: queryKeys.space.all, exact: true }));
      } else {
        server.use(http.get('/api/auth/me', async () => {
          await firstProfile.pending;
          return profile();
        }));
        restoreTab();
      }
      expect(await screen.findByRole('button', { name: 'Retry' })).toBeVisible();
      // Even a profile read that completes after the failed Space response
      // cannot certify a subsequent successful poll.
      firstProfile.release();
      await waitFor(() => expect(client.isFetching()).toBe(0));
      server.use(
        http.get('/api/space', () => HttpResponse.json(space(null))),
        http.get('/api/auth/me', async () => {
          profileReads++;
          await freshProfile.pending;
          return new HttpResponse(null, { status: 403 });
        }),
      );
      // This is the same ordinary read as the next poll, without tab restore
      // or an explicit click on Retry.
      await act(() => client.refetchQueries({ queryKey: queryKeys.space.all, exact: true }));
      await waitFor(() => expect(profileReads).toBeGreaterThan(0));
      expect(screen.queryByLabelText('Name')).toBeNull();
      freshProfile.release();
      expect(await screen.findByText('Could not load space')).toBeVisible();
      expect(screen.queryByLabelText('Name')).toBeNull();
      server.use(http.get('/api/auth/me', () => profile()));
      await user.click(screen.getByRole('button', { name: 'Retry' }));
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(writes).toEqual([]);
    } finally {
      firstProfile.release();
      freshProfile.release();
    }
  });

  it('keeps the focused input node and name across an ordinary five-second poll', async () => {
    const { client, writes } = await openDraft();
    const field = screen.getByLabelText('Name');
    expect(field).toHaveFocus();
    const freshSpace = holdResponse();
    let polls = 0;
    try {
      await waitFor(() => expect(client.isFetching()).toBe(0));
      server.use(http.get('/api/space', async () => {
        polls++;
        await freshSpace.pending;
        return HttpResponse.json(space());
      }));
      await waitFor(() => expect(polls).toBeGreaterThan(0), { timeout: 8_000 });
      expect(screen.getByLabelText('Name')).toBe(field);
      expect(field).toHaveFocus();
      expect(field).toHaveValue(draft);
      freshSpace.release();
      await waitFor(() => expect(client.isFetching()).toBe(0));
      expect(screen.getByLabelText('Name')).toBe(field);
      expect(field).toHaveFocus();
      expect(field).toHaveValue(draft);
      expect(writes).toEqual([]);
    } finally {
      freshSpace.release();
    }
  }, 12_000);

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

  it.each(['same scope', 'replacement owner', 'replacement Space'].flatMap(scope =>
    ['space first', 'profile first'].flatMap(order =>
      ['pageshow', 'visibilitychange'].map(event => ({ scope, order, event })),
    ),
  ))('never reinstates a stale input on $event ($order, $scope)', async ({ scope, order, event }) => {
    const { user, client, writes } = await openDraft({ strict: true });
    await waitFor(() => expect(client.isFetching()).toBe(0));
    const nextOwner = scope === 'replacement owner' ? ownerB : ownerA;
    const nextSpace = scope === 'same scope' ? `${ownerA}-space` : 'replacement-space';
    const freshSpace = holdResponse();
    const freshProfile = holdResponse();
    const expectedName = scope === 'same scope' ? draft : '';
    const mountedNames: string[] = [];
    // Capture additions even when a later commit has removed the input by the
    // time the assertion runs. Checking only the settled value misses a flash.
    const observeInputs = new MutationObserver(records => {
      for (const record of records) {
        for (const node of record.addedNodes) {
          if (!(node instanceof Element)) continue;
          const input = node.matches('#mcp-http-name') ? node : node.querySelector('#mcp-http-name');
          if (input instanceof HTMLInputElement) mountedNames.push(input.value);
        }
      }
    });
    try {
      server.use(
        http.get('/api/space', async () => { await freshSpace.pending; return HttpResponse.json(space(nextOwner, nextSpace)); }),
        http.get('/api/auth/me', async () => { await freshProfile.pending; return profile(nextOwner); }),
      );
      if (event === 'pageshow') restoreTab();
      else act(() => document.dispatchEvent(new Event('visibilitychange')));
      await waitFor(() => {
        expect(client.getQueryState(queryKeys.space.all)?.fetchStatus).toBe('fetching');
        expect(client.getQueryState(queryKeys.auth.me())?.fetchStatus).toBe('fetching');
        expect(screen.queryByLabelText('Name')).toBeNull();
      });
      observeInputs.observe(document.body, { childList: true, subtree: true });
      const profileFirst = order === 'profile first';
      const [first, second] = profileFirst ? [freshProfile, freshSpace] : [freshSpace, freshProfile];
      const firstKey = profileFirst ? queryKeys.auth.me() : queryKeys.space.all;
      first.release();
      await waitFor(() => expect(client.getQueryState(firstKey)?.fetchStatus).toBe('idle'));
      expect(screen.queryByLabelText('Name')).toBeNull();

      second.release();
      await waitFor(() => {
        expect(client.isFetching()).toBe(0);
        expect(screen.getByLabelText('Name')).toHaveValue(expectedName);
      });
      expect(mountedNames.length).toBeGreaterThan(0);
      expect(mountedNames.filter(name => name !== expectedName)).toEqual([]);
      await user.type(screen.getByLabelText('Name'), ' updated');
      expect(screen.getByLabelText('Name')).toHaveValue(`${expectedName} updated`);
      expect(writes).toEqual([]);
    } finally {
      observeInputs.disconnect();
      freshSpace.release();
      freshProfile.release();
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
