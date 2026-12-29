import { useRef } from 'react';
import { useMessages, formatMessage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { shell } from '@/i18n/shell';
import { createFileRoute, Link } from '@tanstack/react-router';
import { ArrowLeft, CheckCircle2, Search, XCircle } from 'lucide-react';
import { Card } from '@/components/ui/card';
import { Button } from '@/components/ui/button';
import { Badge } from '@/components/ui/badge';
import { Skeleton } from '@/components/ui/skeleton';
import { EmptyState } from '@/components/domain/EmptyState';
import { ErrorState } from '@/components/domain/ErrorState';
import { AccessRequestStatusBadge } from '@/components/domain/StatusBadges';
import { DefinitionChangeNotice } from '@/components/domain/DefinitionChangeNotice';
import { ServerChangedNotice } from '@/components/domain/ServerChangedNotice';
import { EntityLink } from '@/components/domain/EntityLink';
import { useAccessRequest } from '@/hooks/useAccessRequest';
import { usePersonalDecision } from '@/hooks/usePersonalDecision';
import { useReviewedRequest } from '@/hooks/useReviewedRequest';
import { useMe } from '@/account/hooks';
import { useSpace } from '@/hooks/useSpace';
import { ApiError, getIdValue } from '@/lib/api';
import { cn } from '@/lib/utils';
import { formatTimestamp, relativeFromNow } from '@/lib/time';
import { useNow } from '@/hooks/useNow';

export const Route = createFileRoute('/approve/$requestId')({
  validateSearch: (): Record<string, never> => ({}),
  component: ApprovePage,
});

export function ApprovePage() {
  const { requestId } = Route.useParams();
  // Another request starts over: neither the version read nor an outcome carries across.
  const me = useMe();
  const space = useSpace();
  const viewerKey = JSON.stringify([requestId, me.data?.userId, space.data && getIdValue(space.data.id)]);
  // Subscribe to the profile refresh at the observer, including while the keyed child
  // is loading details. Otherwise a completed refresh can leave its approval disabled.
  return <ApproveRequest key={viewerKey} requestId={requestId} me={me} space={space} checkingProfile={me.isFetching} />;
}

function ApproveRequest({ requestId, me, space, checkingProfile }: {
  checkingProfile: boolean;
  requestId: string;
  me: ReturnType<typeof useMe>;
  space: ReturnType<typeof useSpace>;
}) {
  const t = useMessages(accessMessages);
  const shellText = useMessages(shell);
  const accountId = me.isSuccess ? me.data.userId : undefined;
  const spaceId = space.isSuccess ? getIdValue(space.data.id) : undefined;
  const req = useAccessRequest(requestId, accountId, spaceId);
  const { decision, decide, reset, unavailable } = usePersonalDecision(accountId, spaceId, requestId);
  const nowMs = useNow(8_000);
  const settled = req.isFetchedAfterMount || !req.isFetching;
  const { shown, changed, review } = useReviewedRequest(
    settled && req.data?.status === 'Pending' ? req.data : undefined, { error: decision?.error, reset });
  const headingRef = useRef<HTMLHeadingElement>(null);

  // "← Overview" affordance shown above the request card in every state
  // (loading/error/not-found/resolved/pending), mirroring the -3 prototype's back button.
  // Kept as a local JSX value (not a module-level component) so it doesn't add another
  // react-refresh/only-export-components false-positive to this route file.
  const backLink = (
    <Link
      to="/"
      className="inline-flex items-center gap-1.5 text-xs font-medium text-muted-foreground hover:text-foreground w-fit"
    >
      <ArrowLeft className="size-3.5" aria-hidden="true" />
      {t.overview}
    </Link>
  );

  const title = <h1 className="sr-only">{shellText.approve}</h1>;
  const prerequisite = me.isPaused || me.isError ? me : space.isPaused || space.isError ? space : null;
  if (prerequisite || req.isPaused) {
    const failed = prerequisite ?? req;
    return <>{title}<ErrorState message={failed.isPaused ? t.offline : t.requestError} onRetry={() => void failed.refetch()} /></>;
  }

  if (req.isPending || !settled) {
    return (
      <div className="max-w-2xl mx-auto space-y-4">
        {title}
        {backLink}
        <Card className="p-8 space-y-4">
          <Skeleton className="h-8 w-2/3" />
          <Skeleton className="h-4 w-1/2" />
          <Skeleton className="h-32" />
        </Card>
      </div>
    );
  }

  if (req.isError) {
    // 404 (request purged/never existed) gets a distinct "not found" empty state
    // rather than the generic 5xx ErrorState — retrying a 404 can never succeed.
    if (req.error instanceof ApiError && req.error.status === 404) {
      return (
        <div className="max-w-2xl mx-auto space-y-4">
          {title}
          {backLink}
          <Card className="p-8">
            <EmptyState
              icon={Search}
              title={t.missing}
              hint={t.missingHint}
            />
          </Card>
        </div>
      );
    }
    return (
      <div className="max-w-2xl mx-auto space-y-4">
        {title}
        {backLink}
        <ErrorState
          message={t.requestError}
          onRetry={() => req.refetch()}
        />
      </div>
    );
  }

  const current = req.data;

  const status = current.status === 'Pending' && decision?.status === 'success'
    ? (decision.action === 'approve' ? 'Approved' : 'Denied') : current.status;
  if (status !== 'Pending') {
    const isApproved = status === 'Approved';
    const outcome = { Approved: t.approved, Denied: t.denied, Canceled: t.canceled, Expired: t.expired };
    return (
      <div className="max-w-2xl mx-auto space-y-4">
        {backLink}
        <Card className="p-8 flex flex-col items-center gap-3 text-center">
          <span
            className={cn(
              'inline-flex size-11 items-center justify-center rounded-full',
              isApproved ? 'bg-primary/15 text-primary' : 'bg-destructive/15 text-destructive',
            )}
          >
            {isApproved
              ? <CheckCircle2 className="size-6" aria-hidden="true" />
              : <XCircle className="size-6" aria-hidden="true" />}
          </span>
          <h1 className="text-base font-semibold">{outcome[status] ?? t.resolved}</h1>
          <p className="font-mono text-xs text-muted-foreground">
            {current.agentNodeName} → {current.mcpServerName} · {current.id}
          </p>
          <Button variant="outline" asChild className="mt-1.5">
            <Link to="/">{t.back}</Link>
          </Button>
        </Card>
      </div>
    );
  }

  const r = shown ?? current;

  // Note: deliberately excludes req.isFetching — the 5s background poll on a
  // Pending request would otherwise briefly disable Deny/Allow on every tick.
  const busy = unavailable || checkingProfile || decision?.status === 'pending';
  const labels = { agentLabel: r.agentNodeName, serverLabel: r.mcpServerName };

  const relTime = relativeFromNow(r.requestedAt, nowMs);
  // "just now" → "requester is waiting now"; otherwise "requester has been waiting N ago"
  const waitingHint = Math.round((nowMs - Date.parse(r.requestedAt)) / 1000) < 5
    ? t.waitingNow
    : formatMessage(t.waiting, { time: relTime });

  return (
    <div className="max-w-2xl mx-auto space-y-4">
      {backLink}
      <Card className="p-4 sm:p-8 space-y-6 [overflow-wrap:anywhere]">
        <header className="space-y-2">
          {/* Primary heading uses friendly consumer/server names; raw client id is secondary. */}
          <h1 ref={headingRef} tabIndex={-1} className="text-lg font-semibold">
            <span>{r.agentNodeName}</span>
            {' → '}
            <span>{r.mcpServerName}</span>
          </h1>
          <div className="flex items-center gap-3">
            <AccessRequestStatusBadge status={r.status} />
            {/* #113: live "N ago" hint so the approver sees urgency */}
            <span className="text-xs text-muted-foreground" data-testid="waiting-hint">{waitingHint}</span>
          </div>
        </header>

        <dl className="grid grid-cols-1 min-[520px]:grid-cols-[10rem_minmax(0,1fr)] gap-y-2 text-sm">
          <dt className="text-muted-foreground">{t.consumer}</dt>
          <dd>{r.agentNodeName}</dd>
          <dt className="text-muted-foreground">{t.consumerId}</dt>
          {/* #117: agent id links to grants filtered by this agent */}
          <dd className="font-mono text-xs text-muted-foreground">
            <EntityLink
              name={r.consumerId}
              rawId={r.consumerId}
              to="/grants"
              search={{ agent: r.consumerId }}
              className="font-mono text-xs text-muted-foreground"
            />
          </dd>
          <dt className="text-muted-foreground">{t.server}</dt>
          {/* #117: server name links to grants filtered by this server */}
          <dd>
            <EntityLink
              name={r.mcpServerName}
              rawId={r.mcpServerId}
              to="/grants"
              search={{ server: r.mcpServerId }}
            />
          </dd>
          {r.definition?.remoteUrl && (
            <>
              <dt className="text-muted-foreground">{t.serverUrl}</dt>
              <dd dir="ltr" className="font-mono text-xs">{r.definition.remoteUrl}</dd>
            </>
          )}
          <dt className="text-muted-foreground">{t.publisher}</dt>
          {/* #117: publisher node links to servers published by this node. Increment 1 (HTTP MCP
              direct-to-Space): publisherNodeId/-Name are null for an http_cloud server's request
              — no publisher node exists at all (Finding 16, M5 / spec §11 decision 3: disclosed,
              always). Guard before rendering (Task-6-gate HIGH fix). */}
          <dd>
            {r.publisherNodeId === null ? (
              <Badge
                variant="outline"
                title={t.cloudHint}
              >
                {t.cloud}
              </Badge>
            ) : (
              <EntityLink
                name={r.publisherNodeName ?? undefined}
                rawId={r.publisherNodeId}
                to="/servers"
                search={{ node: r.publisherNodeId }}
              />
            )}
          </dd>
          <dt className="text-muted-foreground">{t.requested}</dt>
          <dd className="font-mono">{formatTimestamp(r.requestedAt)}</dd>
          <dt className="text-muted-foreground">{t.requestId}</dt>
          <dd className="font-mono text-xs text-muted-foreground">{r.id}</dd>
        </dl>

        <div className="bg-muted/40 rounded-md p-4 text-sm text-muted-foreground">
          {t.explain}{' '}
          <Link to="/grants" className="font-mono underline hover:text-foreground">
            /app/grants
          </Link>.
        </div>

        {r.definitionChange ? <DefinitionChangeNotice change={r.definitionChange} /> : r.reapprovalReason != null && (
          <p className="rounded-md border bg-muted/40 p-4 text-sm font-semibold">
            {r.reapprovalReason === 'older_hub_approval' ? t.olderHubApproval : t.reapprovalRequired}
          </p>
        )}

        {changed && decision?.status !== 'pending' && (
          <ServerChangedNotice onReview={() => {
            review();
            headingRef.current?.focus();
          }} />
        )}

        <footer className="flex flex-wrap justify-end gap-3">
          <Button
            variant="outline"
            disabled={busy}
            onClick={() => void decide('deny', labels)}
          >
            {t.deny}
          </Button>
          <Button
            aria-label={t.allow}
            disabled={busy || changed}
            onClick={() => void decide('approve', { ...labels, definitionDigest: r.definition?.digest })}
          >
            {decision?.status === 'pending' && decision.action === 'approve' ? t.approving : t.allow}
          </Button>
        </footer>
      </Card>
    </div>
  );
}
