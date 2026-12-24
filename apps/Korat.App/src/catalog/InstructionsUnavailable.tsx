import { useEffect, useRef } from 'react';
import { useMessages } from '@/i18n';
import { serviceRequestMessages } from '@/i18n/serviceRequests';

export function InstructionsUnavailable({ onReady, message }: {
  onReady?: (element: HTMLParagraphElement) => void;
  message?: string;
}) {
  const t = useMessages(serviceRequestMessages);
  const notice = useRef<HTMLParagraphElement>(null);
  useEffect(() => {
    if (notice.current) onReady?.(notice.current);
  }, [onReady]);
  return <p ref={notice} role="alert" tabIndex={-1} className="text-sm">{message ?? t.instructionsUnavailable}</p>;
}
