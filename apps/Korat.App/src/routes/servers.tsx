import { createFileRoute, Outlet, Link, useNavigate } from '@tanstack/react-router';
import { formatMessage, useLocale } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { registryMessages } from '@/i18n/registry';
import { statusMessages } from '@/i18n/status';
import { useCallback, useContext, useMemo, useState } from 'react';
import { useQueryClient, type QueryState } from '@tanstack/react-query';
import { queryKeys } from '@/lib/queryKeys';
import { PersonalWorkspacePending } from '@/hooks/personalWorkspace';
import { ServerCreateWorkspace } from '@/hooks/serverCreateWorkspace';
import { ChevronRight, Cloud, Info, Server, Plus, Terminal } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { EmptyState } from '@/components/domain/EmptyState';
import { ErrorState } from '@/components/domain/ErrorState';
import { AgentConnectCard } from '@/components/domain/AgentConnectCard';
import { ServerAvailabilityBadge, StatusBadge } from '@/components/domain/StatusBadges';
import { ServerActions } from '@/components/domain/ServerActions';
import { TableSkeleton } from '@/components/domain/TableSkeleton';
import { EntityLink } from '@/components/domain/EntityLink';
import { ActiveFilterChip } from '@/components/domain/ActiveFilterChip';
import { useSpace } from '@/hooks/useSpace';
import { useNow } from '@/hooks/useNow';
import { useDisableServer } from '@/hooks/useDisableServer';
import { useEnableServer } from '@/hooks/useEnableServer';
import { useDeleteServer } from '@/hooks/useDeleteServer';
import { useReconnectServer } from '@/hooks/useReconnectServer';
import { useAtChildRoute } from '@/hooks/useAtChildRoute';
import { getIdValue } from '@/lib/api';
import { spaceMcpEndpoint } from '@/lib/spaceMcpEndpoint';
import { shortId } from '@/lib/format';
import { rowClickProps } from '@/lib/a11y';
import { computeSkew, deriveServerAvailability } from '@/lib/presence';
import '@/styles/registry.css';

type ServersSearch = { node?: string; name?: string };

export const Route = createFileRoute('/servers')({
  validateSearch: (s: Record<string, unknown>): ServersSearch => {
    const out: ServersSearch = {};
    if (typeof s.node === 'string') out.node = s.node;
    if (typeof s.name === 'string') out.name = s.name;
    return out;
  },
  component: ServersPage,
});

function ServerAddActions({ locale }: { locale: ReturnType<typeof useLocale> }) {
  const copy = registryMessages[locale];
  return (
    <div className="registry-add-actions">
      <Button asChild variant="outline" className="registry-button">
        <Link to="/servers/new"><Plus aria-hidden="true" /> {copy.addHttp}</Link>
      </Button>
      <Button asChild className="registry-button">
        <Link to="/servers/how_to_add"><Plus aria-hidden="true" /> {copy.addLocal}</Link>
      </Button>
    </div>
  );
}

// A later scheduled poll can still be fetching when the slower half of a
// retry arrives. Keep the successful read unless another outage intervened.
// The dialog independently waits for any current poll to finish before use.
function refreshed(before: QueryState | undefined, after: QueryState | undefined) {
  return after?.status === 'success' && after.fetchStatus !== 'paused'
    && after.dataUpdateCount > (before?.dataUpdateCount ?? 0)
    && after.errorUpdateCount === (before?.errorUpdateCount ?? 0);
}

export function ServersPage() {
  const space = useSpace();
  // Read the shell's revalidation state in the component that observes Space.
  // When the shell releases its gate, both the list and the draft receive the
  // latest Space result from the same render, even if its notification lags.
  const pending = useContext(PersonalWorkspacePending);
  const atDetail = useAtChildRoute('/servers/$serverId');
  const atNew = useAtChildRoute('/servers/new');
  const unavailable = space.isPaused || space.isError || space.isPending;
  const client = useQueryClient();
  const { refetch } = space;
  const [workspaceRetry, setWorkspaceRetry] = useState<{
    request?: Promise<unknown>;
    confirmedReads: number;
  }>({ confirmedReads: 0 });
  const retryDraftWorkspace = useCallback(() => {
    const spaceKey = queryKeys.space.all;
    const profileKey = queryKeys.auth.me();
    const previousSpace = client.getQueryState(spaceKey);
    const previousProfile = client.getQueryState(profileKey);
    const request = Promise.all([
      refetch(),
      client.refetchQueries({ queryKey: profileKey, exact: true }),
    ]);
    setWorkspaceRetry(latest => ({ ...latest, request }));
    void request.then(() => {
      const confirmed = refreshed(previousSpace, client.getQueryState(spaceKey))
        && refreshed(previousProfile, client.getQueryState(profileKey));
      setWorkspaceRetry(latest => latest.request === request
        ? { confirmedReads: latest.confirmedReads + Number(confirmed) }
        : latest);
    });
  }, [client, refetch]);

  if (atDetail) return <Outlet />;

  // Keep the new-server route's draft mounted across failed/paused reads. Its
  // portalled dialog decides whether it can expose the form; the list's Retry
  // button must remain available while the workspace is unavailable.
  return (
    <div className="registry-page">
      <ServersList space={space} hideRequests={pending} onRetry={atNew ? retryDraftWorkspace : () => void refetch()} />
      <ServerCreateWorkspace.Provider value={{
        available: !unavailable,
        fetching: space.fetchStatus !== 'idle',
        retrying: !!workspaceRetry.request,
        confirmedReads: workspaceRetry.confirmedReads,
        retry: retryDraftWorkspace,
        spaceId: space.data ? getIdValue(space.data.id) : undefined,
        viewerId: space.data?.viewerId,
      }}>
        {(atNew || !unavailable) && <Outlet />}
      </ServerCreateWorkspace.Provider>
    </div>
  );
}

