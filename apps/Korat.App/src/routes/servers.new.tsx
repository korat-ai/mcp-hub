/**
 * /servers/new — AddHttpMcpServerModal. Renders as a MODAL OVERLAY (like /servers/how_to_add),
 * not inline page content: this route is a CHILD of /servers, so it renders into servers.tsx's
 * <Outlet/> which sits BELOW the server table — a plain page body there stacks under the table
 * instead of overlaying it. Wrap the form in the shared Dialog so it presents as a modal, matching
 * the sibling how_to_add route. (The static `new` segment still out-ranks the dynamic `$serverId`
 * in TanStack's route matching, so a random serverId can never collide with it — a rendering
 * concern, independent of the modal-vs-page decision.)
 *
 * Increment 1 (HTTP MCP direct-to-Space, Task 7): registers a cloud-hosted HTTP MCP server via
 * POST /api/mcp-servers — distinct from /servers/how_to_add (the modal showing `korat mcp add`
 * instructions for a local-node-published stdio server). See McpServerCreateForm.tsx for the form.
 */
import { createFileRoute, useNavigate } from '@tanstack/react-router';
import { useContext, useEffect, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { getIdValue } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import type { MeDto, SpaceDto } from '@/types/api';
import { useCreateHttpMcpServer } from '@/hooks/useCreateHttpMcpServer';
import { ServerCreateWorkspace } from '@/hooks/serverCreateWorkspace';
import { useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { shell } from '@/i18n/shell';
import { accessMessages } from '@/i18n/access';
import { ErrorState } from '@/components/domain/ErrorState';
import { Button } from '@/components/ui/button';
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog';
import { McpServerCreateForm } from '@/components/domain/McpServerCreateForm';

export const Route = createFileRoute('/servers/new')({
  component: AddHttpMcpServerModal,
});

/** Exported for test harness — allows mounting AddHttpMcpServerModal in a minimal router. */
export { AddHttpMcpServerModal };

function AddHttpMcpServerModal() {
  const { scope, formResetCount } = useContext(ServerCreateWorkspace);
  return <ServerCreateDraft key={JSON.stringify([scope, formResetCount])} />;
}

function ServerCreateDraft() {
  const {
    available, fetching, pending, profileFailed, retrying, awaitingRecovery, retry,
    scope, displayName, setDisplayName,
  } = useContext(ServerCreateWorkspace);
  const verified = !!scope;
  const t = useMessages(serversMessages);
  const text = useMessages(shell);
  const access = useMessages(accessMessages);
  const [confirmed, setConfirmed] = useState(false);
  const [retryingProfileError, setRetryingProfileError] = useState(false);

  // A cold route or a replacement pair must wait for its ongoing reads. An
  // already confirmed, healthy form ignores ordinary successful poll starts.
  const suspended = !verified || pending || retrying || awaitingRecovery || (!confirmed && fetching);
  if (!confirmed && available && !suspended) setConfirmed(true);
  if (retryingProfileError && !retrying) setRetryingProfileError(false);
  const showProfileError = profileFailed || (retryingProfileError && retrying);
  const navigate = useNavigate();
  // This viewer-scoped observer survives temporary unavailability of the form.
  // A completed write cannot trigger navigation before the same viewer and Space recover.
  const client = useQueryClient();
  const create = useCreateHttpMcpServer(() => {
    const me = client.getQueryState<MeDto>(queryKeys.auth.me());
    const space = client.getQueryState<SpaceDto>(queryKeys.space.all);
    if (!scope || me?.status !== 'success' || space?.status !== 'success' || !me.data || !space.data) return false;
    if (space.data.viewerId !== undefined && space.data.viewerId !== me.data.userId) return false;
    return scope === JSON.stringify([me.data.userId, getIdValue(space.data.id)]);
  });
  const [created, setCreated] = useState<{ serverId: string; authorizeUrl?: string }>();
  useEffect(() => {
    if (!created || !available || suspended || showProfileError) return;
    if (created.authorizeUrl) window.location.href = created.authorizeUrl;
    else void navigate({ to: '/servers/$serverId', params: { serverId: created.serverId } });
  }, [created, available, suspended, showProfileError, navigate]);

  function handleClose(open: boolean) {
    if (!open) void navigate({ to: '/servers' });
  }

  function retryProfile() {
    if (retrying || fetching) return;
    setRetryingProfileError(true);
    retry();
  }

  // The route keeps only the display name once Space becomes unavailable.
  // Removing the portalled dialog makes the list's Retry accessible.
  if (!available) return null;

  return (
    <Dialog open onOpenChange={handleClose}>
      <DialogContent className="max-h-[calc(100dvh-2rem)] grid-cols-1 overflow-y-auto sm:max-w-lg">
        <DialogHeader className="pr-8">
          <DialogTitle>{t.addHttp}</DialogTitle>
          <DialogDescription hidden>{t.cloudTerminatedHint}</DialogDescription>
        </DialogHeader>
        <div className="mt-1">
          {showProfileError
            ? <div className="flex flex-col items-center">
                <ErrorState message={access.loadSpace} />
                <Button
                  type="button" variant="outline" size="sm"
                  aria-busy={retrying || fetching}
                  aria-disabled={retrying || fetching}
                  onClick={retryProfile}
                >{access.retry}</Button>
              </div>
            : suspended && <p role="status">{text.loading}</p>}
          {!showProfileError && verified && !created && <McpServerCreateForm
            displayName={displayName}
            onDisplayNameChange={setDisplayName}
            suspended={suspended}
            create={create}
            onCreated={(serverId, authorizeUrl) => setCreated({ serverId, authorizeUrl })}
          />}
        </div>
      </DialogContent>
    </Dialog>
  );
}
