import { createFileRoute, useNavigate } from '@tanstack/react-router';
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog';
import { NodeSetupSteps } from '@/components/domain/NodeSetupSteps';

export const Route = createFileRoute('/nodes/how_to_add')({
  component: AddNodeModal,
});

/** Exported for test harness. */
export { AddNodeModal };

function AddNodeModal() {
  const navigate = useNavigate();

  function handleClose(open: boolean) {
    if (!open) {
      void navigate({ to: '/nodes' });
    }
  }

  return (
    <Dialog open onOpenChange={handleClose}>
      <DialogContent className="max-h-[calc(100dvh-2rem)] overflow-y-auto sm:max-w-lg">
        <DialogHeader className="pr-8">
          <DialogTitle>Add a publisher runtime</DialogTitle>
          <DialogDescription className="sr-only">Install and connect the CLI on a machine that hosts MCP servers.</DialogDescription>
        </DialogHeader>
        <div className="mt-1 min-w-0">
          <NodeSetupSteps cloudOrigin={window.location.origin} />
        </div>
      </DialogContent>
    </Dialog>
  );
}
