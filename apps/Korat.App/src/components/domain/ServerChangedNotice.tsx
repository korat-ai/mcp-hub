import { AlertTriangle } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { useMessages } from '@/i18n';
import { accessMessages } from '@/i18n/access';

/** Shown when the server behind a pending request changed while the owner was reading it. */
export function ServerChangedNotice({ onReview }: { onReview: () => void }) {
  const t = useMessages(accessMessages);
  return (
    <div role="alert" className="flex flex-col items-start gap-3 rounded-md border border-destructive/40 bg-destructive/5 px-3 py-3 text-sm">
      <div className="space-y-1">
        <p className="flex items-start gap-1.5 font-semibold text-destructive">
          <AlertTriangle className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          {t.serverChanged}
        </p>
        <p>{t.serverChangedHint}</p>
      </div>
      <Button type="button" variant="outline" className="h-auto min-h-11 whitespace-normal" onClick={onReview}>{t.reviewCurrent}</Button>
    </div>
  );
}
