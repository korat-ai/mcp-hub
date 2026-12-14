// Shared copy-to-clipboard button with a check-mark confirmation. Promoted
// from the inline CopyButton previously defined in routes/inference.tsx so
// list cells, detail base-URL/snippet blocks, IssuedKeyModal, and how-to
// steps can all share one implementation.
import { useEffect, useRef, useState } from 'react';
import { getLocale, useLocale } from '@/i18n';
import { onboardingMessages } from '@/i18n/onboarding';
import { catalogMessages } from '@/i18n/catalog';
import { toastReceipt } from '@/lib/toast';
import { Check, Copy } from 'lucide-react';
import { Button } from '@/components/ui/button';

export interface CopyButtonProps {
  value: string;
  label?: string;
  /** How long the check-mark confirmation stays visible, in ms. */
  confirmMs?: number;
}

export function CopyButton({ value, label, confirmMs = 1500 }: CopyButtonProps) {
  const locale = useLocale();
  const [copied, setCopied] = useState(false);
  const timer = useRef<number | undefined>(undefined);
  useEffect(() => () => window.clearTimeout(timer.current), []);

  async function handleCopy() {
    try {
      await navigator.clipboard.writeText(value);
      setCopied(true);
      window.clearTimeout(timer.current);
      timer.current = window.setTimeout(() => setCopied(false), confirmMs);
    } catch {
      const current = getLocale();
      window.clearTimeout(timer.current);
      setCopied(false);
      toastReceipt('bad', catalogMessages[current].copyFailed, label ?? onboardingMessages[current].copy);
    }
  }

  return (
    <>
      <Button type="button" variant="ghost" size="sm" onClick={handleCopy} aria-label={label ?? onboardingMessages[locale].copy}>
        {copied ? <Check aria-hidden="true" className="size-3.5 text-primary" /> : <Copy aria-hidden="true" className="size-3.5" />}
      </Button>
      <span className="sr-only" role="status">{copied ? catalogMessages[locale].copied : ''}</span>
    </>
  );
}
