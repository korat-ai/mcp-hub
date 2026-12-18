import { useId, useState } from 'react';
import { ChevronDown, Copy } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { useMessages } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { cn } from '@/lib/utils';
import type { SharedServiceListing } from '@/types/api';

export function RequestGuide({ listing, onStart }: {
  listing: SharedServiceListing;
  onStart: () => void;
}) {
  const t = useMessages(catalogMessages);
  const endpoint = listing.requestEndpoint;
  // Accept the server's exact address for this installation only. Never
  // normalize a different URL or derive an address from a personal Space.
  if (window.location.protocol !== 'https:' || endpoint !== `${window.location.origin}/mcp`) {
    return <p className="text-sm text-muted-foreground">{t.listingRequestsFirstStep}</p>;
  }

  return <GuideDisclosure listing={listing} endpoint={endpoint} onStart={onStart} />;
}

function GuideDisclosure({ listing, endpoint, onStart }: {
  listing: SharedServiceListing;
  endpoint: string;
  onStart: () => void;
}) {
  const t = useMessages(catalogMessages);
  const requests = useMessages(serviceRequestMessages);
  const contentId = useId();
  const [open, setOpen] = useState(false);
  const [copyStatus, setCopyStatus] = useState<'copied' | 'failed'>();
  const reference = listing.id.replaceAll('-', '').toLowerCase();

  function toggle() {
    if (!open) onStart();
    setOpen(!open);
    setCopyStatus(undefined);
  }

  async function copyAddress() {
    try {
      await navigator.clipboard.writeText(endpoint);
      setCopyStatus('copied');
    } catch {
      setCopyStatus('failed');
    }
  }

  return (
    <div className="min-w-0 space-y-3">
      <Button type="button" variant="outline" className="h-auto min-h-11 w-full justify-between whitespace-normal text-left"
        aria-expanded={open} aria-controls={contentId} onClick={toggle}>
        {t.requestGuideTitle}
        <ChevronDown aria-hidden="true" className={cn('size-4 shrink-0', open && 'rotate-180')} />
      </Button>
      <div id={contentId} hidden={!open}>
        {open && (
          <div className="min-w-0 space-y-3 text-sm">
            <p>{t.requestGuideOpenApp}</p>
            <div className="min-w-0 space-y-2 rounded-lg border border-border bg-muted/35 p-3">
              <p className="text-xs font-medium text-muted-foreground">{t.requestGuideAddress}</p>
              <code className="block select-all text-[0.8125rem] leading-5 wrap-anywhere"><bdi>{endpoint}</bdi></code>
              <Button type="button" variant="outline" className="h-auto min-h-11 whitespace-normal" onClick={() => void copyAddress()}>
                <Copy aria-hidden="true" /> {t.requestGuideCopyAddress}
              </Button>
              <p role="status" className="text-xs">
                {copyStatus === 'copied' ? t.copied : copyStatus === 'failed' ? t.requestGuideCopyFallback : ''}
              </p>
            </div>
            <p>{t.requestGuideChooseService}</p>
            <dl className="space-y-1 text-xs">
              <dt className="text-muted-foreground">{requests.publication}</dt>
              <dd className="wrap-anywhere">
                <code><bdi><strong>{reference.slice(0, 8)}</strong>{reference.slice(8)}</bdi></code>
              </dd>
            </dl>
            <p>{t.requestGuideSubmit}</p>
          </div>
        )}
      </div>
    </div>
  );
}
