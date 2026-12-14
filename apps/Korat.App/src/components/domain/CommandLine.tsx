import { Copy } from 'lucide-react';
import { getLocale, useMessages } from '@/i18n';
import { onboardingMessages } from '@/i18n/onboarding';
import { catalogMessages } from '@/i18n/catalog';
import { Button } from '@/components/ui/button';
import { toastReceipt } from '@/lib/toast';

/**
 * Mono command display with a copy button.
 * Renders a `$` prefix, the command in monospace, and a clipboard copy action.
 */
export function CommandLine({ command }: { command: string }) {
  const t = useMessages(onboardingMessages);

  async function copy() {
    try {
      await navigator.clipboard.writeText(command);
      const locale = getLocale();
      toastReceipt('good', catalogMessages[locale].copied, onboardingMessages[locale].command);
    } catch {
      const locale = getLocale();
      toastReceipt('bad', catalogMessages[locale].copyFailed, onboardingMessages[locale].command);
    }
  }

  return (
    <div className="flex items-center gap-2 rounded-md border border-border bg-muted/40 px-3 py-2 font-mono text-xs">
      <span aria-hidden className="select-none text-muted-foreground">$</span>
      <code className="min-w-0 flex-1 overflow-x-auto whitespace-pre">{command}</code>
      <Button type="button" variant="ghost" size="icon-xs" aria-label={t.copyCommand} onClick={copy}>
        <Copy aria-hidden="true" />
      </Button>
    </div>
  );
}
