import { useMessages, useLocale, formatMessage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { useState } from 'react';
import type { ComponentProps } from 'react';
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
import { useRevokeGrant } from '@/hooks/useRevokeGrant';
import { formatTimestamp, relativeFromNow } from '@/lib/time';
import { getIdValue } from '@/lib/api';
import { shortId } from '@/lib/format';
import { cn } from '@/lib/utils';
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

function GrantCell({ label, className, children, ...props }: ComponentProps<typeof TableCell> & { label: string }) {
  return (
    <TableCell {...props} role="cell" className={cn('max-md:min-w-0 max-md:wrap-anywhere max-md:p-0 max-md:whitespace-normal', className)}>
      <span aria-hidden="true" className="mb-0.5 block font-sans text-xs text-muted-foreground md:hidden">{label}</span>
      {children}
    </TableCell>
  );
}

function GrantsTable({ grants }: { grants: ReturnType<typeof useGrants> }) {
  const t = useMessages(accessMessages);
  const locale = useLocale();
  const revoke = useRevokeGrant();
  const [target, setTarget] = useState<GrantDto | null>(null);
  const { server, agent } = Route.useSearch();
  const navigate = Route.useNavigate();

  // A language change keeps the confirmation, a lost or changed target cancels it.
  if (target && (grants.isPaused || grants.isError ||
    !grants.data?.some(g => getIdValue(g.id) === getIdValue(target.id) && canRevoke(g.status)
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
      <EmptyState icon={Shield} title={t.noPersonalGrants} hint={t.noPersonalGrantsHint} />
    );
  }

  // Client-side filtering over already-fetched list.
  const rows = grants.data.filter(
    (g) =>
      (!server || getIdValue(g.mcpServerId) === server) &&
      (!agent || getIdValue(g.consumerId) === agent),
  );

  // Resolve chip label from first match in full list, fallback to shortId.
  const chipLabel = server
    ? (grants.data.find((g) => getIdValue(g.mcpServerId) === server)?.serverName ?? shortId(server))
    : agent
      ? (grants.data.find((g) => getIdValue(g.consumerId) === agent)?.agentName ?? shortId(agent))
      : '';

  const targetAgentId = target ? getIdValue(target.consumerId) : '';
  const targetServerId = target ? getIdValue(target.mcpServerId) : '';
  const targetAgentName = target?.agentName ?? (targetAgentId ? shortId(targetAgentId) : '');
  const targetServerName = target?.serverName ?? (targetServerId ? shortId(targetServerId) : '');

  return (
    <>
      <div className="mb-3 flex items-center justify-between gap-2">
        {(server || agent) ? (
          <div className="min-w-0 max-md:[&_[data-slot=badge]]:h-auto max-md:[&_[data-slot=badge]]:max-w-full max-md:[&_[data-slot=badge]]:flex-wrap max-md:[&_[data-slot=badge]]:wrap-anywhere max-md:[&_[data-slot=badge]]:whitespace-normal">
            <ActiveFilterChip
              label={chipLabel}
              dimension={server ? t.server : t.consumer}
              onClear={() =>
                navigate({ search: () => ({ server: undefined, agent: undefined }) })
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

      {rows.length === 0 ? (
        <div className="min-w-0 wrap-anywhere">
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
        </div>
      ) : (
        // Keep the table's roles and column headers when CSS stacks rows as cards.
        <Table role="table" className="max-md:block">
          <TableHeader role="rowgroup" className="max-md:sr-only">
            <TableRow role="row">
              <TableHead role="columnheader" className="eyebrow">{t.consumer}</TableHead>
              <TableHead role="columnheader" className="eyebrow">{t.server}</TableHead>
              <TableHead role="columnheader" className="eyebrow">{t.status}</TableHead>
              <TableHead role="columnheader" className="eyebrow text-right">{t.granted}</TableHead>
              <TableHead role="columnheader" className="eyebrow text-right"> </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody role="rowgroup" className="max-md:grid max-md:gap-3">
            {rows.map((g) => {
              const grantId = getIdValue(g.id);
              const agentId = getIdValue(g.consumerId);
              const serverId = getIdValue(g.mcpServerId);
              return (
                <TableRow key={grantId} role="row"
                  className="max-md:grid max-md:min-w-0 max-md:gap-3 max-md:rounded-xl max-md:border-0 max-md:bg-card max-md:p-3 max-md:ring-1 max-md:ring-inset max-md:ring-border">
                  <GrantCell label={t.consumer}>
                    <EntityLink
                      name={g.agentName}
                      rawId={agentId}
                      to={g.agentName ? '/grants' : undefined}
                      search={g.agentName ? { agent: agentId } : undefined}
                    />
                  </GrantCell>
                  <GrantCell label={t.server}>
                    <EntityLink
                      name={g.serverName}
                      rawId={serverId}
                      to={g.serverName ? '/servers/$serverId' : undefined}
                      params={g.serverName ? { serverId } : undefined}
                    />
                  </GrantCell>
                  <GrantCell label={t.status}><GrantStatusBadge status={g.status} /></GrantCell>
                  <GrantCell label={t.granted}
                    className="font-mono text-muted-foreground md:text-right"
                    title={formatTimestamp(g.approvedAt)}
                  >
                    {relativeFromNow(g.approvedAt)}
                  </GrantCell>
                  <TableCell role="cell" className={canRevoke(g.status) ? 'text-right max-md:p-0' : 'text-right max-md:sr-only'}>
                    {canRevoke(g.status) ? (
                      <Button
                        variant="destructive"
                        size="xs"
                        className="max-md:h-auto max-md:min-h-11 max-md:w-full max-md:whitespace-normal"
                        disabled={revoke.isPending && revoke.variables?.grantId === grantId}
                        onClick={() => setTarget(g)}
                      >
                        <Ban />
                        {revoke.isPending && revoke.variables?.grantId === grantId ? '…' : t.revoke}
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
        confirmLabel={t.revoke}
        destructive
        isPending={revoke.isPending}
        onConfirm={() => {
          if (!target) return;
          const grantId = getIdValue(target.id);
          revoke.mutate(
            { grantId, agentName: targetAgentName, serverName: targetServerName },
            { onSuccess: () => setTarget(null) },
          );
        }}
      />
    </>
  );
}
