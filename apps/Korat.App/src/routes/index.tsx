import { useMessages, useLocale, formatMessage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { overviewMessages } from '@/i18n/overview';
import { shell } from '@/i18n/shell';
import { createFileRoute, Link } from '@tanstack/react-router';
import { useMemo, type ReactNode } from 'react';
import { Activity, ChevronRight, ChevronDown, KeyRound, Plug, WifiOff, Server, type LucideIcon } from 'lucide-react';
import { Skeleton } from '@/components/ui/skeleton';
import { Button } from '@/components/ui/button';
import { ErrorState } from '@/components/domain/ErrorState';
import { AccessRequestCard } from '@/components/domain/AccessRequestCard';
import { OnboardingEmptyState } from '@/components/domain/OnboardingEmptyState';
import { useSpace } from '@/hooks/useSpace';
import { useNow } from '@/hooks/useNow';
import { useGrants } from '@/hooks/useGrants';
import { useSessions } from '@/hooks/useSessions';
import { usePersonalDecision } from '@/hooks/usePersonalDecision';
import { usePendingRequests } from '@/hooks/usePendingRequests';
import { useReviewedRequest } from '@/hooks/useReviewedRequest';
import { useMe } from '@/account/hooks';
import { getIdValue } from '@/lib/api';
import { isOpenSession, shortId, visibleName } from '@/lib/format';
import { computeSkew, deriveServerAvailability, isNodeOnline, type ServerAvailability } from '@/lib/presence';
import { relativeFromNow } from '@/lib/time';
import type { AccessRequestSummaryDto, PendingAccessRequestDto } from '@/types/api';
import '@/styles/overview.css';

export const Route = createFileRoute('/')({
  component: Overview,
});

function SummaryRow({ label, value, sub, to, onClick }: {
  label: string;
  value: string | number;
  sub?: string | number;
  to?: '/nodes' | '/servers' | '/grants' | '/sessions';
  onClick?: () => void;
}) {
  const locale = useLocale();
  const body = (
    <>
      <span className="overview-row-text">
        <strong>{label}</strong>
        {sub !== undefined && <small>{sub}</small>}
      </span>
      <span className="overview-summary-value">{typeof value === 'number' ? value.toLocaleString(locale) : value}</span>
      {onClick ? <ChevronDown aria-hidden="true" /> : <ChevronRight aria-hidden="true" />}
    </>
  );

  if (to) return <Link to={to} className="overview-row">{body}</Link>;
  return <button className="overview-row" type="button" onClick={onClick}>{body}</button>;
}

function TaskContent({ label, hint, icon: Icon }: { label: string; hint: string; icon: LucideIcon }) {
  return (
    <>
      <span className="overview-row-text"><strong>{label}</strong><small>{hint}</small></span>
      <Icon aria-hidden="true" />
    </>
  );
}

function statValue<TData>(
  query: { isPending: boolean; isError: boolean; data: TData | undefined },
  render: (data: TData) => string | number,
): string | number {
  if (query.isPending) return '—';
  if (query.isError) return '!';
  return query.data === undefined ? '—' : render(query.data);
}

/** Find identical display labels that refer to different identities. IDs are shown only
 * where the current overview data reveals an ambiguity. */
function repeatedLabels(entries: { label: string; id: string }[], normalize: (text: string) => string = visibleName) {
  const first = new Map<string, string>();
  const repeated = new Set<string>();
  for (const { label: raw, id } of entries) {
    const label = normalize(raw);
    const other = first.get(label);
    if (other !== undefined && other !== id) repeated.add(label);
    else first.set(label, id);
  }
  return (raw: string) => {
    const label = normalize(raw);
    return !label || repeated.has(label);
  };
}

function PendingRequest({ accountId, profileRefreshing, spaceId, request, nowMs, focused, spaceName, availability, showClientId, showServerId, showRequestId, current, currentFailed }: {
  accountId?: string;
  profileRefreshing: boolean;
  spaceId: string;
  request: AccessRequestSummaryDto;
  current?: PendingAccessRequestDto;
  currentFailed: boolean;
  nowMs: number;
  focused: boolean;
  spaceName: string;
  availability?: ServerAvailability;
  showClientId: boolean;
  showServerId: boolean;
  showRequestId: boolean;
}) {
  const requestId = getIdValue(request.id);
  const { decision, decide, reset, unavailable } = usePersonalDecision(accountId, spaceId, requestId);
  const { shown, changed, review } = useReviewedRequest(current, { error: decision?.error, reset });
  const agentId = getIdValue(request.consumerId);
  const serverId = getIdValue(request.mcpServerId);
  const agentLabel = request.consumerDisplayName ?? shortId(agentId);
  const serverLabel = request.mcpServerDisplayName || serverId;
  // Keep the toast receipt as distinguishable as the row that triggered it.
  const labels = {
    agentLabel: showClientId ? `${agentLabel} (${agentId})` : agentLabel,
    serverLabel: showServerId ? `${serverLabel} (${serverId})` : serverLabel,
  };
  // The overview and pending list refresh independently. Either can require
  // review. Keep the command details out of the overview when joining them.
  const cardRequest = {
    ...request,
    hasDefinitionChange: request.hasDefinitionChange || Boolean(current?.definitionChange),
    reapprovalReason: current?.reapprovalReason ?? request.reapprovalReason,
  };
  return (
    <AccessRequestCard request={cardRequest} nowMs={nowMs} focused={focused}
      spaceName={spaceName} serverAvailability={availability}
      showClientId={showClientId} showServerId={showServerId} showRequestId={showRequestId}
      onApprove={() => {
        if (current && !changed && !currentFailed) {
          void decide('approve', { ...labels, definitionDigest: shown?.definition?.digest });
        }
      }}
      definition={shown?.definition}
      definitionState={currentFailed ? 'failed' : current ? 'ready' : 'loading'}
      onReview={changed && current && decision?.status !== 'pending' ? review : undefined}
      onDeny={() => void decide('deny', labels)}
      disabled={unavailable || profileRefreshing}
      approvePending={decision?.status === 'pending' && decision.action === 'approve'}
      denyPending={decision?.status === 'pending' && decision.action === 'deny'}
      outcome={decision?.status === 'success' ? (decision.action === 'approve' ? 'approved' : 'denied') : undefined}
      failure={decision?.status === 'error' && !changed ? decision.action : undefined}
    />
  );
}

export function Overview() {
  const t = useMessages(accessMessages);
  const v = useMessages(overviewMessages);
  const title = <h1 className="sr-only">{useMessages(shell).overview}</h1>;
  const requests = useMessages(serviceRequestMessages);
  const locale = useLocale();
  const space = useSpace();
  const me = useMe();
  const nowMs = useNow(8_000);
  const grants = useGrants();
  const sessions = useSessions();
  const accountId = me.isSuccess && !me.isPaused ? me.data.userId : undefined;
  const activeSpace = space.isSuccess && !space.isPaused ? space.data : undefined;
  const pendingDetails = usePendingRequests(
    (activeSpace?.pendingAccessRequests ?? []).map(request => getIdValue(request.id)),
    accountId,
    activeSpace && getIdValue(activeSpace.id),
  );

  // Skew is stable between fetches — derive once per serverTime change.
  const skewMs = useMemo(() => computeSkew(space.data?.serverTime), [space.data?.serverTime]);

  // If Retry already belongs to the profile, keep that control mounted while
  // both reads pause. Do not reveal any cached Space summaries while offline.
  const retryingProfile = !me.isSuccess && me.isFetched && space.isSuccess && space.data.pendingAccessRequests.length > 0;
  if (space.isPaused && !retryingProfile) return <>{title}<ErrorState message={t.offline} onRetry={() => void space.refetch()} /></>;

  if (space.isPending) {
    return (
      <div className="overview-layout" aria-busy="true">
        {title}
        <div className="request-decision request-decision-focus space-y-5">
          <Skeleton className="h-5 w-1/3" />
          <Skeleton className="h-12 w-2/3" />
          <Skeleton className="h-16" />
          <Skeleton className="h-11 w-1/2" />
        </div>
        <div>{Array.from({ length: 4 }).map((_, i) => (
          <div className="overview-row" key={i}><Skeleton className="h-8 w-full" /></div>
        ))}</div>
      </div>
    );
  }

  if (space.isError) {
    return <>{title}<ErrorState message={t.loadSpace} onRetry={() => space.refetch()} /></>;
  }

  const s = space.data;
  const runtimes = s.nodes.filter((node) => node.kind !== 'agent');
  const pending = s.pendingAccessRequests;
  // The cloud consumer identity can exist without a publisher; it does not suppress onboarding.
  const isNew = runtimes.length === 0 && s.mcpServers.length === 0 && pending.length === 0;
  const onlineRuntimes = runtimes.filter((node) =>
    isNodeOnline(node.status, node.lastSeenAt, s.presenceStaleSeconds, skewMs, nowMs),
  ).length;
  const servers = s.mcpServers.map((server) => ({
    server,
    availability: deriveServerAvailability(
      server.status,
      server.isAsserted,
      server.publisherNodeStatus,
      server.publisherNodeLastSeenAt,
      s.presenceStaleSeconds,
      skewMs,
      nowMs,
      server.transport,
    ),
  }));
  const availableServers = servers.filter(({ availability }) => availability === 'Available').length;
  const serverAvailability = new Map(servers.map(({ server, availability }) => [getIdValue(server.id), availability]));
  const failedSessions = sessions.isSuccess && !sessions.isPaused
    ? sessions.data.filter((session) => session.effectiveStatus === 'Failed' || session.effectiveStatus === 'Stale').length
    : 0;
  const offlineCount = runtimes.length - onlineRuntimes;

  const ambiguousClient = repeatedLabels([
    ...pending.map(request => ({
      id: getIdValue(request.consumerId),
      label: request.consumerDisplayName ?? shortId(getIdValue(request.consumerId)),
    })),
    ...(grants.data ?? []).map(grant => ({
      id: grant.consumerId,
      label: grant.agentName ?? shortId(grant.consumerId),
    })),
  ]);
  const ambiguousServer = repeatedLabels([
    ...pending.map(request => ({
      id: getIdValue(request.mcpServerId),
      label: request.mcpServerDisplayName ?? shortId(getIdValue(request.mcpServerId)),
    })),
    ...s.mcpServers.map(server => ({ id: getIdValue(server.id), label: server.displayName })),
  ]);
  const ambiguousPrefix = repeatedLabels(pending.map(request => {
    const id = getIdValue(request.id);
    return { id, label: id.slice(0, 8) };
  }), prefix => prefix);

  const tasks: ReactNode = (
    <section className="overview-tasks" aria-labelledby="overview-task-heading">
      {pending.length
        ? <h2 id="overview-task-heading">{v.otherTasks}</h2>
        : <h1 id="overview-task-heading">{v.nextTasks}</h1>}
      <div className="overview-rows">
        <Link to="/catalog" className="overview-row">
          <TaskContent label={v.connectMcp} hint={v.connectMcpHint} icon={Plug} />
        </Link>
        {failedSessions > 0 && (
          <Link to="/sessions" className="overview-row">
            <TaskContent label={v.checkSessions} hint={formatMessage(v.sessionIssues, { count: failedSessions.toLocaleString(locale) })} icon={Activity} />
          </Link>
        )}
        {servers.filter(({ availability }) => availability === 'NeedsReauth' || availability === 'Unavailable').map(({ server, availability }) => {
          const serverId = getIdValue(server.id);
          const label = ambiguousServer(server.displayName) ? `${server.displayName} · ${serverId}` : server.displayName;
          return (
            <Link to="/servers/$serverId" params={{ serverId }} key={serverId} className="overview-row">
              <TaskContent
                label={availability === 'NeedsReauth' ? v.checkOAuth : v.checkServer}
                hint={`${label} · ${availability === 'NeedsReauth' ? v.oauthHint : v.unavailableHint}`}
                icon={availability === 'NeedsReauth' ? KeyRound : Server}
              />
            </Link>
          );
        })}
        {offlineCount > 0 && (
          <Link to="/nodes" className="overview-row">
            <TaskContent label={v.checkConnection} hint={formatMessage(v.offlineRuntimes, { count: offlineCount.toLocaleString(locale) })} icon={WifiOff} />
          </Link>
        )}
        {s.mcpServers.length > 0 && (
          <Link to="/servers/how_to_connect" className="overview-row">
            <TaskContent label={v.connectClient} hint={v.connectClientHint} icon={Plug} />
          </Link>
        )}
      </div>
    </section>
  );

  const oldestPendingMs = pending.length
    ? Math.min(...pending.map((request) => Date.parse(request.requestedAt)))
    : null;
  const waitingHint = oldestPendingMs !== null && Number.isFinite(oldestPendingMs)
    ? Math.round((nowMs - oldestPendingMs) / 1000) < 5
      ? t.nowReview
      : formatMessage(t.waitingReview, { time: relativeFromNow(new Date(oldestPendingMs).toISOString(), nowMs) })
    : undefined;

  // Space polling cannot recover a failed profile read. Keep the retry mounted
  // through a second attempt and keep the rest of the overview available.
  const profileOffline = me.isPaused || space.isPaused;
  const canRetryAccount = !me.isFetching && !profileOffline;
  const pendingSection = pending.length > 0 && !accountId ? (
    <section id="pending-requests" className="overview-pending" aria-label={t.pending}>
      <h1>{t.pending}</h1>
      {!me.isFetched && !me.isPaused ? (
        <Skeleton className="h-32" aria-busy="true" />
      ) : (
        <div role="alert" className="space-y-3">
          <p>{profileOffline ? t.offline : requests.accountLoadFailed}</p>
          <Button type="button" variant="outline" aria-busy={me.isFetching} aria-disabled={!canRetryAccount}
            onClick={() => { if (canRetryAccount) void me.refetch({ cancelRefetch: false }); }}>
            {t.retry}
          </Button>
        </div>
      )}
    </section>
  ) : (
    <section id="pending-requests" className="overview-pending" aria-label={t.pending}>
      {pending.length > 1 && (
        <header className="overview-queue-header">
          <h1>{t.pending} <span>{pending.length.toLocaleString(locale)}</span></h1>
          {waitingHint && <p data-testid="pending-waiting-hint">{waitingHint}</p>}
        </header>
      )}
      {pending.length > 0 && (
        <div className="overview-queue">
          {pending.map((request) => (
            <PendingRequest
              key={JSON.stringify([accountId, getIdValue(s.id), getIdValue(request.id)])}
              accountId={accountId}
              profileRefreshing={me.isFetching}
              spaceId={getIdValue(s.id)}
              request={request}
              current={pendingDetails.isSuccess && !pendingDetails.isPaused
                ? pendingDetails.data.find(row => getIdValue(row.id) === getIdValue(request.id))
                : undefined}
              currentFailed={pendingDetails.isError || pendingDetails.isPaused}
              nowMs={nowMs}
              focused={pending.length === 1}
              spaceName={s.displayName}
              availability={serverAvailability.get(getIdValue(request.mcpServerId))}
              showClientId={ambiguousClient(request.consumerDisplayName ?? shortId(getIdValue(request.consumerId)))}
              showServerId={ambiguousServer(request.mcpServerDisplayName ?? shortId(getIdValue(request.mcpServerId)))}
              showRequestId={ambiguousPrefix(getIdValue(request.id).slice(0, 8))}
            />
          ))}
        </div>
      )}
      {pending.length === 0 && !isNew && (
        <div className="overview-no-requests">
          <h2>{t.none}</h2>
          <p>{t.noneHint}</p>
        </div>
      )}
    </section>
  );

  const summary = (
    <section className="overview-summary" aria-labelledby="overview-summary-heading">
      <h2 id="overview-summary-heading">{v.spaceSummary}</h2>
      <div className="overview-rows">
        <SummaryRow label={t.runtimesOnline} value={onlineRuntimes} sub={formatMessage(t.of, { count: runtimes.length.toLocaleString(locale) })} to="/nodes" />
        <SummaryRow label={t.servers} value={s.mcpServers.length} sub={formatMessage(t.available, { count: availableServers.toLocaleString(locale) })} to="/servers" />
        <SummaryRow label={t.active} value={statValue(grants, data => data.filter(g => g.status === 'Active').length)} sub={grants.isError ? t.loadPermissions : t.across} to="/grants" />
        <SummaryRow label={t.open} value={statValue(sessions, data => data.filter(session => isOpenSession(session.effectiveStatus)).length)}
          sub={sessions.isError ? t.loadSessions : statValue(sessions, data => formatMessage(t.total, { count: data.length.toLocaleString(locale) }))} to="/sessions" />
        {accountId && (
          <SummaryRow label={t.requests} value={pending.length} sub={t.awaiting}
            onClick={() => document.getElementById('pending-requests')?.scrollIntoView({ behavior: 'smooth', block: 'start' })} />
        )}
      </div>
    </section>
  );

  if (isNew) {
    return (
      <div className="overview-layout">
        <div id="pending-requests" className="overview-pending">
          <OnboardingEmptyState cloudOrigin={window.location.origin} catalogAction={
            <Button asChild className="request-action"><Link to="/catalog">{v.openCatalog}</Link></Button>
          } />
        </div>
        <aside className="overview-aside">{summary}</aside>
      </div>
    );
  }

  return (
    <div className="overview-layout">
      {pending.length ? (
        <>{pendingSection}{!space.isPaused && <aside className="overview-aside">{tasks}{summary}</aside>}</>
      ) : (
        <>{tasks}<aside className="overview-aside">{pendingSection}{summary}</aside></>
      )}
    </div>
  );
}
