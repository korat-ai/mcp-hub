import { createFileRoute, Link, Outlet } from '@tanstack/react-router';
import { getLocale, useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { useEffect, useMemo } from 'react';
import { Server, Shield, Activity } from 'lucide-react';
import { Card } from '@/components/ui/card';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Skeleton } from '@/components/ui/skeleton';
import { EmptyState } from '@/components/domain/EmptyState';
import { ErrorState } from '@/components/domain/ErrorState';
import { DetailBack } from '@/components/domain/DetailBack';
import { DetailRow } from '@/components/domain/DetailRow';
import { MiniSection } from '@/components/domain/MiniSection';
import { MiniRow } from '@/components/domain/MiniRow';
import { EntityLink } from '@/components/domain/EntityLink';
import { ServerActions } from '@/components/domain/ServerActions';
import {
  ServerAvailabilityBadge, GrantStatusBadge, SessionStatusBadge,
} from '@/components/domain/StatusBadges';
import { useAtChildRoute } from '@/hooks/useAtChildRoute';
import { useSpace } from '@/hooks/useSpace';
import { useGrants } from '@/hooks/useGrants';
import { useSessions } from '@/hooks/useSessions';
import { useNow } from '@/hooks/useNow';
import { useDisableServer } from '@/hooks/useDisableServer';
import { useEnableServer } from '@/hooks/useEnableServer';
import { useDeleteServer } from '@/hooks/useDeleteServer';
import { useReconnectServer } from '@/hooks/useReconnectServer';
import { getIdValue } from '@/lib/api';
import { formatTimestamp, relativeFromNow } from '@/lib/time';
import { repeatedLabels, shortId } from '@/lib/format';
import { computeSkew, deriveServerAvailability } from '@/lib/presence';
import { toastReceipt } from '@/lib/toast';

export const Route = createFileRoute('/servers/$serverId')({
  component: ServerRoute,
  // Increment 2 (HTTP MCP OAuth, Task 6): the oauth callback redirect
  // (McpOAuthCallbackEndpoints.cs) lands the owner back here with
  // ?connected=true|false&reason=... — see the mount-effect toast below.
  // Both keys are OPTIONAL (explicit `?:` return type + omit-when-absent): a normal visit to this
  // route carries no such params, so search must NOT be required on navigation — otherwise every
  // other route linking to /servers/$serverId (servers.tsx, servers.new.tsx, nodes.$name.tsx)
  // fails to type-check for a missing `search` prop.
  validateSearch: (search: Record<string, unknown>): { connected?: boolean; reason?: string } => {
    const connected = search.connected === 'true' ? true : search.connected === 'false' ? false : undefined;
    const reason = typeof search.reason === 'string' ? search.reason : undefined;
    return {
      ...(connected !== undefined ? { connected } : {}),
      ...(reason !== undefined ? { reason } : {}),
    };
  },
});

/** Exported for test harness — allows mounting ServerDetailPage in a minimal router. */
export { ServerDetailPage };

function oauthFailureMessage(reason: string | undefined, t: typeof serversMessages.en) {
  switch (reason) {
    case 'expired_or_replayed':
    case 'superseded':
      return t.oauthExpired;
    case 'issuer_mismatch':
    case 'mismatch':
      return t.oauthProviderMismatch;
    case 'not_found':
    case 'not_oauth':
      return t.oauthServerUnavailable;
    case 'token_exchange_failed':
      return t.oauthExchangeFailed;
    default:
      return t.oauthRetry;
  }
}

const STATUS = {
  Published: 'published',
  Disabled: 'disabledStatus',
  Unavailable: 'unavailable',
  NeedsReauth: 'needsReauth',
} as const;

/** Editing replaces the detail page, so that a failed refresh there cannot take the form away. */
function ServerRoute() {
  return useAtChildRoute('/servers/$serverId/edit') ? <Outlet /> : <ServerDetailPage />;
}

