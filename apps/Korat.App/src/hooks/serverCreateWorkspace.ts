import { createContext, useCallback, useEffect, useLayoutEffect, useState } from 'react';
import { matchQuery, useQueryClient, type QueryState } from '@tanstack/react-query';
import { ApiError } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';

export const ServerCreateWorkspace = createContext<{
  available: boolean;
  fetching: boolean;
  pending: boolean;
  profileFailed: boolean;
  retrying: boolean;
  awaitingRecovery: boolean;
  retry: () => void;
  scope?: string;
  displayName: string;
  setDisplayName: (name: string) => void;
}>({
  available: false, fetching: false, pending: true, profileFailed: false,
  retrying: false, awaitingRecovery: false, retry: () => undefined,
  displayName: '', setDisplayName: () => undefined,
});

type DraftSession = {
  lifetime: symbol;
  shellKey?: string;
  scope?: string;
  displayName: string;
  outage?: { available: boolean; confirmedReads: number };
  request?: Promise<unknown>;
  confirmedReads: number;
};

// A later scheduled poll can still be fetching when the slower half of a
// retry arrives. Keep the successful read unless another outage intervened.
function refreshed(before: QueryState | undefined, after: QueryState | undefined) {
  return after?.status === 'success' && after.fetchStatus !== 'paused'
    && after.dataUpdateCount > (before?.dataUpdateCount ?? 0)
    && after.errorUpdateCount === (before?.errorUpdateCount ?? 0);
}

/** Keeps the display name and its revalidation together across changes to
 * the shell's viewer key. Only the committed new-server route owns a draft. */
export function useServerCreateDraftSession({
  active, available, fetching, pending, profileFailed, ownerId, spaceId, viewerId, refetch,
}: {
  active: boolean;
  available: boolean;
  fetching: boolean;
  pending: boolean;
  profileFailed: boolean;
  ownerId?: string;
  spaceId?: string;
  viewerId?: string;
  refetch: () => Promise<unknown>;
}) {
  const client = useQueryClient();
  const [session, setSession] = useState<DraftSession>();
  const scope = ownerId && spaceId && (viewerId === undefined || viewerId === ownerId)
    ? JSON.stringify([ownerId, spaceId]) : undefined;
  const shellKey = viewerId ?? spaceId;
  const displayName = active && session?.scope === scope ? session?.displayName ?? '' : '';
  const outage = session?.outage;
  const lifetime = session?.lifetime;
  const retrying = !!session?.request;
  const recovered = !!(session && outage && available && !pending && !fetching && !session.request
    && session.confirmedReads > outage.confirmedReads);

  if (!active) {
    if (session) setSession(undefined);
  } else if (!session) {
    setSession({ lifetime: Symbol(), shellKey, scope, displayName: '', confirmedReads: 0 });
  } else {
    let nextOutage = outage;
    if (!available && (spaceId !== undefined || outage) && outage?.available !== false) {
      nextOutage = { available: false, confirmedReads: session.confirmedReads };
    } else if (recovered) {
      nextOutage = undefined;
    } else if (available && outage?.available === false) {
      nextOutage = { ...outage, available: true };
    } else if (!outage && displayName && session.shellKey !== shellKey) {
      // A successful Space-only poll can change formats. A cached profile
      // cannot certify reattaching the draft to the remounted form.
      nextOutage = { available, confirmedReads: session.confirmedReads };
    }
    if (nextOutage !== outage || session.shellKey !== shellKey || session.scope !== scope) {
      setSession({
        ...session, displayName, outage: nextOutage, shellKey, scope,
        lifetime: session.scope === scope ? session.lifetime : Symbol(),
      });
    }
  }

  useLayoutEffect(() => {
    if (!active) return;
    const spaceKey = queryKeys.space.all;
    const profileKey = queryKeys.auth.me();
    return client.getQueryCache().subscribe(event => {
      // React Query reports an individual failed attempt before retrying.
      // An automatic success can otherwise hide that the session expired.
      const error = event.type === 'updated' && (event.action.type === 'failed' || event.action.type === 'error')
        ? event.action.error : undefined;
      const ended = event.type === 'removed' || (error instanceof ApiError && error.status === 401);
      if (!ended || !(matchQuery({ queryKey: spaceKey, exact: true }, event.query)
        || matchQuery({ queryKey: profileKey, exact: true }, event.query))) return;
      setSession(latest => latest?.displayName ? { ...latest, displayName: '', lifetime: Symbol() } : latest);
    });
  }, [active, client]);

  function setDisplayName(displayName: string) {
    if (!scope || !lifetime) return;
    setSession(latest => latest?.lifetime === lifetime
      ? { ...latest, displayName }
      : latest);
  }

  const retry = useCallback(() => {
    if (!active || !lifetime || retrying) return;
    const spaceKey = queryKeys.space.all;
    const profileKey = queryKeys.auth.me();
    const previousSpace = client.getQueryState(spaceKey);
    const previousProfile = client.getQueryState(profileKey);
    const request = Promise.all([
      refetch(),
      client.refetchQueries({ queryKey: profileKey, exact: true }),
    ]);
    setSession(latest => latest?.lifetime === lifetime ? { ...latest, request } : latest);
    void request.then(() => {
      const confirmed = refreshed(previousSpace, client.getQueryState(spaceKey))
        && refreshed(previousProfile, client.getQueryState(profileKey));
      setSession(latest => latest?.request === request
        ? { ...latest, request: undefined, confirmedReads: latest.confirmedReads + Number(confirmed) }
        : latest);
    });
  }, [active, client, lifetime, refetch, retrying]);

  const awaitingRecovery = !!outage && !recovered;
  const needsRecheck = awaitingRecovery && available && !pending && !fetching && !retrying;
  useEffect(() => {
    if (!needsRecheck) return;
    let current = true;
    queueMicrotask(() => { if (current) retry(); });
    return () => { current = false; };
  }, [needsRecheck, retry]);

  return {
    available, fetching, pending, profileFailed, scope, retry, retrying,
    awaitingRecovery, displayName, setDisplayName,
  };
}