function ServersList({ space, hideRequests, onRetry }: {
  space: ReturnType<typeof useSpace>;
  hideRequests: boolean;
  onRetry: () => void;
}) {
  const locale = useLocale();
  const t = serversMessages[locale];
  const copy = registryMessages[locale];
  const statuses = statusMessages[locale];
  const disable = useDisableServer();
  const enable = useEnableServer();
  const deleteSrv = useDeleteServer();
  const reconnect = useReconnectServer();

  const { node: nodeFilter, name: nameFilter } = Route.useSearch();
  const navigate = useNavigate({ from: '/servers' });

  // Single shared interval — all rows re-evaluate on the same tick (mirrors nodes.tsx).
  const nowMs = useNow(8_000);
  const skewMs = useMemo(() => computeSkew(space.data?.serverTime), [space.data?.serverTime]);

  const title = <h1 className="registry-title">{copy.servers}</h1>;
  const heading = <header className="registry-header">{title}<ServerAddActions locale={locale} /></header>;

  if (space.isPaused || space.isError || space.isPending) {
    return (
      <>
        {title}
        {space.isPaused ? <ErrorState message={t.offlineNotice} onRetry={onRetry} />
          : space.isPending ? <TableSkeleton headers={[copy.serverColumn, t.status]} />
          : <ErrorState message={t.loadListFailed} onRetry={onRetry} />}
      </>
    );
  }

  const endpoint = spaceMcpEndpoint(window.location.origin, getIdValue(space.data.id));
  const connectCard = <div className="registry-connect"><AgentConnectCard endpoint={endpoint} /></div>;

  if (space.data.mcpServers.length === 0) {
    return (
      <>
        {heading}
        <EmptyState
          icon={Server}
          title={t.empty}
          hint={formatMessage(t.emptyHint, { command: 'korat mcp add <name> --command "..."' })}
        />
        {connectCard}
      </>
    );
  }

  const { presenceStaleSeconds } = space.data;

  // Both URL filter dimensions combine (AND). Cloud servers have no publisher node.
  const filteredServers = space.data.mcpServers.filter((m) =>
    (!nodeFilter || (m.publisherNodeId != null && getIdValue(m.publisherNodeId) === nodeFilter)) &&
    (!nameFilter || getIdValue(m.id) === nameFilter),
  );

  const nodeChipLabel = nodeFilter
    ? (space.data.mcpServers.find((m) => m.publisherNodeId != null && getIdValue(m.publisherNodeId) === nodeFilter)
      ?.publisherNodeName ?? shortId(nodeFilter))
    : undefined;
  const nameChipLabel = nameFilter
    ? (space.data.mcpServers.find((m) => getIdValue(m.id) === nameFilter)?.displayName ?? shortId(nameFilter))
    : undefined;

  const count = filteredServers.length;
  const countForms = { one: t.countOne, few: t.countFew, many: t.countMany, other: t.countOther };
  const plural = new Intl.PluralRules(locale).select(count);
  const countMessage = plural === 'one' || plural === 'few' || plural === 'many' ? countForms[plural] : countForms.other;

  return (
    <>
      {heading}
      <div className="registry-filter-bar">
        <div className="registry-filters">
          {nodeFilter && nodeChipLabel !== undefined && (
            <ActiveFilterChip
              label={nodeChipLabel}
              dimension={t.runtime}
              onClear={() => navigate({ search: (p) => ({ ...p, node: undefined }) })}
            />
          )}
          {nameFilter && nameChipLabel !== undefined && (
            <ActiveFilterChip
              label={nameChipLabel}
              dimension={t.server}
              onClear={() => navigate({ search: (p) => ({ ...p, name: undefined }) })}
            />
          )}
        </div>
        <span className="registry-count">
          {formatMessage(countMessage, { count: new Intl.NumberFormat(locale).format(count) })}
        </span>
      </div>

      {filteredServers.length === 0 && (nodeFilter || nameFilter) ? (
        <EmptyState
          icon={Server}
          title={t.noMatch}
          hint={nodeFilter
            ? formatMessage(t.noPublisherMatch, { name: nodeChipLabel ?? nodeFilter })
            : formatMessage(t.noNameMatch, { name: nameChipLabel ?? nameFilter ?? '' })}
        />
      ) : (
        <>
          <table className="registry-table registry-server-table" role="table" aria-label={copy.servers}>
            <thead role="rowgroup">
              <tr role="row">
                <th className="registry-identity" role="columnheader" scope="col">{copy.serverColumn}</th>
                <th className="registry-state" role="columnheader" scope="col">{t.status}</th>
                <th className="registry-controls" role="columnheader" scope="col" />
              </tr>
            </thead>
            <tbody role="rowgroup">
              {filteredServers.map((m) => {
                const serverId = getIdValue(m.id);
                const publisherNodeId = m.publisherNodeId ? getIdValue(m.publisherNodeId) : null;
                const cloud = m.transport === 'http_cloud' || publisherNodeId === null;
                const Icon = cloud ? Cloud : Terminal;
                const availability = deriveServerAvailability(
                  m.status, m.isAsserted ?? true, m.publisherNodeStatus, m.publisherNodeLastSeenAt,
                  presenceStaleSeconds, skewMs, nowMs, m.transport,
                );
                const pending = hideRequests ? [] : space.data.pendingAccessRequests.filter((r) =>
                  r.status === 'Pending' && getIdValue(r.mcpServerId) === serverId,
                );
                return (
                  <tr key={serverId} role="row" {...rowClickProps(() => navigate({ to: '/servers/$serverId', params: { serverId } }))}>
                    <td className="registry-identity" role="cell">
                      <div className="registry-server-main">
                        <span className="registry-glyph"><Icon aria-hidden="true" /></span>
                        <div className="registry-entity">
                          <span onClick={(e) => e.stopPropagation()}>
                            <EntityLink name={m.displayName} rawId={serverId} to="/grants"
                              search={{ server: serverId }} className="registry-entity-name" />
                          </span>
                          <div className="registry-meta">
                            {cloud ? <>{m.transport === 'http_cloud' && <><span>HTTP</span> · </>}<span title={t.cloudTerminatedHint}>{t.cloudTerminated}</span></>
                              : <>{m.transport && <><span>{m.transport === 'Stdio' ? 'stdio' : m.transport}</span> · </>}<span onClick={(e) => e.stopPropagation()}>
                                <EntityLink name={m.publisherNodeName ?? undefined} rawId={publisherNodeId}
                                  to="/nodes/$name" params={{ name: publisherNodeId }} />
                              </span></>}
                          </div>
                        </div>
                      </div>
                      {pending.map((request) => {
                        const requestId = getIdValue(request.id);
                        return (
                          <div key={requestId} className="registry-request" onClick={(e) => e.stopPropagation()}>
                            <span>{formatMessage(copy.pendingRequest, { name: request.consumerDisplayName ?? shortId(getIdValue(request.consumerId)) })}</span>
                            <Link to="/approve/$requestId" params={{ requestId }}>{copy.reviewRequest}<ChevronRight aria-hidden="true" /></Link>
                          </div>
                        );
                      })}
                    </td>
                    <td className="registry-state" role="cell">
                      <span className="registry-status" data-status={availability}>
                        {cloud && (availability === 'Available' || availability === 'Unavailable') ? (
                          <StatusBadge tone={availability === 'Available' ? 'good' : 'warn'}
                            label={statuses[`availability${availability}`]}
                            tooltip={availability === 'Available' ? copy.cloudAvailableHint : copy.cloudUnavailableHint} />
                        ) : <ServerAvailabilityBadge availability={availability} />}
                      </span>
                    </td>
                    <td className="registry-controls" role="cell" onClick={(e) => e.stopPropagation()}>
                      <div className="registry-row-actions">
                        <ServerActions serverId={serverId} displayName={m.displayName} availability={availability}
                          disable={disable} enable={enable} deleteSrv={deleteSrv} reconnect={reconnect} />
                        <Button asChild variant="ghost" className="registry-chevron" size="icon-sm">
                          <Link to="/servers/$serverId" params={{ serverId }}
                            aria-label={formatMessage(t.viewDetails, { name: m.displayName })}>
                            <ChevronRight aria-hidden="true" />
                          </Link>
                        </Button>
                      </div>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
          <p className="registry-hint"><Info aria-hidden="true" />{copy.serverHint}</p>
        </>
      )}
      {connectCard}
    </>
  );
}
