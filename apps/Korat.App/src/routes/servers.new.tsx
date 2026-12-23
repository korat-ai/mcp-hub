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
import type { QueryState } from '@tanstack/react-query';
import { useContext, useEffect, useState } from 'react';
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

function selectProfile(state: QueryState | undefined) {
  return state as QueryState<MeDto> | undefined;
}

function AddHttpMcpServerModal() {
  const workspace = useContext(ServerCreateWorkspace);
  const { spaceId, viewerId } = workspace;
  const pending = useContext(PersonalWorkspacePending);
  const profile = useQueryCacheSelector(queryKeys.auth.me(), selectProfile);
  const ownerId = profile?.data?.userId;

  // Unknown identity has its own empty scope and can render loading or Retry.
  // Only a matching owner and Space can own an editable draft.
  const confirmedScope = ownerId && spaceId && (viewerId === undefined || ownerId === viewerId);
  return <ServerCreateDraft
    key={confirmedScope ? JSON.stringify([ownerId, spaceId]) : 'unconfirmed'}
    verified={!!confirmedScope}
    pending={pending || profile?.status !== 'success'}
    profile={profile}
  />;
}

function ServerCreateDraft({ verified, pending, profile }: {
  verified: boolean;
  pending: boolean;
  profile: QueryState<MeDto> | undefined;
}) {
  const { available, fetching: spaceFetching, retrying, confirmedReads, retry } = useContext(ServerCreateWorkspace);
  const t = useMessages(serversMessages);
  const text = useMessages(shell);
  const access = useMessages(accessMessages);
  const [displayName, setDisplayName] = useState('');
  const [confirmed, setConfirmed] = useState(false);
  const [retryingProfileError, setRetryingProfileError] = useState(false);
  const [outage, setOutage] = useState<{ available: boolean; confirmedReads: number }>();
  const profileFailed = profile?.status === 'error';
  const fetching = spaceFetching || profile?.fetchStatus !== 'idle';

  // Require a successful pair after the last Space outage. A profile reply
  // from an earlier, failed attempt cannot certify an ordinary recovery poll.
  // An explicit Retry reads both; automatic recovery requests the same pair.
  if (!available && outage?.available !== false) {
    setOutage({ available: false, confirmedReads });
  } else if (available && outage?.available === false) {
    setOutage({ ...outage, available: true });
  }
  const recovered = !!outage && available && !pending && !fetching && !retrying
    && confirmedReads > outage.confirmedReads;
  if (recovered) setOutage(undefined);

  const awaitingRecovery = !!outage && !recovered;
  const needsRecheck = awaitingRecovery && available && !pending && !fetching && !retrying;
  useEffect(() => {
    if (needsRecheck) retry();
  }, [needsRecheck, retry]);

  // A cold route or a replacement pair must wait for its ongoing reads. An
  // already confirmed, healthy form ignores ordinary successful poll starts.
  const suspended = !verified || pending || retrying || awaitingRecovery || (!confirmed && fetching);
  if (!confirmed && available && !suspended) setConfirmed(true);
  if (retryingProfileError && !retrying) setRetryingProfileError(false);
  const showProfileError = profileFailed || (retryingProfileError && retrying);
  const navigate = useNavigate();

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
          {!showProfileError && verified && <McpServerCreateForm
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
