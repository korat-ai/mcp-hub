import { useMessages, useLocale } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { sessionCloseReasons, sessionHistoryMessages } from '@/i18n/sessionHistory';
import { createFileRoute } from '@tanstack/react-router';
import { Activity } from 'lucide-react';
import type { ComponentProps } from 'react';
import {
  Table, TableBody, TableCell, TableHead, TableHeader, TableRow,
} from '@/components/ui/table';
import { EmptyState } from '@/components/domain/EmptyState';
import { ErrorState } from '@/components/domain/ErrorState';
import { SessionStatusBadge } from '@/components/domain/StatusBadges';
import { TableSkeleton } from '@/components/domain/TableSkeleton';
import { EntityLink } from '@/components/domain/EntityLink';
import { ActiveFilterChip } from '@/components/domain/ActiveFilterChip';
import { Badge } from '@/components/ui/badge';
import { Skeleton } from '@/components/ui/skeleton';
import { useSessions } from '@/hooks/useSessions';
import { formatTimestamp } from '@/lib/time';
import { getIdValue } from '@/lib/api';
import { shortId, formatBytes, visibleName } from '@/lib/format';
import { cn } from '@/lib/utils';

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

function SessionCell({ label, className, children, ...props }: ComponentProps<typeof TableCell> & { label: string }) {
  return (
    <TableCell {...props} role="cell" className={cn('min-w-0 wrap-anywhere whitespace-normal max-lg:p-0', className)}>
      <span aria-hidden="true" className="mb-0.5 block font-sans text-xs text-muted-foreground lg:hidden">{label}</span>
      {children}
    </TableCell>
  );
}

