import { useMessages, useLocale, formatMessage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { useRef, useState } from 'react';
import type { ComponentProps } from 'react';
import { onlineManager, useQueryClient } from '@tanstack/react-query';
import { createFileRoute, useRouter } from '@tanstack/react-router';
import { Ban, Shield } from 'lucide-react';
import { ServiceRequestsSection } from '@/account/ServiceRequestsSection';
import type { OwnerInboxRefresh } from '@/account/ServiceRequestsSection';
import { EmployeeGrantsSection } from '@/account/EmployeeGrantsSection';
import { useMe } from '@/account/hooks';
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
import { visibleName } from '@/lib/format';
import { getIdValue } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import { cn } from '@/lib/utils';
import type { GrantDto } from '@/types/api';

type GrantsSearch = { server?: string; agent?: string };

type GrantSelection = {
  grant: GrantDto;
  filter: GrantsSearch;
};

function grantDetails(grant: GrantDto) {
  const grantId = getIdValue(grant.id);
  const agentId = getIdValue(grant.consumerId);
  const serverId = getIdValue(grant.mcpServerId);
  const agentName = visibleName(grant.agentName) ? grant.agentName : undefined;
  const serverName = visibleName(grant.serverName) ? grant.serverName : undefined;
  return { grantId, agentId, serverId, agentName, serverName };
}

function isCurrentSelection(grants: GrantDto[], target: GrantSelection, { server, agent }: GrantsSearch) {
  if (target.filter.server !== server || target.filter.agent !== agent) return false;
  const { grant } = target;
  const { grantId, agentId, serverId } = grantDetails(grant);
  const matches = grants.filter(item => getIdValue(item.id) === grantId);
  const [current] = matches;
  return matches.length === 1 && current.status === 'Active'
    && getIdValue(current.consumerId) === agentId && getIdValue(current.mcpServerId) === serverId
    && current.agentName === grant.agentName && current.serverName === grant.serverName
    && current.approvedAt === grant.approvedAt && current.revokedAt === grant.revokedAt;
}

function countBy<T>(items: T[], key: (item: T) => string) {
  const counts = new Map<string, number>();
  for (const item of items) {
    const value = key(item);
    counts.set(value, (counts.get(value) ?? 0) + 1);
  }
  return counts;
}

const fullIdClass = 'block font-mono text-xs whitespace-normal text-muted-foreground wrap-anywhere';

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
  const me = useMe();
  const [ownerInboxRefresh, setOwnerInboxRefresh] = useState<OwnerInboxRefresh>();
  const [ownerDecision, setOwnerDecision] = useState<{ accountId: string }>();
  const decisionRef = useRef<{ accountId: string }>(undefined);

  function beginOwnerDecision(accountId: string) {
    const decision = { accountId };
    decisionRef.current = decision;
    setOwnerDecision(decision);
    return () => {
      if (decisionRef.current !== decision) return;
      decisionRef.current = undefined;
      setOwnerDecision(undefined);
    };
  }

  function requestOwnerInboxRefresh(accountId: string) {
    // Guard even before React has rendered the disabled button, and do not
    // carry another account's in-flight decision into this account.
    if (decisionRef.current?.accountId === accountId) return false;
    setOwnerInboxRefresh({ accountId });
    return true;
  }

  if (grants.isPaused) return <ErrorState message={t.offline} onRetry={() => void grants.refetch()} />;

  return (
    <AccessSection>
      <ServiceRequestsSection direction="received" ownerRefresh={ownerInboxRefresh} onDecisionStart={beginOwnerDecision} />
      <EmployeeGrantsSection me={me} onRefreshRequests={requestOwnerInboxRefresh} decisionAccountId={ownerDecision?.accountId} />
      {me.data?.employeeGrantReviewEnabled === true && <h3 className="text-lg font-semibold tracking-tight">{t.personalPermissions}</h3>}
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
  const queryClient = useQueryClient();
  const router = useRouter();
  const [target, setTarget] = useState<GrantSelection | null>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const writeInFlight = useRef(false);
  const { server, agent } = Route.useSearch();
  const navigate = Route.useNavigate();

  if (target && (grants.isPaused || grants.isError ||
    !isCurrentSelection(grants.data ?? [], target, { server, agent }))) {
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

  // Keep references consistent when the same grant is reached through a filter.
  const allRows = grants.data.map(grant => {
    const details = grantDetails(grant);
    const { agentName, agentId, serverName, serverId } = details;
    return {
      grant, ...details,
      labels: JSON.stringify([visibleName(agentName) || agentId, visibleName(serverName) || serverId]),
      pair: JSON.stringify([agentId, serverId]),
    };
  });
  const labelCounts = countBy(allRows, row => row.labels);
  const pairCounts = countBy(allRows, row => row.pair);
  const idCounts = countBy(allRows, row => row.grantId);
  const rows = allRows.filter(row => (!server || row.serverId === server) && (!agent || row.agentId === agent));
  const chipLabel = server
    ? (allRows.find(row => row.serverId === server)?.serverName ?? server)
    : agent
      ? (allRows.find(row => row.agentId === agent)?.agentName ?? agent)
      : '';

  const details = target && grantDetails(target.grant);

  function confirmRevoke() {
    if (!target || !details || writeInFlight.current || revoke.isPending) return;
    const current = queryClient.getQueryState<GrantDto[]>(queryKeys.grants.all);
    if (!onlineManager.isOnline() || current?.status !== 'success'
      || !isCurrentSelection(current.data ?? [], target, router.state.location.search)) {
      setTarget(null);
      return;
    }
    if (current.fetchStatus !== 'idle') return;
    writeInFlight.current = true;
    revoke.mutate(
      {
        grantId: details.grantId,
        agentName: details.agentName ?? details.agentId,
        serverName: details.serverName ?? details.serverId,
      },
      {
        onSuccess: () => setTarget(current => current === target ? null : current),
        onSettled: () => { writeInFlight.current = false; },
      },
    );
  }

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
            {rows.map(({ grant, grantId, agentId, serverId, agentName, serverName, labels, pair }, index) => {
              const active = grant.status === 'Active';
              const revoking = revoke.isPending && revoke.variables?.grantId === grantId;
              const duplicateId = idCounts.get(grantId) !== 1;
              const showIds = (labelCounts.get(labels) ?? 0) > 1;
              const showReference = (pairCounts.get(pair) ?? 0) > 1;
              const action = formatMessage(t.revokeGrantAction, {
                agent: agentName && showIds && agentName !== agentId ? `${agentName} (${agentId})` : agentName ?? agentId,
                server: serverName && showIds && serverName !== serverId ? `${serverName} (${serverId})` : serverName ?? serverId,
              });
              return (
                <TableRow key={duplicateId ? `duplicate-${index}-${grantId}` : grantId} role="row"
                  className="max-md:grid max-md:min-w-0 max-md:gap-3 max-md:rounded-xl max-md:border-0 max-md:bg-card max-md:p-3 max-md:ring-1 max-md:ring-inset max-md:ring-border">
                  <GrantCell label={t.consumer}>
                    <EntityLink
                      name={agentName ?? agentId}
                      rawId={agentId}
                      to={agentName ? '/grants' : undefined}
                      search={agentName ? { agent: agentId } : undefined}
                      className={agentName ? undefined : fullIdClass}
                    />
                    {showIds && agentName && agentName !== agentId && <bdi className={fullIdClass}>{agentId}</bdi>}
                  </GrantCell>
                  <GrantCell label={t.server}>
                    <EntityLink
                      name={serverName ?? serverId}
                      rawId={serverId}
                      to={serverName ? '/servers/$serverId' : undefined}
                      params={serverName ? { serverId } : undefined}
                      className={serverName ? undefined : fullIdClass}
                    />
                    {showIds && serverName && serverName !== serverId && <bdi className={fullIdClass}>{serverId}</bdi>}
                  </GrantCell>
                  <GrantCell label={t.status}><GrantStatusBadge status={grant.status} /></GrantCell>
                  <GrantCell label={t.granted}
                    className="font-mono text-muted-foreground md:text-right"
                    title={formatTimestamp(grant.approvedAt)}
                  >
                    {relativeFromNow(grant.approvedAt)}
                    {showReference && (
                      <div className="mt-1">
                        <span className="block font-sans text-xs">{t.grantReference}</span>
                        <bdi className={fullIdClass}>{grantId}</bdi>
                      </div>
                    )}
                  </GrantCell>
                  <TableCell role="cell" className={active ? 'text-right max-md:p-0' : 'text-right max-md:sr-only'}>
                    {active ? (
                      <Button
                        variant="destructive"
                        size="xs"
                        className="max-md:h-auto max-md:min-h-11 max-md:w-full max-md:whitespace-normal"
                        aria-label={showReference ? `${action} (${t.grantReference} ${grantId})` : action}
                        aria-busy={revoking}
                        disabled={revoking || duplicateId || !grantId.trim() || !agentId.trim() || !serverId.trim()}
                        onClick={event => {
                          trigger.current = event.currentTarget;
                          setTarget({ grant: { ...grant }, filter: { server, agent } });
                        }}
                      >
                        <Ban />
                        {revoking ? '…' : t.revoke}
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
        title={details ? formatMessage(t.revokeTitle, {
          agent: details.agentName ?? details.agentId,
          server: details.serverName ?? details.serverId,
        }) : ''}
        description={details && (
          <span className="grid min-w-0 gap-3">
            <span className="grid min-w-0 gap-2 rounded-lg bg-muted/50 p-3">
              <span>{t.consumerId}<bdi className={fullIdClass}>{details.agentId}</bdi></span>
              <span>{t.grantServerId}<bdi className={fullIdClass}>{details.serverId}</bdi></span>
              <span>{t.grantReference}<bdi className={fullIdClass}>{details.grantId}</bdi></span>
            </span>
            <span>{t.revokeHint}</span>
          </span>
        )}
        confirmLabel={t.revoke}
        destructive
        focusTitleOnOpen
        isPending={revoke.isPending || grants.isFetching}
        onCloseAutoFocus={event => {
          const button = trigger.current;
          if (button?.isConnected && !button.disabled) {
            event.preventDefault();
            button.focus();
          }
        }}
        onConfirm={confirmRevoke}
      />
    </>
  );
}
