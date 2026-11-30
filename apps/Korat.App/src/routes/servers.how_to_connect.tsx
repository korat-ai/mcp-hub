import { createFileRoute, useNavigate } from '@tanstack/react-router';
import {
  Dialog,
  DialogContent,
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
        </DialogHeader>
        <div className="mt-1">
          {data ? (
            <AgentConnectSteps endpoint={spaceMcpEndpoint(window.location.origin, getIdValue(data.id))} />
          ) : (
            <p>{isError ? 'Could not load the Space endpoint.' : 'Loading the Space endpoint…'}</p>
          )}
        </div>
      </DialogContent>
    </Dialog>
  );
}
