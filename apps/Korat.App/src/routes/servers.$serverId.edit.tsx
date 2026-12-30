import { createFileRoute, Link } from '@tanstack/react-router';
import { ArrowLeft, Server } from 'lucide-react';
import { formatMessage, useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { DetailBack } from '@/components/domain/DetailBack';
import { EmptyState } from '@/components/domain/EmptyState';
import { ErrorState } from '@/components/domain/ErrorState';
import { McpServerEditForm } from '@/components/domain/McpServerEditForm';
import { Skeleton } from '@/components/ui/skeleton';
import { useSpace } from '@/hooks/useSpace';
import { getIdValue } from '@/lib/api';

export const Route = createFileRoute('/servers/$serverId/edit')({
  component: EditServerPage,
});

/** Edits an HTTP server. An error in the background must not take away what the owner has entered. */
export function EditServerPage() {
  const t = useMessages(serversMessages);
  const { serverId } = Route.useParams();
  const navigate = Route.useNavigate();
  const space = useSpace();

  if (!space.data) {
    if (space.isPaused) return <ErrorState message={t.offlineNotice} onRetry={() => void space.refetch()} />;
    if (space.isError) return <ErrorState message={t.loadDetailFailed} onRetry={() => void space.refetch()} />;
    return (
      <div className="flex flex-col gap-4">
        <Skeleton className="h-4 w-20" />
        <Skeleton className="h-8 w-48" />
        <Skeleton className="h-64 w-full" />
      </div>
    );
  }

  const server = space.data.mcpServers.find((candidate) => getIdValue(candidate.id) === serverId);
  if (!server) {
    return (
      <div className="flex flex-col gap-4">
        <DetailBack to="/servers" label={t.servers} />
        <EmptyState icon={Server} title={t.notFound} hint={t.notFoundHint} />
      </div>
    );
  }

  return (
    <div className="flex flex-col gap-5">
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
        <p role="status" className="text-sm text-muted-foreground">{t.refreshFailed}</p>
      )}
      {server.transport === 'http_cloud' ? (
        <McpServerEditForm
          key={serverId}
          server={server}
          onSaved={() => void navigate({ to: '/servers/$serverId', params: { serverId } })}
        />
      ) : <EmptyState icon={Server} title={t.editOnlyHttp} />}
    </div>
  );
}
