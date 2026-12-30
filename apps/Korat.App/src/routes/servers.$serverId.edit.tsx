import { useContext, useLayoutEffect, useRef } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { createFileRoute, Link } from '@tanstack/react-router';
import { ArrowLeft, Server } from 'lucide-react';
import { formatMessage, useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { accessMessages } from '@/i18n/access';
import { Button } from '@/components/ui/button';
import { DetailBack } from '@/components/domain/DetailBack';
import { EmptyState } from '@/components/domain/EmptyState';
import { ErrorState } from '@/components/domain/ErrorState';
import { McpServerEditForm } from '@/components/domain/McpServerEditForm';
import { Skeleton } from '@/components/ui/skeleton';
import { useSpace } from '@/hooks/useSpace';
import { deliverServerResult, isCurrentServerWorkspace, ServerCreateWorkspace } from '@/hooks/serverCreateWorkspace';
import { PersonalRevokeReceipts } from '@/hooks/personalWorkspace';
import { getIdValue } from '@/lib/api';

export const Route = createFileRoute('/servers/$serverId/edit')({
  component: EditServerPage,
});

/** Edits an HTTP server. An error in the background must not take away what the owner has entered. */
export function EditServerPage() {
  const t = useMessages(serversMessages);
  const access = useMessages(accessMessages);
  const { serverId } = Route.useParams();
  const navigate = Route.useNavigate();
  const space = useSpace();
  const { scope, pending, available, profileFailed, retrying, awaitingRecovery, retry, formResetCount } =
    useContext(ServerCreateWorkspace);
  const receiptGate = useContext(PersonalRevokeReceipts);
  const client = useQueryClient();
  const recovering = useRef(awaitingRecovery);
  useLayoutEffect(() => { recovering.current = awaitingRecovery; }, [awaitingRecovery]);

  if (!space.data) {
    if (space.isPaused) return <ErrorState message={t.offlineNotice} onRetry={retry} />;
    if (space.isError) return <ErrorState message={t.loadDetailFailed} onRetry={retry} />;
    return (
      <div className="flex flex-col gap-4">
        <Skeleton className="h-4 w-20" />
        <Skeleton className="h-8 w-48" />
        <Skeleton className="h-64 w-full" />
      </div>
    );
  }

  if (!scope) {
    if (profileFailed) return <ErrorState message={t.loadDetailFailed} onRetry={retry} />;
    return <Skeleton className="h-64 w-full" />;
  }

  // Retain the draft across a healthy paired recheck, but do not expose its
  // settings or deliver its result until the authenticated pair is confirmed.
  const canSubmit = !pending && !retrying && !awaitingRecovery;
  const suspended = !canSubmit && available;
  const server = space.data.mcpServers.find((candidate) => getIdValue(candidate.id) === serverId);
  if (!server) {
    if (suspended) return <Skeleton className="h-64 w-full" />;
    return (
      <div className="flex flex-col gap-4">
        <DetailBack to="/servers" label={t.servers} />
        <EmptyState icon={Server} title={t.notFound} hint={t.notFoundHint} />
      </div>
    );
  }

  return (
    <div className="flex flex-col gap-5">
      {suspended ? (
        profileFailed
          ? <ErrorState message={t.loadDetailFailed} onRetry={retry} />
          : <Skeleton className="h-64 w-full" />
      ) : <>
        <Link
          to="/servers/$serverId"
          params={{ serverId }}
          className="inline-flex w-fit items-center gap-1.5 text-sm text-muted-foreground transition-colors hover:text-foreground"
        >
          <ArrowLeft className="size-3.5 shrink-0" aria-hidden="true" />
          <span className="wrap-anywhere">{server.displayName}</span>
        </Link>
        <h1 className="text-2xl font-semibold tracking-tight wrap-anywhere">
          {formatMessage(t.editTitle, { name: server.displayName })}
        </h1>
        {(space.isError || space.isPaused) && (
          <div className="flex items-center gap-2 flex-wrap">
            <p role="status" className="text-sm text-muted-foreground">{t.refreshFailed}</p>
            <Button type="button" variant="outline" size="sm" disabled={retrying} onClick={retry}>
              {access.retry}
            </Button>
          </div>
        )}
      </>}
      {server.transport === 'http_cloud' ? (
        <McpServerEditForm
          key={JSON.stringify([scope, formResetCount, serverId])}
          server={server}
          suspended={suspended}
          canSubmit={canSubmit}
          deliverResult={(deliver, unavailable) => deliverServerResult(
            receiptGate, () => !recovering.current && isCurrentServerWorkspace(client, scope), deliver, unavailable,
          )}
          onSaved={() => void navigate({ to: '/servers/$serverId', params: { serverId } })}
        />
      ) : !suspended && <EmptyState icon={Server} title={t.editOnlyHttp} />}
    </div>
  );
}