export function SessionsPage() {
  const t = useMessages(accessMessages);
  const locale = useLocale();
  const history = useMessages(sessionHistoryMessages);
  const reasons = useMessages(sessionCloseReasons);
  const sessions = useSessions();
  const { agentName, serverName, node } = Route.useSearch();
  const navigate = Route.useNavigate();

  if (sessions.isPaused) return <ErrorState message={t.offline} onRetry={() => void sessions.refetch()} />;

  if (sessions.isPending) {
    return (
      <>
        <div className="hidden lg:block">
          <TableSkeleton headers={[t.session, t.status, t.closeReason, t.started, t.ended, 'C→S', 'S→C']} />
        </div>
        <div className="grid gap-3 lg:hidden">
          {Array.from({ length: 3 }, (_, i) => <Skeleton key={i} className="h-40 rounded-xl" />)}
        </div>
      </>
    );
  }

  if (sessions.isError) {
    return (
      <ErrorState
        message={t.loadSessions}
        onRetry={() => sessions.refetch()}
      />
    );
  }

  if (sessions.data.length === 0) {
    return (
      <EmptyState
        icon={Activity}
        title={t.noSessions}
        hint={t.noSessionsHint}
      />
    );
  }

  const hasFilter = Boolean(agentName || serverName || node);

  // A name may refer to different clients, even if an active filter hides one of them.
  // Repeated connections from the same client do not need a second identifier.
  const clientByLabel = new Map<string, string | null>();
  for (const session of sessions.data) {
    const id = getIdValue(session.consumerId);
    const label = visibleName(session.agentName) || shortId(id);
    const known = clientByLabel.get(label);
    clientByLabel.set(label, known === undefined || known === id ? id : null);
  }

  // Increment 1 (HTTP MCP direct-to-Space): a session against an http_cloud server has a null
  // publisherNodeId (no publisher node exists at all) — it can never match a real `node` filter,
  // so guard rather than let getIdValue(null) throw while scanning every row.
  const rows = sessions.data.filter(
    (s) =>
      (!agentName || s.agentName === agentName) &&
      (!serverName || s.serverName === serverName) &&
      (!node || (s.publisherNodeId != null && getIdValue(s.publisherNodeId) === node)),
  );

  // Resolve node chip label from first match in full list, fallback to shortId (mirrors grants.tsx).
  const filterLabel = agentName
    ? agentName
    : serverName
      ? serverName
      : node
        ? (sessions.data.find((s) => s.publisherNodeId != null && getIdValue(s.publisherNodeId) === node)
          ?.publisherNodeName ?? shortId(node))
        : '';

  const filterDimension = agentName ? t.consumer : serverName ? t.server : node ? t.runtime : undefined;

  return (
    <div className="flex min-w-0 flex-col gap-3">
      <div className="flex items-center justify-between gap-2">
        {hasFilter ? (
          <div className="min-w-0 max-lg:[&_[data-slot=badge]]:h-auto max-lg:[&_[data-slot=badge]]:max-w-full max-lg:[&_[data-slot=badge]]:flex-wrap max-lg:[&_[data-slot=badge]]:wrap-anywhere max-lg:[&_[data-slot=badge]]:whitespace-normal">
            <ActiveFilterChip
              label={filterLabel}
              dimension={filterDimension}
              onClear={() =>
                navigate({
                  search: () => ({}),
                })
              }
            />
          </div>
        ) : (
          <span />
        )}
        <Badge variant="outline" className="font-mono text-muted-foreground">
          {rows.length.toLocaleString(locale)}
        </Badge>
      </div>

      {hasFilter && rows.length === 0 ? (
        <EmptyState
          icon={Activity}
          title={t.noSessionResults}
          hint={t.clearSessions}
        />
      ) : (
        // Keep the table's roles and column headers when CSS stacks the same rows as cards.
        <Table role="table" className="max-lg:block">
          <TableHeader role="rowgroup" className="max-lg:sr-only">
            <TableRow role="row">
              <TableHead role="columnheader" className="eyebrow">{t.session}</TableHead>
              <TableHead role="columnheader" className="eyebrow">{t.status}</TableHead>
              <TableHead role="columnheader" className="eyebrow">{t.closeReason}</TableHead>
              <TableHead role="columnheader" className="eyebrow">{t.started}</TableHead>
              <TableHead role="columnheader" className="eyebrow">{t.ended}</TableHead>
              <TableHead role="columnheader" className="eyebrow text-right">C→S</TableHead>
              <TableHead role="columnheader" className="eyebrow text-right">S→C</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody role="rowgroup" className="max-lg:grid max-lg:gap-3">
            {rows.map((s) => {
              const sessionId = getIdValue(s.id);
              const agentId = getIdValue(s.consumerId);
              const label = visibleName(s.agentName);
              const showClientId = clientByLabel.get(label || shortId(agentId)) === null;
              const serverId = getIdValue(s.mcpServerId);
              // Increment 1 (HTTP MCP direct-to-Space): null for a session against an http_cloud
              // server (no publisher node exists at all) — guard before unwrapping (Task-6-gate
              // HIGH fix; getIdValue(null) throws).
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
                <TableRow key={sessionId} role="row"
                  className="max-lg:grid max-lg:min-w-0 max-lg:grid-cols-2 max-lg:gap-3 max-lg:rounded-xl max-lg:border-0 max-lg:bg-card max-lg:p-3 max-lg:ring-1 max-lg:ring-inset max-lg:ring-border">
                  {/* Stacked "Session" cell (-3 parity): id over an agent · server · node
                      breadcrumb, each an EntityLink cross-navigating to its own view. */}
                  <SessionCell label={t.session} className="max-lg:col-span-2">
                    <div className="flex min-w-0 flex-col items-start gap-1">
                      <span title={sessionId} className="font-mono text-xs font-medium text-foreground">
                        {shortId(sessionId)}
                      </span>
                      <span className="flex min-w-0 max-w-full flex-wrap items-center gap-1.5 text-xs text-muted-foreground">
                        <EntityLink
                          name={label ? s.agentName : undefined}
                          rawId={agentId}
                          to={agentId.trim() ? '/grants' : undefined}
                          search={agentId.trim() ? { agent: agentId } : undefined}
                        />
                        <span aria-hidden="true" className="opacity-50">·</span>
                        <EntityLink
                          name={s.serverName}
                          rawId={serverId}
                          to={s.serverName ? '/servers/$serverId' : undefined}
                          params={s.serverName ? { serverId } : undefined}
                        />
                        <span aria-hidden="true" className="opacity-50">·</span>
                        {nodeId === null ? (
                          // Finding 16, M5 / spec §11 decision 3: disclosed, always — no
                          // publisher node to link to (this session's server is http_cloud).
                          <span title={t.cloudSessionHint}>
                            {t.cloudSession}
                          </span>
                        ) : (
                          <EntityLink
                            name={s.publisherNodeName ?? undefined}
                            rawId={nodeId}
                            to={s.publisherNodeName ? '/nodes/$name' : undefined}
                            params={s.publisherNodeName ? { name: nodeId } : undefined}
                          />
                        )}
                      </span>
                      {showClientId && label !== agentId && (
                        <span className="max-w-full text-xs text-muted-foreground">
                          {t.consumerId} <bdi className="font-mono text-foreground">{agentId}</bdi>
                        </span>
                      )}
                    </div>
                  </SessionCell>
                  <SessionCell label={t.status} className="max-lg:col-span-2">
                    <SessionStatusBadge status={s.effectiveStatus} />
                  </SessionCell>
                  <SessionCell label={t.closeReason} className="max-lg:col-span-2 lg:min-w-40">
                    <span className="font-medium">{reasonLabel}</span>
                    {canShowReconnectHint && (
                      <p className="mt-1 text-xs leading-relaxed text-muted-foreground lg:max-w-72">{history.reconnectHint}</p>
                    )}
                  </SessionCell>
                  <SessionCell label={t.started} className="font-mono text-muted-foreground">{formatTimestamp(s.startedAt)}</SessionCell>
                  <SessionCell label={t.ended} className="font-mono text-muted-foreground">{formatTimestamp(s.endedAt)}</SessionCell>
                  <SessionCell label="C→S" className="font-mono tabular-nums lg:text-right lg:whitespace-nowrap">{formatBytes(s.bytesClientToServer)}</SessionCell>
                  <SessionCell label="S→C" className="font-mono tabular-nums lg:text-right lg:whitespace-nowrap">{formatBytes(s.bytesServerToClient)}</SessionCell>
                </TableRow>
              );
            })}
          </TableBody>
        </Table>
      )}
    </div>
  );
}
