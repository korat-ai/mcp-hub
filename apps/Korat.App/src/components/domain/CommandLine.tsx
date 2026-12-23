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
    <div className="flex items-center gap-2 rounded-md border border-border bg-muted/40 px-2 py-1 font-mono text-xs sm:px-3 sm:py-2">
      <span aria-hidden className="select-none text-muted-foreground">$</span>
      <code className="min-w-0 flex-1 whitespace-pre-wrap wrap-anywhere">
        {/* Keep the two hyphens with their option when wrapping onto the next line. */}
        {command.split(/(\s+)/).map((part, index) =>
          part.startsWith('--') ? <span key={index} className="inline-block max-w-full">{part}</span> : part
        )}
      </code>
      <Button type="button" variant="ghost" size="icon-xs" className="size-10 sm:size-6" aria-label={t.copyCommand} onClick={copy}>
        <Copy aria-hidden="true" className="size-4 sm:size-3" />
      </Button>
    </div>
  );
}
