import { useMessages, useLocale, formatMessage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { useContext, useRef, useState } from 'react';
import type { ComponentProps } from 'react';
import { onlineManager, useQueryClient } from '@tanstack/react-query';
import { createFileRoute, useRouter } from '@tanstack/react-router';
import { Ban, Shield } from 'lucide-react';
import { ServiceRequestsSection } from '@/account/ServiceRequestsSection';
import type { OwnerInboxRefresh } from '@/account/ServiceRequestsSection';
import { EmployeeGrantsSection } from '@/account/EmployeeGrantsSection';
import { useMe } from '@/account/hooks';
import { normalizeAccountId } from '@/account/organizationSharing';
import { decisionPending, requestDecision, useRequestDecision } from '@/account/requestDecision';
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
import { captureRevokeReceiptOwner, unfinishedRevoke, useRevokeGrant } from '@/hooks/useRevokeGrant';
import { PersonalRevokeReceipts } from '@/hooks/personalWorkspace';
import { useSpace } from '@/hooks/useSpace';
import { formatTimestamp, relativeFromNow } from '@/lib/time';
import { visibleName } from '@/lib/format';
import { getIdValue } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import { repeatedLabels } from '@/lib/format';
import type { GrantDto, MeDto, SpaceDto } from '@/types/api';

type GrantsSearch = { server?: string; agent?: string };

type GrantSelection = {
  grant: GrantDto;
  filter: GrantsSearch;
  scope: string;
};

function workspaceScope(me?: MeDto, space?: SpaceDto) {
  if (!space?.id || (me?.userId && space.viewerId !== undefined && space.viewerId !== me.userId)) return undefined;
  // The authenticated Space remains usable on legacy servers when the optional
  // profile read fails. An unknown profile still cannot authorize a labelled receipt.
  return JSON.stringify([space.viewerId ?? me?.userId ?? null, getIdValue(space.id)]);
}

function grantDetails(grant: GrantDto) {
  const grantId = getIdValue(grant.id);
  const agentId = getIdValue(grant.consumerId);
  const serverId = getIdValue(grant.mcpServerId);
  const agentName = visibleName(grant.agentName) ? grant.agentName : undefined;
  const serverName = visibleName(grant.serverName) ? grant.serverName : undefined;
  return { grantId, agentId, serverId, agentName, serverName };
}

function sameGrantIdentity(current: GrantDto, grant: GrantDto) {
  const { grantId, agentId, serverId } = grantDetails(grant);
  return getIdValue(current.id) === grantId && getIdValue(current.consumerId) === agentId
    && getIdValue(current.mcpServerId) === serverId && current.agentName === grant.agentName
    && current.serverName === grant.serverName && current.approvedAt === grant.approvedAt;
}

type UnfinishedRevokes = Record<string, { grant: GrantDto; problem: string; scope: string }>;

function unfinishedFor(unfinished: UnfinishedRevokes, grant: GrantDto, scope: string | undefined) {
  const id = getIdValue(grant.id);
  const entry = Object.hasOwn(unfinished, id) ? unfinished[id] : undefined;
  return entry && entry.scope === scope && sameGrantIdentity(grant, entry.grant) ? entry.problem : undefined;
}

function isCurrentSelection(
  grants: GrantDto[], target: GrantSelection, { server, agent }: GrantsSearch,
  unfinished: UnfinishedRevokes, awaitingRevoke = false,
) {
  if (target.filter.server !== server || target.filter.agent !== agent) return false;
  const { grant } = target;
  const matches = grants.filter(item => getIdValue(item.id) === getIdValue(grant.id));
  const [current] = matches;
  if (matches.length !== 1 || !sameGrantIdentity(current, grant)) return false;
  const retryable = unfinishedFor(unfinished, current, target.scope) !== undefined;
  if (current.status === 'Active') return current.revokedAt === grant.revokedAt;
  // A read can observe our own revoke before its POST settles. Keep this exact
  // selection until the response tells us whether all sessions were closed.
  return current.status === 'Revoked' && (retryable || awaitingRevoke)
    && (grant.status === 'Active' || grant.revokedAt === current.revokedAt);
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
  const space = useSpace();
  const scope = workspaceScope(me.data, space.data);
  // A legacy account profile is optional. Its recovery must not remount the table;
  // selections and unfinished writes still carry their own reviewed viewer scope.
  const tableKey = space.data && JSON.stringify([space.data.viewerId ?? null, getIdValue(space.data.id)]);
  const workspaceReady = !!scope && space.isSuccess && !space.isPaused;
  const [ownerInboxRefresh, setOwnerInboxRefresh] = useState<OwnerInboxRefresh>();
  const client = useQueryClient();
  const accountId = typeof me.data?.userId === 'string' ? normalizeAccountId(me.data.userId) : undefined;
  const decision = useRequestDecision(accountId);

  function requestOwnerInboxRefresh(accountId: string) {
    // Check the cache synchronously even before the disabled button renders.
    if (decisionPending(requestDecision(client, accountId))) return false;
    setOwnerInboxRefresh({ accountId });
    return true;
  }

  if (grants.isPaused) {
    return <AccessSection><ErrorState message={t.offline} onRetry={() => void grants.refetch()} /></AccessSection>;
  }

  return (
    <AccessSection>
      <ServiceRequestsSection direction="received" ownerRefresh={ownerInboxRefresh} reviewPermissions>
        <EmployeeGrantsSection me={me} onRefreshRequests={requestOwnerInboxRefresh}
          decisionAccountId={decisionPending(decision) ? accountId : undefined} />
      </ServiceRequestsSection>
      {me.data?.employeeGrantReviewEnabled === true && <h3 className="text-lg font-semibold tracking-tight">{t.personalPermissions}</h3>}
      <GrantsTable key={tableKey} grants={grants} space={space} scope={scope}
        workspaceReady={workspaceReady} />
    </AccessSection>
  );
}

function GrantCell({ label, children, ...props }: ComponentProps<typeof TableCell> & { label: string }) {
  return (
    <TableCell {...props} role="cell" data-label={label}>
      <span aria-hidden="true" className="access-label">{label}</span>
      <div className="min-w-0 wrap-anywhere">{children}</div>
    </TableCell>
  );
}

function GrantsTable({ grants, space, scope, workspaceReady }: {
  grants: ReturnType<typeof useGrants>;
  space: ReturnType<typeof useSpace>;
  scope: string | undefined;
  workspaceReady: boolean;
}) {
  const t = useMessages(accessMessages);
  const locale = useLocale();
  const revoke = useRevokeGrant();
  const receiptGate = useContext(PersonalRevokeReceipts);
  const queryClient = useQueryClient();
  const router = useRouter();
  const [target, setTarget] = useState<GrantSelection | null>(null);
  const [unfinished, setUnfinished] = useState<UnfinishedRevokes>({});
  const [submitted, setSubmitted] = useState<GrantSelection | null>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const writeInFlight = useRef(false);
  const { server, agent } = Route.useSearch();
  const navigate = Route.useNavigate();

  if (target && (!workspaceReady || target.scope !== scope || grants.isPaused || grants.isError ||
    !isCurrentSelection(grants.data ?? [], target, { server, agent }, unfinished, revoke.isPending && submitted === target))) {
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
  const ambiguousClients = repeatedLabels(allRows.map(row => ({ label: visibleName(row.agentName) || row.agentId, id: row.agentId })));
  const pairCounts = countBy(allRows, row => row.pair);
  const idCounts = countBy(allRows, row => row.grantId);
  const rows = allRows.filter(row => (!server || row.serverId === server) && (!agent || row.agentId === agent));
  function clientLabel(id: string, name?: string) {
    return name && name !== id && ambiguousClients.has(visibleName(name)) ? `${name} (${id})` : name ?? id;
  }
  const chipLabel = server
    ? (allRows.find(row => row.serverId === server)?.serverName ?? space.data?.mcpServers.find(item => getIdValue(item.id) === server)?.displayName ?? server)
    : agent
      ? clientLabel(agent, allRows.find(row => row.agentId === agent)?.agentName)
      : '';

  const details = target && grantDetails(target.grant);
  const targetProblem = target ? unfinishedFor(unfinished, target.grant, target.scope) : undefined;
  const targetAgentLabel = details && clientLabel(details.agentId, details.agentName);

  function reviewedWorkspace() {
    const me = queryClient.getQueryState<MeDto>(queryKeys.auth.me());
    const space = queryClient.getQueryState<SpaceDto>(queryKeys.space.all);
    return space?.status === 'success' && space.fetchStatus !== 'paused'
      ? workspaceScope(me?.data, space.data) : undefined;
  }

  function confirmRevoke() {
    if (!target || !details || writeInFlight.current || revoke.isPending) return;
    const current = queryClient.getQueryState<GrantDto[]>(queryKeys.grants.all);
    if (!onlineManager.isOnline() || current?.status !== 'success' || reviewedWorkspace() !== target.scope
      || !isCurrentSelection(current.data ?? [], target, router.state.location.search, unfinished)) {
      setTarget(null);
      return;
    }
    if (current.fetchStatus !== 'idle') return;
    writeInFlight.current = true;
    setSubmitted(target);
    revoke.mutate(
      {
        grantId: details.grantId,
        deliverReceipt: captureRevokeReceiptOwner(queryClient, receiptGate),
        agentName: details.agentName ?? details.agentId,
        serverName: details.serverName ?? details.serverId,
      },
      {
        onSuccess: () => {
          setTarget(current => current === target ? null : current);
          setUnfinished(all => all[details.grantId]?.scope === target.scope
            ? Object.fromEntries(Object.entries(all).filter(([id]) => id !== details.grantId)) : all);
        },
        onError: error => {
          const problem = unfinishedRevoke(error);
          if (problem !== undefined && reviewedWorkspace() === target.scope) {
            setUnfinished(all => ({ ...all, [details.grantId]: { grant: target.grant, problem, scope: target.scope } }));
          }
        },
        onSettled: () => { writeInFlight.current = false; setSubmitted(null); },
      },
    );
  }

  return (
    <>
      <div className="access-summary flex flex-wrap items-center justify-between gap-2">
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
          <h2 className="text-base font-semibold">{t.permissions}</h2>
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
        <Table role="table" className="access-records" aria-label={t.permissions}>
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
            {rows.map(({ grant, grantId, agentId, serverId, agentName, serverName, labels, pair }, index) => {
              const retryable = unfinishedFor(unfinished, grant, scope) !== undefined;
              const revoking = revoke.isPending && submitted !== null && submitted.scope === scope && sameGrantIdentity(grant, submitted.grant);
              const active = grant.status === 'Active' || retryable || revoking;
              const duplicateId = idCounts.get(grantId) !== 1;
              const showIds = (labelCounts.get(labels) ?? 0) > 1;
              const showAgentId = showIds || ambiguousClients.has(visibleName(agentName) || agentId);
              const showReference = (pairCounts.get(pair) ?? 0) > 1;
              const action = formatMessage(t.revokeGrantAction, {
                agent: agentName && showAgentId && agentName !== agentId ? `${agentName} (${agentId})` : agentName ?? agentId,
                server: serverName && showIds && serverName !== serverId ? `${serverName} (${serverId})` : serverName ?? serverId,
              });
              return (
                <TableRow key={duplicateId ? `duplicate-${index}-${grantId}` : grantId} role="row">
                  <GrantCell label={t.consumer}>
                    <EntityLink
                      name={agentName ?? agentId}
                      rawId={agentId}
                      to={agentName ? '/grants' : undefined}
                      search={agentName ? { agent: agentId } : undefined}
                      className={agentName ? undefined : fullIdClass}
                    />
                    {showAgentId && agentName && agentName !== agentId && <bdi className={fullIdClass}>{agentId}</bdi>}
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
                  <TableCell role="cell" className={active ? 'text-right' : 'text-right max-md:sr-only'}>
                    {active ? (
                      <Button
                        variant="destructive"
                        size="xs"
                        aria-label={`${retryable ? `${t.retry} — ` : ''}${action}${showReference ? ` (${t.grantReference} ${grantId})` : ''}`}
                        aria-busy={revoking}
                        disabled={!workspaceReady || revoking || duplicateId || !grantId.trim() || !agentId.trim() || !serverId.trim()}
                        onClick={event => {
                          if (!scope || reviewedWorkspace() !== scope) return;
                          trigger.current = event.currentTarget;
                          setTarget({ grant: { ...grant }, filter: { server, agent }, scope });
                        }}
                      >
                        <Ban />
                        {revoking ? '…' : retryable ? t.retry : t.revoke}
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
          agent: targetAgentLabel ?? details.agentId,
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
        confirmLabel={targetProblem !== undefined ? t.retry : t.revoke}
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
