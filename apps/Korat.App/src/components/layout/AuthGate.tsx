import type { ReactNode } from 'react';
import { useEffect, useLayoutEffect, useState } from 'react';
import { useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import { accessMessages } from '@/i18n/access';
import { Button } from '@/components/ui/button';
import { onlineManager, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate, useRouter, useRouterState } from '@tanstack/react-router';
import { ApiError, getIdValue } from '@/lib/api';
import { resetViewerLists, spaceQueryOptions } from '@/lib/queries/space';
import { useMe } from '@/account/hooks';
import { queryKeys } from '@/lib/queryKeys';
import { Toaster } from '@/components/ui/sonner';
import { PersonalRevokeReceiptGate, PersonalRevokeReceipts, PersonalWorkspacePending } from '@/hooks/personalWorkspace';
import { ServerCreateWorkspace, useServerCreateDraftSession } from '@/hooks/serverCreateWorkspace';

const PRIVATE_RETURN_PARAMS = new Set([
  'token', 'code', 'invite', 'state', 'access_token', 'refresh_token', 'id_token',
  'client_secret', 'code_verifier', 'returnurl',
]);

function signInReturnUrl(pathname: string, searchStr: string): string {
  if (!pathname.startsWith('/app/')) return '/app/';

  const search = new URLSearchParams(searchStr);
  for (const name of new Set(search.keys())) {
    if (PRIVATE_RETURN_PARAMS.has(name.toLowerCase())) search.delete(name);
  }
  const query = search.toString();
  return query ? `${pathname}?${query}` : pathname;
}

/**
 * Owns the canonical /api/space polling query and redirects to /signin on 401.
 * Other shell components (AuthBanner, SyncIndicator) read from this cache
 * passively.
 *
 * Note: useSpace() reads the same query key via shared spaceQueryOptions()
 * — tanstack-query de-duplicates concurrent observers.
 */
export function AuthGate({ children }: { children: ReactNode }) {
  const client = useQueryClient();
  const { data, error, isFetched, isLoading, isPaused, fetchStatus, refetch } = useQuery(spaceQueryOptions());
  const viewerId = data?.viewerId;
  const profile = useMe(data !== undefined);
  const { refetch: readProfile } = profile;
  const userId = profile.data?.userId;
  const mismatch = viewerId !== undefined && viewerId !== userId;
  const access = useMessages(accessMessages);
  const text = useMessages(shell);
  const navigate = useNavigate();
  const router = useRouter();
  const location = useRouterState({ select: (s) => s.location });
  const serverFormPath = useRouterState({ select: s => s.matches.find(match =>
    match.routeId === '/servers/new' || match.routeId === '/servers/$serverId/edit')?.pathname });
  const decisionPage = location.pathname === '/' || location.pathname.startsWith('/approve/');
  const [restoration, setRestoration] = useState<{ pending?: Promise<unknown>; settled?: boolean }>({});
  const restoring = restoration.pending;
  const [receiptGate] = useState(() => new PersonalRevokeReceiptGate());

  // Multiple invalidations can replace a refresh and settle its original
  // promise before the newest reads finish. Keep the mark until both are idle.
  if (restoration.settled && fetchStatus === 'idle' && profile.fetchStatus === 'idle') {
    setRestoration(latest => latest === restoration ? {} : latest);
  }

  const is401 = error instanceof ApiError && error.status === 401;
  const atSignIn =
    location.pathname === '/signin' || location.pathname.startsWith('/signin/');
  const pending = !!restoring || !!error || isPaused || !profile.isSuccess || profile.isPaused;
  const serverCreateWorkspace = useServerCreateDraftSession({
    formPath: is401 || atSignIn ? undefined : serverFormPath,
    available: !isPaused && !error && data !== undefined,
    fetching: fetchStatus !== 'idle' || profile.fetchStatus !== 'idle',
    pending, profileFailed: profile.isError, ownerId: userId,
    spaceId: data?.id ? getIdValue(data.id) : undefined, viewerId, refetch,
  });
  const { trackPairedRead } = serverCreateWorkspace;

  // A poll can observe the next account before the profile refresh. Hide the
  // entire shell (including navigation counts) and reconcile once per pair.
  useEffect(() => {
    if (mismatch && userId !== undefined) {
      void readProfile({ cancelRefetch: false });
    }
  }, [mismatch, viewerId, userId, readProfile]);

  // Rebind before paint so a tab event uses the committed decision page and
  // restoration state. Personal summaries are also visible in navigation.
  useLayoutEffect(() => {
    function recheck() {
      const space = { queryKey: queryKeys.space.all, exact: true };
      const current = client.getQueryState(space.queryKey);
      if (!current || (current.data === undefined && current.fetchStatus === 'idle')) return;
      const me = { queryKey: queryKeys.auth.me(), exact: true };
      const identity = client.getQueryState(me.queryKey);
      const decisionPair = decisionPage && current.status === 'success' && identity?.status === 'success';
      if (current.data !== undefined) {
        receiptGate.setAvailability('restoring');
        let pending: Promise<unknown>;
        if (decisionPair && !restoring) {
          // Clear the actionable pair synchronously, before React repaints.
          // The receipt gate still belongs to this shell during the recheck.
          pending = Promise.all([client.resetQueries(me), client.resetQueries(space)]);
        } else {
          // Keep same-owner form drafts and either read's Retry button mounted.
          // During restoration decision pages are already hidden.
          void client.cancelQueries(me);
          // Observer refetches wait for a paused read to resume. Bulk refetch
          // resolves as soon as a read is paused, before either reply arrives.
          pending = Promise.all([refetch(), readProfile()]);
          trackPairedRead(pending, current, identity);
        }
        setRestoration({ pending });
        void pending.then(() => setRestoration(latest => latest.pending === pending ? { pending, settled: true } : latest));
        if (decisionPair) resetViewerLists(client);
        return;
      }
      void client.resetQueries(me);
      // A first read or retry can predate the tab switch. Cancel it explicitly
      // before refetching, preserving the focused Retry button after an error.
      void client.cancelQueries(space);
      void client.refetchQueries(space);
      resetViewerLists(client);
    }
    function onVisibility() {
      if (document.visibilityState === 'visible') recheck();
    }
    function onRestore(event: PageTransitionEvent) {
      if (event.persisted) recheck();
    }
    const unsubscribe = onlineManager.subscribe(online => {
      // A paused Space poll can resume without any tab visibility event.
      // A first read with no cached workspace resumes on its own.
      if (online && client.getQueryData(queryKeys.space.all)) recheck();
    });
    document.addEventListener('visibilitychange', onVisibility);
    window.addEventListener('pageshow', onRestore);
    return () => {
      unsubscribe();
      document.removeEventListener('visibilitychange', onVisibility);
      window.removeEventListener('pageshow', onRestore);
    };
  }, [client, decisionPage, readProfile, refetch, receiptGate, restoring, trackPairedRead]);

  useEffect(() => {
    if (is401 && !atSignIn) {
      // History retains the browser path with the basepath. Router state strips
      // it for route matching, and sign-in returns only to the public app path.
      void navigate({
        to: '/signin',
        search: { returnUrl: signInReturnUrl(router.history.location.pathname, location.searchStr) },
        replace: true,
      });
    }
  }, [is401, atSignIn, navigate, router, location.pathname, location.searchStr]);

  const receiptsReady = data !== undefined && !mismatch && !pending;
  const receiptsRestoring = !!restoring && (!mismatch || userId === undefined) && !error && !isPaused
    && !profile.isError && !profile.isPaused;
  useEffect(() => {
    // Child effects have subscribed the mounted Toaster before this effect.
    receiptGate.setAvailability(receiptsReady ? 'ready' : receiptsRestoring ? 'restoring' : 'unavailable');
  }, [receiptGate, receiptsReady, receiptsRestoring, restoration]);
  useLayoutEffect(() => () => receiptGate.setAvailability('unavailable'), [receiptGate]);

  // On a cold offline visit, wait for the first read before mounting any
  // dependent queries. An already loaded workspace handles its own outages.
  const offline = isPaused || (mismatch && profile.isPaused);
  if (is401 || (!isFetched && data === undefined) || (mismatch && !profile.isFetched)
    || (restoring && decisionPage && profile.isSuccess && !error)) {
    return <main className="signin-main" role="status">{offline ? access.offline : text.loading}</main>;
  }
  // A poll clears the previous error while loading. Keep the same button
  // mounted and focusable until we have a workspace or must sign in.
  if (data === undefined || mismatch) {
    const busy = isLoading || (mismatch && profile.isFetching);
    const canRetry = !busy && !offline;
    return (
      <main className="signin-main">
        <div className="signin-result space-y-5" role="alert">
          <h1>{offline ? access.offline : busy ? text.loading : access.loadSpace}</h1>
          <Button
            type="button"
            aria-busy={busy}
            aria-disabled={!canRetry}
            onClick={() => {
              if (!canRetry) return;
              if (mismatch) void readProfile();
              void refetch();
            }}
          >
            {access.retry}
          </Button>
        </div>
      </main>
    );
  }
  return (
    <ServerCreateWorkspace.Provider value={serverCreateWorkspace}>
      <PersonalWorkspacePending.Provider key={viewerId ?? data.id?.value} value={pending}>
        <PersonalRevokeReceipts.Provider value={receiptGate}>
          {children}
          {!pending && <Toaster key={userId} position="bottom-right" />}
        </PersonalRevokeReceipts.Provider>
      </PersonalWorkspacePending.Provider>
    </ServerCreateWorkspace.Provider>
  );
}
