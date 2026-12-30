import { useMessages, useLocale, formatMessage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { registryMessages } from '@/i18n/registry';
import { sessionCloseReasons, sessionHistoryMessages } from '@/i18n/sessionHistory';
import { statusMessages } from '@/i18n/status';
import { createFileRoute } from '@tanstack/react-router';
import { useId, useState } from 'react';
import { Activity, ChevronRight, Info } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { EmptyState } from '@/components/domain/EmptyState';
import { ErrorState } from '@/components/domain/ErrorState';
import { SessionStatusBadge, StatusBadge } from '@/components/domain/StatusBadges';
import { TableSkeleton } from '@/components/domain/TableSkeleton';
import { EntityLink } from '@/components/domain/EntityLink';
import { ActiveFilterChip } from '@/components/domain/ActiveFilterChip';
import { useSessions } from '@/hooks/useSessions';
import { formatTimestamp } from '@/lib/time';
import { getIdValue } from '@/lib/api';
import { shortId, formatBytes, visibleName } from '@/lib/format';
import type { SessionDto } from '@/types/api';
import '@/styles/registry.css';

type SessionsSearch = { agentName?: string; serverName?: string; node?: string };

export const Route = createFileRoute('/sessions')({
  validateSearch: (s: Record<string, unknown>): SessionsSearch => {
    const out: SessionsSearch = {};
    if (typeof s.agentName === 'string') out.agentName = s.agentName;
    if (typeof s.serverName === 'string') out.serverName = s.serverName;
    if (typeof s.node === 'string') out.node = s.node;
    return out;
  },
  component: SessionsPage,
});

function SessionRow({ session: s, showClientId }: { session: SessionDto; showClientId: boolean }) {
  const t = useMessages(accessMessages);
  const copy = useMessages(registryMessages);
  const statuses = useMessages(statusMessages);
  const history = useMessages(sessionHistoryMessages);
  const reasons = useMessages(sessionCloseReasons);
  const [expanded, setExpanded] = useState(false);
  const detailId = useId();
  const sessionId = getIdValue(s.id);
  const agentId = getIdValue(s.consumerId);
  const label = visibleName(s.agentName);
  const serverId = getIdValue(s.mcpServerId);
  // Cloud-terminated sessions have no publisher node.
  const nodeId = s.publisherNodeId ? getIdValue(s.publisherNodeId) : null;
  const reasonLabel = s.closeReason == null
    ? '—'
    : typeof s.closeReason === 'string' && Object.hasOwn(reasons, s.closeReason)
      ? reasons[s.closeReason]
      : history.unknownReason;
  const canShowReconnectHint = s.status === 'Closed' && s.effectiveStatus === 'Closed'
    && s.closeReason === 'ServiceRestart' && s.endedAt != null
    && Date.parse(s.endedAt) >= Date.parse(s.startedAt);

  return (
    <>
      <tr className="registry-session-summary" role="row">
        <td className="registry-identity" role="cell">
          <div className="registry-server-main">
            <span className="registry-glyph"><Activity aria-hidden="true" /></span>
            <div className="registry-entity">
              <span className="registry-entity-name" title={sessionId}>{shortId(sessionId)}</span>
              <div className="registry-meta registry-breadcrumb">
                <EntityLink name={label ? s.agentName : undefined} rawId={agentId}
                  to={agentId.trim() ? '/grants' : undefined} search={agentId.trim() ? { agent: agentId } : undefined} />
                <span aria-hidden="true">·</span>
                <EntityLink name={s.serverName} rawId={serverId}
                  to={s.serverName ? '/servers/$serverId' : undefined} params={s.serverName ? { serverId } : undefined} />
                <span aria-hidden="true">·</span>
                {nodeId === null ? <span title={t.cloudSessionHint}>{t.cloudSession}</span> : (
                  <EntityLink name={s.publisherNodeName ?? undefined} rawId={nodeId}
                    to={s.publisherNodeName ? '/nodes/$name' : undefined}
                    params={s.publisherNodeName ? { name: nodeId } : undefined} />
                )}
              </div>
              {showClientId && label !== agentId && (
                <div className="registry-meta">{t.consumerId} <bdi className="registry-client-id">{agentId}</bdi></div>
              )}
              {typeof s.encrypted === 'boolean' && (
                <div className="registry-meta">{s.encrypted ? history.encrypted : history.notEncrypted}</div>
              )}
              <time className="registry-started" dateTime={s.startedAt}>{formatTimestamp(s.startedAt)}</time>
            </div>
          </div>
        </td>
        <td className="registry-state" role="cell">
          <span className="registry-status" data-status={s.effectiveStatus}>
            {s.effectiveStatus === 'Active' ? <StatusBadge tone="good" label={statuses.sessionActive} tooltip={history.activeHint} />
              : s.effectiveStatus === 'Denied' ? <StatusBadge tone="bad" label={statuses.sessionDenied} tooltip={history.deniedHint} />
              : <SessionStatusBadge status={s.effectiveStatus} />}
          </span>
        </td>
        <td className="registry-reason" role="cell">
          <span className="registry-reason-heading" aria-hidden="true">{t.closeReason}</span>
          <span>{reasonLabel}</span>
          {canShowReconnectHint && <p className="registry-reconnect-hint">{history.reconnectHint}</p>}
        </td>
        <td className="registry-controls" role="cell">
          <Button variant="ghost" className="registry-chevron" size="icon-sm" type="button"
            aria-label={formatMessage(expanded ? copy.hideSession : copy.showSession, { id: sessionId })}
            aria-expanded={expanded} aria-controls={detailId} onClick={() => setExpanded((previous) => !previous)}>
            <ChevronRight aria-hidden="true" />
          </Button>
        </td>
      </tr>
      <tr id={detailId} role="row" hidden={!expanded} className="registry-session-details">
        <td colSpan={4} role="cell">
          <dl className="registry-facts">
            <div><dt>{copy.sessionId}</dt><dd><code>{sessionId}</code></dd></div>
            {s.status !== s.effectiveStatus && (
              <div><dt>{copy.recordedStatus}</dt><dd>{statuses[`session${s.status}`]}</dd></div>
            )}
            <div><dt>{t.started}</dt><dd><time dateTime={s.startedAt}>{formatTimestamp(s.startedAt)}</time></dd></div>
            <div><dt>{t.ended}</dt><dd>{s.endedAt ? <time dateTime={s.endedAt}>{formatTimestamp(s.endedAt)}</time> : '—'}</dd></div>
            <div><dt>{copy.clientToServer} (C→S)</dt><dd>{formatBytes(s.bytesClientToServer)}</dd></div>
            <div><dt>{copy.serverToClient} (S→C)</dt><dd>{formatBytes(s.bytesServerToClient)}</dd></div>
          </dl>
        </td>
      </tr>
    </>
  );
}

export function SessionsPage() {
  const t = useMessages(accessMessages);
  const copy = useMessages(registryMessages);
  const locale = useLocale();
  const sessions = useSessions();
  const { agentName, serverName, node } = Route.useSearch();
  const navigate = Route.useNavigate();
  const title = <h1 className="registry-title">{copy.sessions}</h1>;

  if (sessions.isPaused || sessions.isPending || sessions.isError) {
    return (
      <div className="registry-page">
        {title}
        {sessions.isPaused ? <ErrorState message={t.offline} onRetry={() => void sessions.refetch()} />
          : sessions.isPending ? <TableSkeleton headers={[t.session, t.status, t.closeReason]} />
          : <ErrorState message={t.loadSessions} onRetry={() => sessions.refetch()} />}
      </div>
    );
  }

  if (sessions.data.length === 0) {
    return (
      <div className="registry-page">
        {title}
        <EmptyState icon={Activity} title={t.noSessions} hint={t.noSessionsHint} />
      </div>
    );
  }

  const hasFilter = Boolean(agentName || serverName || node);
  // Compare labels against every returned connection, including filtered-out clients.
  // Repeated connections by the same client do not need a second identifier.
  const clientByLabel = new Map<string, string | null>();
  for (const session of sessions.data) {
    const id = getIdValue(session.consumerId);
    const label = visibleName(session.agentName) || shortId(id);
    const known = clientByLabel.get(label);
    clientByLabel.set(label, known === undefined || known === id ? id : null);
  }
  const rows = sessions.data.filter((s) =>
    (!agentName || s.agentName === agentName) &&
    (!serverName || s.serverName === serverName) &&
    (!node || (s.publisherNodeId != null && getIdValue(s.publisherNodeId) === node)),
  );
  const filterLabel = agentName
    ? agentName
    : serverName
      ? serverName
      : node
        ? (sessions.data.find((s) => s.publisherNodeId != null && getIdValue(s.publisherNodeId) === node)
          ?.publisherNodeName ?? shortId(node))
        : '';
  const filterDimension = agentName ? t.consumer : serverName ? t.server : node ? t.runtime : undefined;
  const number = new Intl.NumberFormat(locale);
  const metrics = [
    [copy.sessionTotal, rows.length],
    [copy.sessionActive, rows.filter((s) => s.effectiveStatus === 'Active').length],
    [copy.sessionStale, rows.filter((s) => s.effectiveStatus === 'Stale').length],
  ] as const;

  return (
    <div className="registry-page">
      {title}
      {hasFilter && (
        <div className="registry-filters">
          <ActiveFilterChip label={filterLabel} dimension={filterDimension} onClear={() => navigate({ search: () => ({}) })} />
        </div>
      )}
      <dl className="registry-metrics">
        {metrics.map(([label, value]) => <div key={label}><dt>{label}</dt><dd>{number.format(value)}</dd></div>)}
      </dl>
      <p className="registry-hint"><Info aria-hidden="true" />{copy.sessionHint}</p>
      {hasFilter && rows.length === 0 ? (
        <EmptyState icon={Activity} title={t.noSessionResults} hint={t.clearSessions} />
      ) : (
        <table className="registry-table registry-session-table" role="table" aria-label={copy.sessions}>
          <thead role="rowgroup">
            <tr role="row">
              <th className="registry-identity" role="columnheader" scope="col">{t.session}</th>
              <th className="registry-state" role="columnheader" scope="col">{t.status}</th>
              <th className="registry-reason" role="columnheader" scope="col">{t.closeReason}</th>
              <th className="registry-controls" role="columnheader" scope="col" />
            </tr>
          </thead>
          <tbody role="rowgroup">
            {rows.map((s) => <SessionRow key={getIdValue(s.id)} session={s}
              showClientId={clientByLabel.get(visibleName(s.agentName) || shortId(getIdValue(s.consumerId))) === null} />)}
          </tbody>
        </table>
      )}
    </div>
  );
}
