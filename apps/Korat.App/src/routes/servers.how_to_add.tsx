import { createFileRoute, useNavigate } from '@tanstack/react-router';
import { useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog';
import { McpServerSetupSteps } from '@/components/domain/McpServerSetupSteps';

export const Route = createFileRoute('/servers/how_to_add')({
  component: AddMcpServerModal,
});

/** Exported for test harness. */
export { AddMcpServerModal };

function AddMcpServerModal() {
  const t = useMessages(serversMessages);
  const navigate = useNavigate();

  function handleClose(open: boolean) {
    if (!open) {
      void navigate({ to: '/servers' });
    }
  }

  return (
    <Dialog open onOpenChange={handleClose}>
      <DialogContent className="max-h-[calc(100dvh-2rem)] grid-cols-1 overflow-y-auto sm:max-w-lg">
        <DialogHeader className="pr-8">
          <DialogTitle>{t.addLocalTitle}</DialogTitle>
          <DialogDescription>{t.addLocalDescription}</DialogDescription>
        </DialogHeader>
        <div className="mt-1">
          <McpServerSetupSteps />
        </div>
      </DialogContent>
    </Dialog>
  );
}
