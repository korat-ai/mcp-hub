import { useMessages, useLocale, formatMessage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { useState } from 'react';
import { createFileRoute } from '@tanstack/react-router';
import { Ban, Shield } from 'lucide-react';
import { ServiceRequestsSection } from '@/account/ServiceRequestsSection';
import {
  Table, TableBody, TableCell, TableHead, TableHeader, TableRow,
} from '@/components/ui/table';
import { Button } from '@/components/ui/button';
import { EmptyState } from '@/components/domain/EmptyState';
import { TableSkeleton } from '@/components/domain/TableSkeleton';
import { ErrorState } from '@/components/domain/ErrorState';
import { GrantStatusBadge } from '@/components/domain/StatusBadges';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { EntityLink } from '@/components/domain/EntityLink';
import { ActiveFilterChip } from '@/components/domain/ActiveFilterChip';
import { AccessSection } from '@/components/domain/AccessNav';
import { Badge } from '@/components/ui/badge';
import { useGrants } from '@/hooks/useGrants';
import { useSpace } from '@/hooks/useSpace';
import { useRevokeGrant } from '@/hooks/useRevokeGrant';
import { formatTimestamp, relativeFromNow } from '@/lib/time';
import { getIdValue, unfinishedTeardown } from '@/lib/api';
import { repeatedLabels, shortId } from '@/lib/format';
import type { GrantDto, GrantStatus } from '@/types/api';

function canRevoke(status: GrantStatus): boolean {
  switch (status) {
    case 'Active': return true;
    case 'Revoked': return false;
  }
}

type GrantsSearch = { server?: string; agent?: string };

export const Route = createFileRoute('/grants')({
  validateSearch: (s: Record<string, unknown>): GrantsSearch => {
    const out: GrantsSearch = {};
    if (typeof s.server === 'string') out.server = s.server;
    if (typeof s.agent === 'string') out.agent = s.agent;
    return out;
  },
  component: GrantsPage,
});

/** Exported for test harness — allows mounting GrantsPage in a minimal router. */
export { GrantsPage };

function GrantsPage() {
  const t = useMessages(accessMessages);
  const grants = useGrants();
  if (grants.isPaused) return <ErrorState message={t.offline} onRetry={() => void grants.refetch()} />;

  return (
    <AccessSection>
      <ServiceRequestsSection direction="received" />
      <GrantsTable grants={grants} />
    </AccessSection>
  );
}

function GrantsTable({ grants }: { grants: ReturnType<typeof useGrants> }) {
  const t = useMessages(accessMessages);
  const locale = useLocale();
  const revoke = useRevokeGrant();
  const [target, setTarget] = useState<GrantDto | null>(null);
  /** Revoked permissions whose sessions may still be open, with the server's explanation. */
  const [unfinished, setUnfinished] = useState<Record<string, string>>({});
  const space = useSpace();
  const { server, agent } = Route.useSearch();
  const navigate = Route.useNavigate();

  // The permission itself is already revoked while its sessions are still being closed.
  const isRevoking = (id: string) => revoke.isPending && revoke.variables?.grantId === id;
  const canRevokeGrant = (g: GrantDto) =>
    canRevoke(g.status) || isRevoking(getIdValue(g.id)) || getIdValue(g.id) in unfinished;

  // A language change keeps the confirmation, a lost or changed target cancels it.
  if (target && (grants.isPaused || grants.isError ||
    !grants.data?.some(g => getIdValue(g.id) === getIdValue(target.id) && canRevokeGrant(g)
      && getIdValue(g.consumerId) === getIdValue(target.consumerId) && getIdValue(g.mcpServerId) === getIdValue(target.mcpServerId)))) {
    setTarget(null);
  }
  if (grants.isPending) {
    return <TableSkeleton headers={[t.consumer, t.server, t.status, t.granted, '']} />;
  }

  if (grants.isError) {
    return (
      <ErrorState message={t.loadPermissions} onRetry={() => grants.refetch()} />
    );
  }

  if (grants.data.length === 0) {
    return (
      <EmptyState icon={Shield} title={t.noGrants} hint={t.noGrantsHint} />
    );
  }

  // Client-side filtering over already-fetched list.
  const rows = grants.data.filter(
    (g) =>
      (!server || getIdValue(g.mcpServerId) === server) &&
      (!agent || getIdValue(g.consumerId) === agent),
  );

  const sameNames = repeatedLabels(grants.data.map((g) => {
    const id = getIdValue(g.consumerId);
    return { id, label: g.agentName ?? shortId(id) };
  }));
  const consumerLabel = (id: string, name?: string) =>
    name && sameNames.has(name) ? `${name} (${shortId(id)})` : name ?? shortId(id);

  // A server without a permission is only in the Space.
  const chipLabel = server
    ? (grants.data.find((g) => getIdValue(g.mcpServerId) === server)?.serverName
      ?? space.data?.mcpServers.find((s) => getIdValue(s.id) === server)?.displayName
      ?? shortId(server))
    : agent
      ? consumerLabel(agent, grants.data.find((g) => getIdValue(g.consumerId) === agent)?.agentName)
      : '';

  const targetAgentId = target ? getIdValue(target.consumerId) : '';
  const targetServerId = target ? getIdValue(target.mcpServerId) : '';
  const targetAgentName = target ? consumerLabel(targetAgentId, target.agentName) : '';
  const targetProblem = target ? unfinished[getIdValue(target.id)] : undefined;
  const targetServerName = target?.serverName ?? (targetServerId ? shortId(targetServerId) : '');

  return (
    <>
      <div className="access-summary flex flex-wrap items-center justify-between gap-2">
        {(server || agent) ? (
          <ActiveFilterChip
            label={chipLabel}
            dimension={server ? t.server : t.consumer}
            onClear={() =>
              navigate({ search: () => ({ server: undefined, agent: undefined }) })
            }
          />
        ) : (
          <h2 className="text-base font-semibold">{t.permissions}</h2>
        )}
        <Badge variant="outline" className="font-mono text-muted-foreground">
          {rows.length.toLocaleString(locale)}
        </Badge>
      </div>

      {rows.length === 0 ? (
        <EmptyState
          icon={Shield}
          title={t.noGrantResults}
          hint={
            server
              ? formatMessage(t.noServerGrant, { name: chipLabel })
              : agent
                ? formatMessage(t.noAgentGrant, { name: chipLabel })
                : t.clearGrants
          }
        />
      ) : (
        <Table className="access-records" role="table" aria-label={t.permissions}>
          <TableHeader role="rowgroup">
            <TableRow role="row">
              <TableHead role="columnheader" className="eyebrow">{t.consumer}</TableHead>
              <TableHead role="columnheader" className="eyebrow">{t.server}</TableHead>
              <TableHead role="columnheader" className="eyebrow">{t.status}</TableHead>
              <TableHead role="columnheader" className="eyebrow text-right">{t.granted}</TableHead>
              <TableHead role="columnheader" className="eyebrow text-right"><span className="sr-only">{t.revoke}</span></TableHead>
            </TableRow>
          </TableHeader>
          <TableBody role="rowgroup">
            {rows.map((g) => {
              const grantId = getIdValue(g.id);
              const agentId = getIdValue(g.consumerId);
              const serverId = getIdValue(g.mcpServerId);
              return (
                <TableRow role="row" key={grantId}>
                  <TableCell role="cell" data-label={t.consumer}>
                    <EntityLink
                      name={g.agentName}
                      rawId={agentId}
                      showId={g.agentName !== undefined && sameNames.has(g.agentName)}
                      to={g.agentName ? '/grants' : undefined}
                      search={g.agentName ? { agent: agentId } : undefined}
                    />
                  </TableCell>
                  <TableCell role="cell" data-label={t.server}>
                    <EntityLink
                      name={g.serverName}
                      rawId={serverId}
                      to={g.serverName ? '/servers/$serverId' : undefined}
                      params={g.serverName ? { serverId } : undefined}
                    />
                  </TableCell>
                  <TableCell role="cell" data-label={t.status}><GrantStatusBadge status={g.status} /></TableCell>
                  <TableCell role="cell" data-label={t.granted}
                    className="text-right font-mono text-muted-foreground"
                    title={formatTimestamp(g.approvedAt)}
                  >
                    {relativeFromNow(g.approvedAt)}
                  </TableCell>
                  <TableCell role="cell" className="text-right">
                    {canRevokeGrant(g) ? (
                      <Button
                        variant="destructive"
                        size="xs"
                        disabled={isRevoking(grantId)}
                        onClick={() => setTarget(g)}
                      >
                        <Ban />
                        {isRevoking(grantId) ? '…' : grantId in unfinished ? t.retry : t.revoke}
                      </Button>
                    ) : (
                      <span className="text-muted-foreground">—</span>
                    )}
                  </TableCell>
                </TableRow>
              );
            })}
          </TableBody>
        </Table>
      )}

      <ConfirmDialog
        open={target !== null}
        onOpenChange={(open) => { if (!open) setTarget(null); }}
        title={target ? formatMessage(t.revokeTitle, { agent: targetAgentName, server: targetServerName }) : ''}
        description={t.revokeHint}
        confirmLabel={targetProblem !== undefined ? t.retry : t.revoke}
        destructive
        isPending={revoke.isPending}
        onConfirm={() => {
          if (!target) return;
          const grantId = getIdValue(target.id);
          revoke.mutate(
            { grantId, agentName: targetAgentName, serverName: targetServerName },
            {
              onSuccess: () => {
                setTarget(null);
                setUnfinished((all) => Object.fromEntries(Object.entries(all).filter(([id]) => id !== grantId)));
              },
              onError: (error) => {
                const problem = unfinishedTeardown(error);
                if (problem !== undefined) setUnfinished((all) => ({ ...all, [grantId]: problem }));
              },
            },
          );
        }}
      >
        {targetProblem !== undefined && !revoke.isPending && (
          <div role="alert" className="space-y-1 rounded-md border border-destructive/40 bg-destructive/5 px-3 py-2 text-sm wrap-anywhere">
            <p className="font-semibold text-destructive">{t.revokeUnfinished}</p>
            {targetProblem && <p>{targetProblem}</p>}
          </div>
        )}
      </ConfirmDialog>
    </>
  );
}
