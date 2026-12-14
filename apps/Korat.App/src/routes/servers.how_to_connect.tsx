import { createFileRoute, useNavigate } from '@tanstack/react-router';
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog';
import { AgentConnectSteps } from '@/components/domain/AgentConnectSteps';
import { useSpace } from '@/hooks/useSpace';
import { getIdValue } from '@/lib/api';
import { spaceMcpEndpoint } from '@/lib/spaceMcpEndpoint';

export const Route = createFileRoute('/servers/how_to_connect')({
  component: ConnectAgentModal,
});

/** Exported for test harness. */
export { ConnectAgentModal };

function ConnectAgentModal() {
  const navigate = useNavigate();
  const { data, isError } = useSpace();

  function handleClose(open: boolean) {
    if (!open) {
      void navigate({ to: '/servers' });
    }
  }

  return (
    <Dialog open onOpenChange={handleClose}>
      <DialogContent className="max-h-[calc(100dvh-2rem)] grid-cols-1 overflow-y-auto sm:max-w-lg">
        <DialogHeader className="pr-8">
          <DialogTitle>Connect an MCP client to your Space</DialogTitle>
          <DialogDescription className="break-all">
            {data && !isError ? data.displayName : 'Set up a connection for the current Space.'}
          </DialogDescription>
        </DialogHeader>
        <div className="mt-1 min-w-0">
          {data && !isError ? (
            <AgentConnectSteps
              endpoint={spaceMcpEndpoint(window.location.origin, getIdValue(data.id))}
              spaceId={getIdValue(data.id)}
              empty={data.mcpServers.length === 0}
            />
          ) : (
            <p>{isError ? 'Could not load the Space endpoint.' : 'Loading the Space endpoint…'}</p>
          )}
        </div>
      </DialogContent>
    </Dialog>
  );
}
