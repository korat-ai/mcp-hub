import { createFileRoute, useNavigate } from '@tanstack/react-router';
import { useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { catalogMessages } from '@/i18n/catalog';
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
  const t = useMessages(serversMessages);
  const catalog = useMessages(catalogMessages);
  const navigate = useNavigate();
  const { data, isError, isPaused } = useSpace();
  const ready = data && !isError && !isPaused;

  function handleClose(open: boolean) {
    if (!open) {
      void navigate({ to: '/servers' });
    }
  }

  return (
    <Dialog open onOpenChange={handleClose}>
      <DialogContent className="max-h-[calc(100dvh-2rem)] grid-cols-1 overflow-y-auto sm:max-w-lg">
        <DialogHeader className="pr-8">
          <DialogTitle>{catalog.setupTitle}</DialogTitle>
          <DialogDescription className="break-all">
            {ready ? data.displayName : t.connectionOptions}
          </DialogDescription>
        </DialogHeader>
        <div className="mt-1 min-w-0">
          {ready ? (
            <AgentConnectSteps
              endpoint={spaceMcpEndpoint(window.location.origin, getIdValue(data.id))}
              spaceId={getIdValue(data.id)}
              empty={data.mcpServers.length === 0}
            />
          ) : (
            <p>{isPaused ? t.offlineNotice : isError ? t.endpointFailed : t.endpointLoading}</p>
          )}
        </div>
      </DialogContent>
    </Dialog>
  );
}
