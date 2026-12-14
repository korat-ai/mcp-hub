import { Button } from '@/components/ui/button';
import { useMessages } from '@/i18n';
import { sharingMessages } from '@/i18n/sharing';

export function AccountReadPaused({ onRetry }: { onRetry: () => Promise<unknown> }) {
  const t = useMessages(sharingMessages);
  return (
    <div className="space-y-2">
      <p role="status" className="text-sm text-muted-foreground">{t.connectionUnavailable}</p>
      <Button type="button" variant="outline" onClick={() => void onRetry()}>{t.retryConnection}</Button>
    </div>
  );
}
