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
import { useQueryClient, type QueryState } from '@tanstack/react-query';
import { useContext, useState } from 'react';
import { PersonalWorkspacePending } from '@/hooks/personalWorkspace';
import { ServerCreateWorkspace } from '@/hooks/serverCreateWorkspace';
import { useQueryCacheSelector } from '@/hooks/useQueryCacheSelector';
import { queryKeys } from '@/lib/queryKeys';
import type { MeDto } from '@/types/api';
import { useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { shell } from '@/i18n/shell';
import { accessMessages } from '@/i18n/access';
import { ErrorState } from '@/components/domain/ErrorState';
import {
  Dialog,
  DialogContent,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog';
import { McpServerCreateForm } from '@/components/domain/McpServerCreateForm';

export const Route = createFileRoute('/servers/new')({
  component: AddHttpMcpServerModal,
});

/** Exported for test harness — allows mounting AddHttpMcpServerModal in a minimal router. */
export { AddHttpMcpServerModal };

function selectProfile(state: QueryState | undefined) {
  return state as QueryState<MeDto> | undefined;
}

function AddHttpMcpServerModal() {
  const { available, spaceId, viewerId } = useContext(ServerCreateWorkspace);
  const pending = useContext(PersonalWorkspacePending);
  const profile = useQueryCacheSelector(queryKeys.auth.me(), selectProfile);
  const ownerId = profile?.data?.userId;

  // The draft is tied to both the verified account and its personal Space. A
  // replacement account or Space must start a new form, even at the same URL.
  if (!ownerId || !spaceId || (viewerId !== undefined && ownerId !== viewerId)) return null;
  return <ServerCreateDraft
    key={JSON.stringify([ownerId, spaceId])}
    available={available}
    pending={pending || profile.status !== 'success' || profile.fetchStatus === 'paused'}
    profileFailed={profile.status === 'error'}
  />;
}

function ServerCreateDraft({ available, pending, profileFailed }: {
  available: boolean;
  pending: boolean;
  profileFailed: boolean;
}) {
  const t = useMessages(serversMessages);
  const text = useMessages(shell);
  const access = useMessages(accessMessages);
  const [displayName, setDisplayName] = useState('');
  const [retryingProfile, setRetryingProfile] = useState(false);
  const client = useQueryClient();
  const navigate = useNavigate();

  function handleClose(open: boolean) {
    if (!open) void navigate({ to: '/servers' });
  }

  async function retryProfile() {
    setRetryingProfile(true);
    try {
      await Promise.all([
        client.refetchQueries({ queryKey: queryKeys.auth.me(), exact: true }),
        client.refetchQueries({ queryKey: queryKeys.space.all, exact: true }),
      ]);
    } finally {
      setRetryingProfile(false);
    }
  }

  // The route stays mounted, but all values except the controlled display
  // name are discarded once Space becomes unavailable. Removing the dialog
  // also exposes the list's Retry button instead of trapping focus in a portal.
  if (!available) return null;

  const suspended = pending || retryingProfile;
  return (
    <Dialog open onOpenChange={handleClose}>
      <DialogContent className="max-h-[calc(100dvh-2rem)] grid-cols-1 overflow-y-auto sm:max-w-lg">
        <DialogHeader className="pr-8">
          <DialogTitle>{t.addHttp}</DialogTitle>
        </DialogHeader>
        <div className="mt-1">
          {profileFailed && !retryingProfile
            ? <ErrorState message={access.loadSpace} onRetry={() => void retryProfile()} />
            : suspended && <p role="status">{text.loading}</p>}
          {!profileFailed && <McpServerCreateForm
            displayName={displayName}
            onDisplayNameChange={setDisplayName}
            suspended={suspended}
            onCreated={(serverId) => void navigate({ to: '/servers/$serverId', params: { serverId } })}
          />}
        </div>
      </DialogContent>
    </Dialog>
  );
}
