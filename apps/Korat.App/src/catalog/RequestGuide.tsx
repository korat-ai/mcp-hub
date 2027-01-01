import { useId, useState, type ReactNode, type Ref } from 'react';
import { ChevronDown, Copy } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { useMessages } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { cn } from '@/lib/utils';
import type { SharedServiceListing } from '@/types/api';
import { verifiedRequestEndpoint } from './requestGuideEndpoint';
import { codexWorkSettings } from './codexWorkProfile';
import type { GuideAction } from './catalog';

type GuideHandler = (action: GuideAction) => boolean;

export function RequestGuide({ listing, onGuideAction, newRequest }: {
  listing: SharedServiceListing;
  onGuideAction: GuideHandler;
  newRequest: boolean;
}) {
  const t = useMessages(catalogMessages);
  const requests = useMessages(serviceRequestMessages);
  const endpoint = verifiedRequestEndpoint(listing);
  if (!endpoint) {
    return newRequest ? null : <p className="text-sm text-muted-foreground">{t.listingRequestsFirstStep}</p>;
  }
  const reference = listing.id.replaceAll('-', '').toLowerCase();
  const settings = newRequest ? undefined : codexWorkSettings(listing);

  return (
    <GuideDisclosure title={newRequest ? t.newRequestGuideTitle : t.requestGuideTitle} onOpen={() => onGuideAction('request')}>
      {newRequest && <p>{t.newRequestReview}</p>}
      <p>{t.requestGuideOpenApp}</p>
      {!settings && <p>{t.requestGuideCodex}</p>}
      <CodexWorkGuide settings={settings} onCopy={() => onGuideAction('copy')} />
      <GuideAddress endpoint={endpoint} onCopy={() => onGuideAction('copy')} />
      <p>{t.requestGuideChooseService}</p>
      <dl className="space-y-1 text-xs">
        <dt className="text-muted-foreground">{requests.publication}</dt>
        <dd className="wrap-anywhere">
          <code><bdi><strong>{reference.slice(0, 8)}</strong>{reference.slice(8)}</bdi></code>
        </dd>
      </dl>
      <p>{t.requestGuideSubmit}</p>
      <p>{t.requestGuideConsentOnly}</p>
    </GuideDisclosure>
  );
}

export function ResumeGuide({ endpoint, describedBy, expiresAt, onGuideAction, buttonRef, settings }: {
  endpoint: string;
  describedBy: string;
  expiresAt: number;
  onGuideAction: GuideHandler;
  buttonRef?: Ref<HTMLButtonElement>;
  settings?: string;
}) {
  const t = useMessages(catalogMessages);
  return (
    <GuideDisclosure title={t.resumeGuideTitle} describedBy={describedBy} expiresAt={expiresAt}
      onOpen={() => onGuideAction('resume')} buttonRef={buttonRef}>
      <p>{t.resumeGuideOpenApp}</p>
      <CodexWorkGuide resume settings={settings} expiresAt={expiresAt} describedBy={describedBy} onCopy={() => onGuideAction('copy')} />
      <GuideAddress endpoint={endpoint} describedBy={describedBy} expiresAt={expiresAt} onCopy={() => onGuideAction('copy')} />
      <p>{t.resumeGuideReview}</p>
      <p>{t.resumeGuideConfirm}</p>
      <p>{t.resumeGuideVerify}</p>
    </GuideDisclosure>
  );
}

export function ConfirmedGuide({ describedBy, expiresAt, onGuideAction }: {
  describedBy: string;
  expiresAt: number;
  onGuideAction: GuideHandler;
}) {
  const t = useMessages(catalogMessages);
  return (
    <GuideDisclosure title={t.confirmedGuideTitle} describedBy={describedBy} expiresAt={expiresAt}
      onOpen={() => onGuideAction('review')}>
      <p>{t.confirmedAppRead}</p>
      <p>{t.confirmedAppRecovery}</p>
    </GuideDisclosure>
  );
}

function CodexWorkGuide({ resume = false, settings, onCopy, describedBy, expiresAt }: {
  resume?: boolean;
  settings?: string;
  onCopy: () => boolean;
  describedBy?: string;
  expiresAt?: number;
}) {
  const t = useMessages(catalogMessages);
  const entry = settings ? 'work_catalog' : '"<name>"';
  const command = 'env CODEX_HOME="$HOME/Work Codex" codex mcp';
  return (
    <details className="min-w-0 rounded-lg border border-border px-3 @max-3xs:px-1.5">
      <summary tabIndex={0} className="cursor-pointer py-3 font-medium focus-visible:outline-2 focus-visible:outline-offset-2">
        {t.codexWorkGuideTitle}
      </summary>
      <div className="space-y-2 pb-3">
        {settings ? (
          <>
            <p>{resume ? t.codexProfileResume : t.codexProfileStart}</p>
            <GuideSettings key={settings} settings={settings} resume={resume} onCopy={onCopy}
              describedBy={describedBy} expiresAt={expiresAt} />
            <p>{t.codexProfileCheck}</p>
            {resume && <p>{t.codexProfileResumeEntry}</p>}
          </>
        ) : (
          <>
            <p>{resume ? t.codexWorkResumeSetup : t.codexWorkRequestSetup}</p>
            <p>{t.codexWorkEntry}</p>
          </>
        )}
        <p>{t.codexWorkDirectory}</p>
        <code className="block wrap-anywhere text-[0.8125rem]"><bdi>{`${command} get ${entry}`}</bdi></code>
        <p>{t.codexWorkCheckAddress}</p>
        <p>{t.codexWorkLogin}</p>
        <code className="block wrap-anywhere text-[0.8125rem]"><bdi>{`${command} login ${entry}`}</bdi></code>
      </div>
    </details>
  );
}

