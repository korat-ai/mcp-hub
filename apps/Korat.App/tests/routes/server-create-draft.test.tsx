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

function watchMountedNames() {
  const names: string[] = [];
  // Check removed inputs too, so a brief stale mount can fail the test.
  const observer = new MutationObserver(records => {
    for (const record of records) {
      for (const node of record.addedNodes) {
        if (!(node instanceof Element)) continue;
        const input = node.matches('#mcp-http-name') ? node : node.querySelector('#mcp-http-name');
        if (input instanceof HTMLInputElement) names.push(input.value);
      }
    }
  });
  observer.observe(document.body, { childList: true, subtree: true });
  return { names, disconnect: () => observer.disconnect() };
}

function renderDraft({ legacy = false, profileFailed = false, strict = false, appQueryDefaults = false } = {}) {
  const writes: string[] = [];
  const reads = { space: 0, profile: 0 };
  server.use(
    http.get('/api/space', () => {
      reads.space++;
      return HttpResponse.json(space(legacy ? null : ownerA));
    }),
    http.get('/api/auth/me', () => {
      reads.profile++;
      return profileFailed ? new HttpResponse(null, { status: 403 }) : profile();
    }),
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
  const queries = strict || appQueryDefaults
    ? { refetchOnWindowFocus: true, retry: 1, staleTime: 4000 }
    : { retry: false };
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
  return { user: userEvent.setup(), client, history, reads, writes };
}

async function openDraft(options?: Parameters<typeof renderDraft>[0]) {
  const context = renderDraft(options);
  await context.user.type(await screen.findByLabelText('Name'), draft);
  expect(screen.getByLabelText('Name')).toHaveValue(draft);
  return context;
}

async function fillConnectionFields(user: ReturnType<typeof userEvent.setup>) {
  await user.type(screen.getByLabelText('Remote URL'), 'incomplete-url');
  await user.selectOptions(screen.getByLabelText('Auth'), 'header');
  await user.type(screen.getByLabelText('Header name'), 'X-Synthetic');
  await user.type(screen.getByLabelText('Secret'), 'synthetic-value');
}

afterEach(() => {
  act(() => {
    onlineManager.setOnline(true);
    setLanguage('auto');
  });
});

describe('HTTP server draft after workspace revalidation', () => {
  it.each([true, false])('opens a fresh empty form with one pair of reads (legacy=%s)', async legacy => {
    const { reads, writes } = renderDraft({ legacy, appQueryDefaults: true });
    expect(await screen.findByLabelText('Name')).toHaveValue('');
    expect(reads).toEqual({ space: 1, profile: 1 });
    expect(writes).toEqual([]);
  });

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

  it('cancels a create awaiting auth detection when the same workspace is rechecked', async () => {
    const { user, history, writes } = await openDraft();
    const probe = holdResponse();
    const freshProfile = holdResponse();
    try {
      server.use(http.post('/api/mcp-servers/detect-auth', async () => {
        writes.push('detect');
        await probe.pending;
        return HttpResponse.json({ authMode: 'oauth' });
      }));
      await user.type(screen.getByLabelText('Remote URL'), 'https://synthetic.example.test/mcp');
      await user.click(screen.getByRole('button', { name: 'Add HTTP MCP server' }));
      await waitFor(() => expect(writes).toEqual(['detect']));
      expect(screen.getByRole('button', { name: serversMessages.en.creating })).toBeDisabled();

      server.use(http.get('/api/auth/me', async () => {
        await freshProfile.pending;
        return profile();
      }));
      restoreTab();
      await waitFor(() => expect(screen.queryByLabelText('Name')).toBeNull());
      probe.release();
      freshProfile.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      await waitFor(() => expect(screen.getByLabelText('Auth')).toHaveValue('oauth'));
      expect(screen.getByRole('button', { name: 'Add HTTP MCP server' })).toBeEnabled();
      expect(history.location.pathname).toBe('/app/servers/new');
      expect(writes).toEqual(['detect']);
    } finally {
      probe.release();
      freshProfile.release();
    }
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

  it.each([
    { trigger: 'Retry', formatChange: false },
    { trigger: 'Retry', formatChange: true },
    { trigger: 'tab return', formatChange: true },
  ])('requires another profile if a later Space poll failed during $trigger (format change=$formatChange)', async ({ trigger, formatChange }) => {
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
          : HttpResponse.json(space(formatChange ? ownerA : null))),
        http.get('/api/auth/me', async () => {
          await (++profileReads === 1 ? delayedProfile : laterProfile).pending;
          return profile();
        }),
      );
      if (trigger === 'Retry') await user.click(retry);
      else restoreTab();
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

  it.each([true, false].flatMap(legacy =>
    ['same pair', 'other owner', 'other Space'].flatMap(scope =>
      ['Space first', 'profile first'].map(order => ({ legacy, scope, order })),
    ),
  ))('revalidates the draft across response formats (initial legacy=$legacy, $scope, $order)', async ({ legacy, scope, order }) => {
    const { user, client, history, writes } = await openDraft({ legacy });
    await fillConnectionFields(user);
    const spaceKey = queryKeys.space.all;
    const profileKey = queryKeys.auth.me();
    server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 })));
    await act(() => client.refetchQueries({ queryKey: spaceKey, exact: true }));
    const retry = await screen.findByRole('button', { name: 'Retry' });
    expect(screen.queryByLabelText('Name')).toBeNull();

    const nextOwner = scope === 'other owner' ? ownerB : ownerA;
    const nextSpace = scope === 'other Space' ? 'replacement-space' : `${ownerA}-space`;
    const expectedName = scope === 'same pair' ? draft : '';
    const freshSpace = holdResponse();
    const freshProfile = holdResponse();
    const mounted = watchMountedNames();
    try {
      server.use(
        http.get('/api/space', async () => {
          await freshSpace.pending;
          return HttpResponse.json(space(legacy ? nextOwner : null, nextSpace));
        }),
        http.get('/api/auth/me', async () => {
          await freshProfile.pending;
          return profile(nextOwner);
        }),
      );
      await user.click(retry);
      await waitFor(() => {
        expect(client.getQueryState(spaceKey)?.fetchStatus).toBe('fetching');
        expect(client.getQueryState(profileKey)?.fetchStatus).toBe('fetching');
      });

      const [first, second, firstKey] = order === 'Space first'
        ? [freshSpace, freshProfile, spaceKey] as const
        : [freshProfile, freshSpace, profileKey] as const;
      first.release();
      await waitFor(() => expect(client.getQueryState(firstKey)?.status).toBe('success'));
      await waitFor(() => expect(client.getQueryState(firstKey)?.fetchStatus).toBe('idle'));
      expect(screen.queryByLabelText('Name')).toBeNull();
      expect(mounted.names).toEqual([]);

      second.release();
      await waitFor(() => {
        expect(client.isFetching()).toBe(0);
        expect(screen.getByLabelText('Name')).toHaveValue(expectedName);
      });
      expect(new Set(mounted.names)).toEqual(new Set([expectedName]));
      expect(screen.getByLabelText('Remote URL')).toHaveValue('');
      expect(screen.getByLabelText('Auth')).toHaveValue('none');
      expect(screen.queryByLabelText('Header name')).toBeNull();
      expect(screen.queryByLabelText('Secret')).toBeNull();
      expect(history.location.pathname).toBe('/app/servers/new');
      expect(writes).toEqual([]);
    } finally {
      mounted.disconnect();
      freshSpace.release();
      freshProfile.release();
    }
  });

  it.each([true, false])('requires a fresh profile after a recovery poll changes response format (initial legacy=%s)', async legacy => {
    const { client, writes } = await openDraft({ legacy });
    const spaceQuery = { queryKey: queryKeys.space.all, exact: true };
    const freshProfile = holdResponse();
    let profileReads = 0;
    try {
      server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 })));
      await act(() => client.refetchQueries(spaceQuery));
      expect(await screen.findByRole('button', { name: 'Retry' })).toBeVisible();
      server.use(
        http.get('/api/space', () => HttpResponse.json(space(legacy ? ownerA : null))),
        http.get('/api/auth/me', async () => {
          profileReads++;
          await freshProfile.pending;
          return profile();
        }),
      );
      await act(() => client.refetchQueries(spaceQuery));
      expect(screen.queryByLabelText('Name')).toBeNull();
      await waitFor(() => expect(profileReads).toBeGreaterThan(0));
      expect(screen.queryByLabelText('Name')).toBeNull();
      freshProfile.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(writes).toEqual([]);
    } finally {
      freshProfile.release();
    }
  });

  it('settles after one paired Retry when consecutive healthy polls alternate response formats', async () => {
    const { client, writes } = await openDraft({ strict: true });
    // The earlier tab refresh proves its own Space read. The later
    // Space-only poll still has to recheck the profile when it changes format.
    restoreTab();
    expect(await screen.findByLabelText('Name')).toHaveValue(draft);
    const freshProfile = holdResponse();
    let spaceReads = 0;
    let profileReads = 0;
    try {
      server.use(
        http.get('/api/space', () => HttpResponse.json(space(++spaceReads % 2 ? null : ownerA))),
        http.get('/api/auth/me', async () => {
          profileReads++;
          await freshProfile.pending;
          return profile();
        }),
      );
      await act(() => client.refetchQueries({ queryKey: queryKeys.space.all, exact: true }));
      await waitFor(() => expect(spaceReads).toBe(2));
      await waitFor(() => expect(profileReads).toBe(1));
      expect(screen.queryByLabelText('Name')).toBeNull();
      freshProfile.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(spaceReads).toBe(2);
      expect(profileReads).toBe(1);
      expect(writes).toEqual([]);
    } finally {
      freshProfile.release();
    }
  });

  it('forgets the draft after the profile session expires even if the same owner returns', async () => {
    const { user, client, writes } = await openDraft();
    server.use(http.get('/api/auth/me', () => new HttpResponse(null, { status: 401 })));
    await act(() => client.refetchQueries({ queryKey: queryKeys.auth.me(), exact: true }));
    const retry = await within(await screen.findByRole('dialog')).findByRole('button', { name: 'Retry' });
    expect(screen.queryByLabelText('Name')).toBeNull();
    server.use(
      http.get('/api/auth/me', () => profile()),
      http.get('/api/space', () => HttpResponse.json(space(null))),
    );
    await user.click(retry);
    expect(await screen.findByLabelText('Name')).toHaveValue('');
    expect(writes).toEqual([]);
  });

  it.each([
    { status: 401, hasName: true },
    { status: 401, hasName: false },
    { status: 500, hasName: true },
  ])('handles a profile $status followed by a successful automatic retry (typed name=$hasName)', async ({ status, hasName }) => {
    const { user, client, writes } = renderDraft({ appQueryDefaults: true });
    const name = await screen.findByLabelText('Name');
    if (hasName) await user.type(name, draft);
    await fillConnectionFields(user);
    let profileReads = 0;
    server.use(http.get('/api/auth/me', () => ++profileReads === 1
      ? new HttpResponse(null, { status }) : profile()));
    restoreTab();
    await waitFor(() => expect(client.getQueryState(queryKeys.auth.me())?.fetchFailureCount).toBe(1));
    expect(screen.queryByLabelText('Name')).toBeNull();
    const expired = status === 401;
    expect(await screen.findByLabelText('Name', {}, { timeout: 3_000 })).toHaveValue(expired ? '' : draft);
    expect(screen.getByLabelText('Remote URL')).toHaveValue(expired ? '' : 'incomplete-url');
    expect(screen.getByLabelText('Auth')).toHaveValue(expired ? 'none' : 'header');
    if (expired) {
      expect(screen.queryByLabelText('Header name')).toBeNull();
      expect(screen.queryByLabelText('Secret')).toBeNull();
    } else {
      expect(screen.getByLabelText('Header name')).toHaveValue('X-Synthetic');
      expect(screen.getByLabelText('Secret')).toHaveValue('synthetic-value');
    }
    expect(profileReads).toBe(2);
    expect(writes).toEqual([]);
  });

  it.each([true, false])('clears connection fields after the profile cache entry is removed (typed name=%s)', async hasName => {
    const { user, client, writes } = renderDraft({ appQueryDefaults: true });
    const name = await screen.findByLabelText('Name');
    if (hasName) await user.type(name, draft);
    await fillConnectionFields(user);
    act(() => client.removeQueries({ queryKey: queryKeys.auth.me(), exact: true }));
    restoreTab();
    await waitFor(() => expect(screen.getByLabelText('Name')).toHaveValue(''));
    expect(screen.getByLabelText('Remote URL')).toHaveValue('');
    expect(screen.getByLabelText('Auth')).toHaveValue('none');
    expect(screen.queryByLabelText('Header name')).toBeNull();
    expect(screen.queryByLabelText('Secret')).toBeNull();
    expect(writes).toEqual([]);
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

  it.each([true, false].flatMap(legacy =>
    ['tab return', 'reconnect'].map(trigger => ({ legacy, trigger })),
  ))('uses one fresh pair after $trigger from a Space outage (initial legacy=$legacy)', async ({ legacy, trigger }) => {
    const { client, writes } = await openDraft({ legacy, strict: true });
    const freshProfile = holdResponse();
    const reads = { space: 0, profile: 0 };
    try {
      if (trigger === 'reconnect') {
        act(() => onlineManager.setOnline(false));
        restoreTab();
      } else {
        server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 })));
        await act(() => client.refetchQueries({ queryKey: queryKeys.space.all, exact: true }));
      }
      expect(await screen.findByRole('button', { name: 'Retry' })).toBeVisible();
      server.use(
        http.get('/api/space', () => {
          reads.space++;
          return HttpResponse.json(space(legacy ? ownerA : null));
        }),
        http.get('/api/auth/me', async () => {
          reads.profile++;
          await freshProfile.pending;
          return profile();
        }),
      );
      if (trigger === 'reconnect') act(() => onlineManager.setOnline(true));
      else restoreTab();
      await waitFor(() => expect(reads).toEqual({ space: 1, profile: 1 }));
      expect(screen.queryByLabelText('Name')).toBeNull();
      freshProfile.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(reads).toEqual({ space: 1, profile: 1 });
      expect(writes).toEqual([]);
    } finally {
      freshProfile.release();
    }
  });

  it.each([true, false].flatMap(legacy =>
    [true, false].flatMap(formatChanges =>
      ['Space first', 'profile first'].map(order => ({ legacy, formatChanges, order })),
    ),
  ))('uses the two successful tab-restore reads (initial legacy=$legacy, format change=$formatChanges, $order)', async ({ legacy, formatChanges, order }) => {
    const { user, client, history, writes } = await openDraft({ legacy, strict: true });
    await fillConnectionFields(user);
    const freshSpace = holdResponse();
    const freshProfile = holdResponse();
    const nextLegacy = formatChanges ? !legacy : legacy;
    const reads = { space: 0, profile: 0 };
    try {
      server.use(
        http.get('/api/space', async () => {
          reads.space++;
          await freshSpace.pending;
          return HttpResponse.json(space(nextLegacy ? null : ownerA));
        }),
        http.get('/api/auth/me', async () => {
          reads.profile++;
          await freshProfile.pending;
          return profile();
        }),
      );
      restoreTab();
      await waitFor(() => expect(reads).toEqual({ space: 1, profile: 1 }));
      expect(screen.queryByLabelText('Name')).toBeNull();
      expect(screen.queryByRole('button', { name: 'Add HTTP MCP server' })).toBeNull();
      const [first, second] = order === 'Space first' ? [freshSpace, freshProfile] : [freshProfile, freshSpace];
      first.release();
      await waitFor(() => expect(client.isFetching()).toBe(1));
      expect(screen.queryByLabelText('Name')).toBeNull();
      second.release();
      expect(await screen.findByLabelText('Name')).toHaveValue(draft);
      expect(reads).toEqual({ space: 1, profile: 1 });
      expect(screen.getByLabelText('Remote URL')).toHaveValue(formatChanges ? '' : 'incomplete-url');
      expect(screen.getByLabelText('Auth')).toHaveValue(formatChanges ? 'none' : 'header');
      expect(history.location.pathname).toBe('/app/servers/new');
      expect(writes).toEqual([]);
    } finally {
      freshSpace.release();
      freshProfile.release();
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
    const mounted = watchMountedNames();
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
      expect(new Set(mounted.names)).toEqual(new Set([expectedName]));
      await user.type(screen.getByLabelText('Name'), ' updated');
      expect(screen.getByLabelText('Name')).toHaveValue(`${expectedName} updated`);
      expect(writes).toEqual([]);
    } finally {
      mounted.disconnect();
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

  it.each([true, false])('ignores late prior-owner reads across a response format change (initial legacy=%s)', async legacy => {
    const { client, writes } = await openDraft({ legacy });
    const stale = holdResponse();
    let staleReads = 0;
    let staleResponses = 0;
    try {
      server.use(
        http.get('/api/space', async () => {
          staleReads++;
          await stale.pending;
          staleResponses++;
          return HttpResponse.json(space(legacy ? null : ownerA));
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
        http.get('/api/space', () => HttpResponse.json(space(legacy ? ownerB : null, 'replacement-space'))),
        http.get('/api/auth/me', () => profile(ownerB)),
      );
      restoreTab();
      expect(await screen.findByLabelText('Name')).toHaveValue('');
      expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.id.value).toBe('replacement-space');
      await act(async () => { stale.release(); await stale.pending; });
      await waitFor(() => expect(staleResponses).toBe(2));
      await waitFor(() => expect(client.isFetching()).toBe(0));
      expect(screen.getByLabelText('Name')).toHaveValue('');
      expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.id.value).toBe('replacement-space');
      expect(writes).toEqual([]);
    } finally {
      stale.release();
    }
  });

  it('forgets the name when the form closes during a response format change', async () => {
    const { user, client, history, writes } = await openDraft();
    const freshProfile = holdResponse();
    try {
      server.use(
        http.get('/api/space', () => HttpResponse.json(space(null))),
        http.get('/api/auth/me', async () => {
          await freshProfile.pending;
          return profile();
        }),
      );
      restoreTab();
      await waitFor(() => expect(client.getQueryData<SpaceDto>(queryKeys.space.all)?.viewerId).toBeUndefined());
      expect(screen.queryByLabelText('Name')).toBeNull();
      await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Close' }));
      await waitFor(() => expect(history.location.pathname).toBe('/app/servers'));
      freshProfile.release();
      await waitFor(() => expect(client.isFetching()).toBe(0));
      await user.click(screen.getByRole('link', { name: 'Add HTTP MCP server' }));
      expect(await screen.findByLabelText('Name')).toHaveValue('');
      expect(writes).toEqual([]);
    } finally {
      freshProfile.release();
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
