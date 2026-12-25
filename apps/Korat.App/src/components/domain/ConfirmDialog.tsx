import { useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
/**
 * Controlled confirm dialog for destructive actions.
 *
 * Callers should treat onOpenChange(false) as an abort signal — Cancel
 * stays enabled even during isPending so users can always back out of a
 * stuck mutation. Wire AbortController.signal into your useMutation and
 * call abort() in onOpenChange(false) if you need true cancellation.
 */
import { useRef, type ReactNode } from 'react';
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog';
import { Button } from '@/components/ui/button';

interface Props {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  title: string;
  description?: ReactNode;
  confirmLabel: string;
  destructive?: boolean;
  onConfirm: () => void;
  onCloseAutoFocus?: (event: Event) => void;
  focusTitleOnOpen?: boolean;
  isPending?: boolean;
  /** Optional extra content rendered under the description — e.g. a warning block about
   *  dependents (bound channels, agents using this point as their brain). */
  children?: ReactNode;
}

export function ConfirmDialog({
  open,
  onOpenChange,
  title,
  description,
  confirmLabel,
  destructive,
  onConfirm,
  onCloseAutoFocus,
  focusTitleOnOpen,
  isPending,
  children,
}: Props) {
  const t = useMessages(shell);
  const titleRef = useRef<HTMLHeadingElement>(null);
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent
        className="max-h-[calc(100dvh-2rem)] overflow-y-auto rounded-2xl"
        onCloseAutoFocus={onCloseAutoFocus}
        onOpenAutoFocus={focusTitleOnOpen ? (event) => {
          event.preventDefault();
          titleRef.current?.focus({ preventScroll: true });
        } : undefined}
        {...(!description ? { 'aria-describedby': undefined } : {})}
      >
        <DialogHeader>
          <DialogTitle ref={titleRef} tabIndex={focusTitleOnOpen ? -1 : undefined} className="pr-7 leading-snug wrap-anywhere">{title}</DialogTitle>
          {description && <DialogDescription className="wrap-anywhere">{description}</DialogDescription>}
        </DialogHeader>
        {children}
        <DialogFooter>
          <Button
            variant="outline"
            className="max-sm:min-h-11 max-sm:h-auto max-sm:whitespace-normal max-sm:wrap-anywhere"
            onClick={() => onOpenChange(false)}
            // Cancel stays enabled — user can always back out of a stuck mutation.
            // Callers reacting to a long-running confirm should treat
            // onOpenChange(false) as an abort signal for their useMutation.
          >
            {t.cancel}
          </Button>
          <Button
            variant={destructive ? 'destructive' : 'default'}
            className="max-sm:min-h-11 max-sm:h-auto max-sm:whitespace-normal max-sm:wrap-anywhere"
            onClick={onConfirm}
            disabled={isPending}
          >
            {confirmLabel}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