const copyPanelClass = 'min-w-0 space-y-2 rounded-lg border border-border bg-muted/35 p-3 @max-3xs:px-1.5';
const copyButtonClass = 'h-auto min-h-11 max-w-full whitespace-normal @max-3xs:px-1.5';

function GuideSettings({ settings, resume, describedBy, expiresAt, onCopy }: {
  settings: string;
  resume: boolean;
  describedBy?: string;
  expiresAt?: number;
  onCopy: () => boolean;
}) {
  const t = useMessages(catalogMessages);
  const [copyStatus, setCopyStatus] = useState<'copied' | 'failed'>();

  async function copySettings() {
    if (expiresAt !== undefined && Date.now() >= expiresAt) return;
    if (!onCopy()) return;
    try {
      await navigator.clipboard.writeText(settings);
      setCopyStatus('copied');
    } catch {
      setCopyStatus('failed');
    }
  }

  return (
    <div className={copyPanelClass}>
      <pre dir="ltr" className="select-all whitespace-pre-wrap wrap-anywhere text-[0.8125rem] leading-5"><code>{settings}</code></pre>
      <Button type="button" variant="outline" className={copyButtonClass}
        aria-describedby={describedBy} onClick={() => void copySettings()}>
        <Copy aria-hidden="true" className="@max-3xs:hidden" /> {resume ? t.codexProfileCopyComparison : t.codexProfileCopy}
      </Button>
      <p role="status" className="text-xs">
        {copyStatus === 'copied' ? t.copied : copyStatus === 'failed' ? t.codexProfileCopyFallback : ''}
      </p>
    </div>
  );
}

function GuideDisclosure({ title, onOpen, describedBy, expiresAt, children, buttonRef }: {
  title: string;
  onOpen: () => boolean;
  describedBy?: string;
  expiresAt?: number;
  children: ReactNode;
  buttonRef?: Ref<HTMLButtonElement>;
}) {
  const contentId = useId();
  const [open, setOpen] = useState(false);

  function toggle() {
    if (!open) {
      if (expiresAt !== undefined && Date.now() >= expiresAt) return;
      if (!onOpen()) return;
    }
    setOpen(!open);
  }

  return (
    <div className="min-w-0 space-y-3 wrap-anywhere">
      <Button ref={buttonRef} type="button" variant="outline" className={cn(
        'h-auto min-h-11 max-w-full justify-between whitespace-normal text-left @max-3xs:gap-1 @max-3xs:px-1', !describedBy && 'w-full')}
        aria-expanded={open} aria-controls={contentId} aria-describedby={describedBy} onClick={toggle}>
        {title}
        <ChevronDown aria-hidden="true" className={cn('size-4 shrink-0', open && 'rotate-180')} />
      </Button>
      <div id={contentId} hidden={!open}>
        {open && <div className="min-w-0 space-y-3 text-sm">{children}</div>}
      </div>
    </div>
  );
}

function GuideAddress({ endpoint, describedBy, expiresAt, onCopy }: {
  endpoint: string;
  onCopy: () => boolean;
  describedBy?: string;
  expiresAt?: number;
}) {
  const t = useMessages(catalogMessages);
  const [copyStatus, setCopyStatus] = useState<'copied' | 'failed'>();

  async function copyAddress() {
    // A click can arrive after the deadline but before the inbox clock ticks.
    if (expiresAt !== undefined && Date.now() >= expiresAt) return;
    if (!onCopy()) return;
    try {
      await navigator.clipboard.writeText(endpoint);
      setCopyStatus('copied');
    } catch {
      setCopyStatus('failed');
    }
  }

  return (
    <div className={copyPanelClass}>
      <p className="text-xs font-medium text-muted-foreground">{t.requestGuideAddress}</p>
      <code className="block select-all text-[0.8125rem] leading-5 wrap-anywhere"><bdi>{endpoint}</bdi></code>
      <Button type="button" variant="outline" className={copyButtonClass}
        aria-describedby={describedBy} onClick={() => void copyAddress()}>
        <Copy aria-hidden="true" className="@max-3xs:hidden" /> {t.requestGuideCopyAddress}
      </Button>
      <p role="status" className="text-xs">
        {copyStatus === 'copied' ? t.copied : copyStatus === 'failed' ? t.requestGuideCopyFallback : ''}
      </p>
    </div>
  );
}
