import { useState } from 'react';
import { createFileRoute, useNavigate } from '@tanstack/react-router';
import { useMessages } from '@/i18n';
import { runtimesMessages } from '@/i18n/runtimes';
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
  const t = useMessages(runtimesMessages);
  const navigate = useNavigate();
  const [open, setOpen] = useState(true);

  function handleClose(open: boolean) {
    if (!open) {
      setOpen(false);
      void navigate({ to: '/nodes' });
    }
  }

  return (
    <Dialog open={open} onOpenChange={handleClose}>
      <DialogContent className="max-h-[calc(100dvh-2rem)] overflow-y-auto sm:max-w-lg">
        <DialogHeader className="pr-8">
          <DialogTitle>{t.addPublisher}</DialogTitle>
          <DialogDescription className="sr-only">{t.addPublisherHint}</DialogDescription>
        </DialogHeader>
        <div className="mt-1 min-w-0">
          {open && <NodeSetupSteps cloudOrigin={window.location.origin} />}
        </div>
      </DialogContent>
    </Dialog>
  );
}
