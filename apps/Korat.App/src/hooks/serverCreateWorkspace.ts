import { createContext, useCallback, useEffect, useLayoutEffect, useState } from 'react';
import { matchQuery, useQueryClient, type QueryState, type QueryClient } from '@tanstack/react-query';
import { ApiError, getIdValue } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import type { MeDto, SpaceDto } from '@/types/api';
import type { PersonalRevokeReceiptGate } from '@/hooks/personalWorkspace';

export const ServerCreateWorkspace = createContext<{
  available: boolean;
  fetching: boolean;
  pending: boolean;
  profileFailed: boolean;
  retrying: boolean;
  awaitingRecovery: boolean;
  retry: () => void;
  scope?: string;
  formResetCount: number;
  displayName: string;
  setDisplayName: (name: string) => void;
}>({
  available: false, fetching: false, pending: true, profileFailed: false,
  retrying: false, awaitingRecovery: false, retry: () => undefined,
  formResetCount: 0, displayName: '', setDisplayName: () => undefined,
});

/** Write results belong to the authenticated viewer and Space that submitted them. */
export function isCurrentServerWorkspace(client: QueryClient, scope?: string): boolean {
  const me = client.getQueryState<MeDto>(queryKeys.auth.me());
  const space = client.getQueryState<SpaceDto>(queryKeys.space.all);
  if (!scope || me?.status !== 'success' || space?.status !== 'success' || !me.data || !space.data) return false;
  if (space.data.viewerId !== undefined && space.data.viewerId !== me.data.userId) return false;
  return scope === JSON.stringify([me.data.userId, getIdValue(space.data.id)]);
}

/**
 * During a paired recheck both old query values can still look successful. Deliver
 * an edit result only after the shell has confirmed that pair, and only to its owner.
 */
export function deliverServerResult(
  gate: PersonalRevokeReceiptGate | null, isCurrent: () => boolean, deliver: () => void, unavailable?: () => void,
): () => void {
  if (gate?.availability === 'restoring') {
    const unsubscribe = gate.subscribe((availability) => {
      if (availability === 'restoring') return;
      unsubscribe();
      if (availability === 'ready' && isCurrent()) deliver();
      else unavailable?.();
    });
    return unsubscribe;
  }
  if (gate?.availability === 'ready' && isCurrent()) deliver();
  else unavailable?.();
  return () => {};
}

type DraftSession = {
  formPath: string;
  lifetime: symbol;
  shellKey?: string;
  scope?: string;
  displayName: string;
  formResetCount: number;
  outage?: { available: boolean; confirmedReads: number };
  request?: Promise<unknown>;
  latestPair?: Promise<unknown>;
  confirmedReads: number;
  confirmedSpaceRead?: number;
};

// A later scheduled poll can still be fetching when the slower half of a
// retry arrives. Keep the successful read unless another outage intervened.
function refreshed(before: QueryState | undefined, after: QueryState | undefined) {
  return after?.status === 'success' && after.fetchStatus !== 'paused'
    && after.dataUpdateCount > (before?.dataUpdateCount ?? 0)
    && after.errorUpdateCount === (before?.errorUpdateCount ?? 0);
}

/** Keeps the display name and its revalidation together across changes to
 * the shell's viewer key. Only a committed server form route owns a draft. */
export function useServerCreateDraftSession({
  formPath, available, fetching, pending, profileFailed, ownerId, spaceId, viewerId, refetch,
}: {
  formPath?: string;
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
  const active = !!formPath;
  const [session, setSession] = useState<DraftSession>();
  const scope = ownerId && spaceId && (viewerId === undefined || viewerId === ownerId)
    ? JSON.stringify([ownerId, spaceId]) : undefined;
  const shellKey = viewerId ?? spaceId;
  const displayName = active && session?.formPath === formPath && session.scope === scope ? session.displayName : '';
  const outage = session?.outage;
  const lifetime = session?.lifetime;
  const retrying = !!session?.request;
  const recovered = !!(session && outage && available && !pending && !fetching && !session.request
    && session.confirmedReads > outage.confirmedReads);

  if (!active) {
    if (session) setSession(undefined);
  } else if (session?.formPath !== formPath) {
    setSession({ formPath, lifetime: Symbol(), shellKey, scope, displayName: '', formResetCount: 0, confirmedReads: 0 });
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
      const spaceRead = client.getQueryState(queryKeys.space.all)?.dataUpdateCount;
      if (session.confirmedSpaceRead === undefined || session.confirmedSpaceRead !== spaceRead) {
        nextOutage = { available, confirmedReads: session.confirmedReads };
      }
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
      setSession(latest => latest ? {
        ...latest, displayName: '', lifetime: Symbol(), confirmedSpaceRead: undefined,
        latestPair: event.type === 'removed' ? undefined : latest.latestPair,
        formResetCount: latest.formResetCount + 1,
      } : latest);
    });
  }, [active, client]);

  function setDisplayName(displayName: string) {
    if (!scope || !lifetime) return;
    setSession(latest => latest?.lifetime === lifetime
      ? { ...latest, displayName }
      : latest);
  }

  const trackPairedRead = useCallback((
    pair: Promise<unknown>, previousSpace: QueryState | undefined, previousProfile: QueryState | undefined,
    retryRequest = false,
  ) => {
    if (!active || !lifetime) return;
    setSession(latest => latest?.lifetime === lifetime ? {
      ...latest, latestPair: pair, request: retryRequest ? pair : latest.request,
    } : latest);
    void pair.then(() => {
      const currentSpace = client.getQueryState(queryKeys.space.all);
      const currentProfile = client.getQueryState(queryKeys.auth.me());
      const confirmed = refreshed(previousSpace, currentSpace) && refreshed(previousProfile, currentProfile);
      setSession(latest => {
        if (!latest || (latest.latestPair !== pair && latest.request !== pair)) return latest;
        const provesCurrentPair = latest.latestPair === pair && confirmed;
        return {
          ...latest,
          latestPair: latest.latestPair === pair ? undefined : latest.latestPair,
          request: latest.request === pair ? undefined : latest.request,
          confirmedReads: latest.confirmedReads + Number(provesCurrentPair),
          confirmedSpaceRead: provesCurrentPair ? currentSpace?.dataUpdateCount : latest.confirmedSpaceRead,
        };
      });
    });
  }, [active, client, lifetime]);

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
    trackPairedRead(request, previousSpace, previousProfile, true);
  }, [active, client, lifetime, refetch, retrying, trackPairedRead]);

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
    awaitingRecovery, formResetCount: session?.formResetCount ?? 0, displayName, setDisplayName, trackPairedRead,
  };
}