function ServerDetailPage() {
  const t = useMessages(serversMessages);
  const { serverId } = Route.useParams();
  const space = useSpace();
  const grants = useGrants();
  const sessions = useSessions();
  const disable = useDisableServer();
  const enable = useEnableServer();
  const deleteSrv = useDeleteServer();
  const reconnect = useReconnectServer();
  const navigate = Route.useNavigate();

  const { connected, reason } = Route.useSearch();
  useEffect(() => {
    if (connected === undefined) return; // normal visit — no oauth-callback params to consume
    const receipt = serversMessages[getLocale()];
    if (connected === true) toastReceipt('good', receipt.serverConnected, receipt.oauthSucceeded);
    else toastReceipt('bad', receipt.connectionFailed, oauthFailureMessage(reason, receipt));
    // Consume the one-shot callback params: strip them (replace, no history entry) so a hard
    // refresh, a bookmarked/shared ?connected= link, or a StrictMode remount does NOT re-toast —
    // the URL no longer carries the trigger after this first run, making the effect idempotent
    // across mounts (the empty-deps array alone only suppresses re-render, not re-mount).
    navigate({ search: (prev) => ({ ...prev, connected: undefined, reason: undefined }), replace: true });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Single shared interval — mirrors servers.tsx / nodes.tsx.
  const nowMs = useNow(8_000);

  // Compute clock skew once per space fetch, not on every tick.
  const skewMs = useMemo(
    () => computeSkew(space.data?.serverTime),
     
    [space.data?.serverTime],
  );

  const sectionTitle = <h1 className="sr-only">{t.servers}</h1>;
  if (space.isPaused) return <>{sectionTitle}<ErrorState message={t.offlineNotice} onRetry={() => void space.refetch()} /></>;

  if (space.isPending) {
    return (
      <div className="flex flex-col gap-4">
        {sectionTitle}
        <Skeleton className="h-4 w-20" />
        <Skeleton className="h-8 w-48" />
        <Skeleton className="h-36 w-full" />
      </div>
    );
  }

  if (space.isError) {
    return (
      <>
        {sectionTitle}
        <ErrorState message={t.loadDetailFailed} onRetry={() => space.refetch()} />
      </>
    );
  }

  const server = space.data.mcpServers.find((m) => getIdValue(m.id) === serverId);

  if (!server) {
    return (
      <div className="flex flex-col gap-4">
        {sectionTitle}
        <DetailBack to="/servers" label={t.servers} />
        <EmptyState
          icon={Server}
          title={t.notFound}
          hint={t.notFoundHint}
        />
      </div>
    );
  }

  const { presenceStaleSeconds } = space.data;
  // Increment 1 (HTTP MCP direct-to-Space): null for http_cloud (no publisher node exists at
  // all) — guard before unwrapping (Task-6-gate HIGH fix; getIdValue(null) throws).
  const publisherNodeId = server.publisherNodeId ? getIdValue(server.publisherNodeId) : null;
  const availability = deriveServerAvailability(
    server.status,
    server.isAsserted ?? true,
    server.publisherNodeStatus,
    server.publisherNodeLastSeenAt,
    presenceStaleSeconds,
    skewMs,
    nowMs,
    server.transport,
  );
  const serverNowMs = nowMs - skewMs;

  const serverGrants = grants.isSuccess && !grants.isPaused
    ? grants.data.filter((g) => getIdValue(g.mcpServerId) === serverId) : [];
  const sameNames = repeatedLabels(serverGrants.map((g) => {
    const id = getIdValue(g.consumerId);
    return { id, label: g.agentName ?? shortId(id) };
  }));
  const serverSessions = sessions.isSuccess && !sessions.isPaused
    ? sessions.data.filter((s) => getIdValue(s.mcpServerId) === serverId) : [];

  return (
    <div className="flex flex-col gap-5">
      <DetailBack to="/servers" label={t.servers} />

      <div className="flex items-center gap-3 flex-wrap">
        <h1 className="text-2xl font-semibold tracking-tight">{server.displayName}</h1>
        <ServerAvailabilityBadge availability={availability} />
        <div className="flex-1" />
        {server.transport === 'http_cloud' && (
          <Button asChild variant="outline" size="sm">
            <Link to="/servers/$serverId/edit" params={{ serverId }}>{t.edit}</Link>
          </Button>
        )}
        <ServerActions
          serverId={serverId}
          displayName={server.displayName}
          availability={availability}
          disable={disable}
          enable={enable}
          deleteSrv={deleteSrv}
          reconnect={reconnect}
          deletable={server.transport === 'http_cloud'}
          onDeleted={() => void navigate({ to: '/servers' })}
        />
      </div>

      <Card className="px-4 py-1">
        <DetailRow
          label={t.publisherRuntime}
          value={(
            server.transport === 'http_cloud' || publisherNodeId === null ? (
              // Finding 16, M5 / spec §11 decision 3: disclosed, always — no publisher node to
              // link to (there is none).
              <Badge
                variant="outline"
                className="h-auto shrink whitespace-normal"
                title={t.cloudTerminatedHint}
              >
                {t.cloudTerminated}
              </Badge>
            ) : (
              <EntityLink
                name={server.publisherNodeName ?? undefined}
                rawId={publisherNodeId}
                to="/nodes/$name"
                params={{ name: publisherNodeId }}
              />
            )
          )}
        />
        <DetailRow label={t.status} value={t[STATUS[server.status]]} mono />
        <DetailRow label={t.lastSeen} value={relativeFromNow(server.lastSeenAt, serverNowMs)} mono />
      </Card>

      <MiniSection icon={Shield} title={t.permissions} count={serverGrants.length}>
        <Card className="overflow-hidden p-0">
          {grants.isPaused ? (
            <div role="status" className="px-4 py-4 text-center text-xs text-muted-foreground">{t.offlineNotice}</div>
          ) : grants.isPending ? (
            <div className="px-4 py-4 text-center text-xs text-muted-foreground">{t.permissionsLoading}</div>
          ) : grants.isError ? (
            <div className="px-4 py-4 text-center text-xs text-destructive">{t.permissionsFailed}</div>
          ) : serverGrants.length === 0 ? (
            <div className="px-4 py-4 text-center text-xs text-muted-foreground">
              {t.permissionsEmpty}
            </div>
          ) : (
            serverGrants.map((g) => {
              const agentId = getIdValue(g.consumerId);
              return (
                <MiniRow key={getIdValue(g.id)}>
                  <EntityLink
                    name={g.agentName}
                    rawId={agentId}
                    showId={g.agentName !== undefined && sameNames.has(g.agentName)}
                    to="/grants"
                    search={{ agent: agentId }}
                  />
                  <div className="flex-1" />
                  <GrantStatusBadge status={g.status} />
                  <span className="font-mono text-xs text-muted-foreground">
                    {formatTimestamp(g.approvedAt)}
                  </span>
                </MiniRow>
              );
            })
          )}
        </Card>
      </MiniSection>

      <MiniSection icon={Activity} title={t.sessions} count={serverSessions.length}>
        <Card className="overflow-hidden p-0">
          {sessions.isPaused ? (
            <div role="status" className="px-4 py-4 text-center text-xs text-muted-foreground">{t.offlineNotice}</div>
          ) : sessions.isPending ? (
            <div className="px-4 py-4 text-center text-xs text-muted-foreground">{t.sessionsLoading}</div>
          ) : sessions.isError ? (
            <div className="px-4 py-4 text-center text-xs text-destructive">{t.sessionsFailed}</div>
          ) : serverSessions.length === 0 ? (
            <div className="px-4 py-4 text-center text-xs text-muted-foreground">
              {t.sessionsEmpty}
            </div>
          ) : (
            serverSessions.map((s) => {
              const sessionId = getIdValue(s.id);
              const agentId = getIdValue(s.consumerId);
              return (
                <MiniRow key={sessionId}>
                  <code className="font-mono text-xs text-foreground">{shortId(sessionId)}</code>
                  <EntityLink
                    name={s.agentName}
                    rawId={agentId}
                    to={s.agentName ? '/grants' : undefined}
                    search={s.agentName ? { agent: agentId } : undefined}
                  />
                  <div className="flex-1" />
                  <SessionStatusBadge status={s.effectiveStatus} />
                  <span className="font-mono text-xs text-muted-foreground">
                    {formatTimestamp(s.startedAt)}
                  </span>
                </MiniRow>
              );
            })
          )}
        </Card>
      </MiniSection>
    </div>
  );
}
