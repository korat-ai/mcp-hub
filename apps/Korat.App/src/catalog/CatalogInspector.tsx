import { useContext, useEffect, useState } from 'react';
import type { ReactNode, Ref } from 'react';
import { Link } from '@tanstack/react-router';
import { ArrowLeft, ArrowRight, Box, Globe2, LaptopMinimal } from 'lucide-react';
import { AgentConnectSteps } from '@/components/domain/AgentConnectSteps';
import { normalizeAccountId } from '@/account/organizationSharing';
import { sameNavigationRequest, SentRequestsContext } from '@/account/serviceRequests';
import type { SentRequestState } from '@/account/serviceRequests';
import { AccessReviewTime } from '@/components/domain/AccessReviewTime';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { formatMessage, useMessages } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { spaceMcpEndpoint } from '@/lib/spaceMcpEndpoint';
import { cn } from '@/lib/utils';
import type { ServiceRequestDto, SharedServiceListing } from '@/types/api';
import type { CatalogEntry, GuideAction } from './catalog';
import { ListingRequests } from './ListingRequests';
import { InstructionsUnavailable } from './InstructionsUnavailable';

const MODE_ICON = { http: Globe2, local: LaptopMinimal };
const STATUS = { setup: 'setupStatus', offline: 'offlineStatus', listing: 'listingStatus' } as const;

type SetupEntry = Extract<CatalogEntry, { kind: 'setup' }>;

export function CatalogServiceRow({ entry, selected, buttonRef, onSelect }: {
  entry: CatalogEntry;
  selected: boolean;
  buttonRef?: Ref<HTMLButtonElement>;
  onSelect: () => void;
}) {
  const t = useMessages(catalogMessages);
  const requests = useMessages(serviceRequestMessages);
  const reference = entry.kind === 'listing' ? entry.reference : undefined;
  const label = formatMessage(t.rowLabel, { name: entry.name, space: entry.spaceName, status: t[STATUS[entry.kind]] });
  const Icon = MODE_ICON[entry.mode];

  return (
    <li className="@container min-w-0">
      <button
        ref={buttonRef}
        type="button"
        aria-label={reference ? `${label}, ${requests.publication} ${reference}` : label}
        aria-pressed={selected}
        className={cn(
          'flex min-h-16 w-full cursor-pointer items-center gap-3 border-l-2 px-3 py-2.5 text-left outline-none transition-colors focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-ring sm:px-4',
          selected ? 'border-primary bg-primary/10' : 'border-transparent hover:bg-muted/70',
        )}
        onClick={onSelect}
      >
        <span className="hidden size-9 shrink-0 items-center justify-center rounded-lg border border-border bg-card text-muted-foreground @3xs:flex">
          <Icon className="size-4" aria-hidden="true" />
        </span>
        <span className="min-w-0 flex-1 space-y-0.5">
          <span className="block text-sm font-semibold leading-snug wrap-anywhere">{entry.name}</span>
          <span className="block text-xs text-muted-foreground wrap-anywhere">{entry.spaceName} · {t[STATUS[entry.kind]]}</span>
          {reference && <span className="block text-xs text-muted-foreground wrap-anywhere">
            {requests.publication} <code>{reference}</code>
          </span>}
        </span>
        <ArrowRight className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
      </button>
    </li>
  );
}

interface InspectorNavigation {
  mobileOpen: boolean;
  headingRef: Ref<HTMLHeadingElement>;
  onBack: () => void;
}

function InspectorFrame({ mobileOpen, onBack, children }: Omit<InspectorNavigation, 'headingRef'> & { children: ReactNode }) {
  const t = useMessages(catalogMessages);
  return (
    <section aria-label={t.details} className={cn('min-w-0 min-[1024px]:block', mobileOpen ? 'block' : 'hidden')}>
      <Button type="button" variant="ghost" className="-ml-2 mb-3 min-h-11 min-[1024px]:hidden" onClick={onBack}>
        <ArrowLeft aria-hidden="true" /> {t.backToResults}
      </Button>
      <div className="overflow-hidden rounded-xl border border-border bg-card shadow-sm">
        {children}
      </div>
    </section>
  );
}

export function CatalogInspector({ entry, mobileOpen, headingRef, onBack, onSetup }: InspectorNavigation & {
  entry: Exclude<CatalogEntry, { kind: 'listing' }>;
  onSetup: (button: HTMLButtonElement, entry: SetupEntry) => void;
}) {
  const t = useMessages(catalogMessages);
  const Icon = MODE_ICON[entry.mode];

  return (
    <InspectorFrame mobileOpen={mobileOpen} onBack={onBack}>
      <div className={cn(
        'flex min-h-20 items-center justify-between gap-4 border-b border-border px-4 sm:px-5',
        entry.kind === 'setup' ? 'bg-primary/12' : 'bg-muted/65',
      )}>
        <span className="flex size-10 shrink-0 items-center justify-center rounded-lg border border-border bg-card">
          <Icon className="size-5" aria-hidden="true" />
        </span>
        <span className="text-xs font-medium text-foreground">{entry.mode === 'http' ? t.remoteHttp : t.localRuntime}</span>
      </div>
      <div className="min-w-0 space-y-4 p-4 sm:p-5">
        <div className="space-y-2">
          <Badge variant="outline" className={entry.kind === 'setup' ? 'border-primary/35 bg-primary/10' : 'bg-muted/40'}>
            {t[STATUS[entry.kind]]}
          </Badge>
          <h3 ref={headingRef} tabIndex={-1} className="text-xl font-semibold tracking-tight outline-none wrap-anywhere">
            {entry.name}
          </h3>
        </div>
        <dl className="grid grid-cols-[minmax(4rem,1fr)_2fr] gap-x-4 border-y border-border py-2.5 text-sm">
          <dt className="text-muted-foreground">{t.space}</dt>
          <dd className="min-w-0 font-medium wrap-anywhere">{entry.spaceName}</dd>
        </dl>
        {entry.kind === 'setup' && (
          <div className="space-y-3">
            <p className="text-sm text-muted-foreground">
              {t.ownerSetupDescription}
            </p>
            <Button type="button" className="min-h-11 h-auto whitespace-normal bg-foreground px-3 py-2 text-background hover:bg-foreground/85"
              onClick={(event) => onSetup(event.currentTarget, entry)}>
              {t.ownerSetupButton} <ArrowRight aria-hidden="true" />
            </Button>
          </div>
        )}
        {entry.kind === 'offline' && (
          <div className="space-y-3">
            <p className="text-sm text-muted-foreground">
              {t.offlineDescription}
            </p>
            <Button asChild variant="outline" className="min-h-11">
              <Link to="/servers/$serverId" params={{ serverId: entry.serverId }}>{t.serverDetails} <ArrowRight aria-hidden="true" /></Link>
            </Button>
          </div>
        )}
      </div>
    </InspectorFrame>
  );
}

type GuideHandler = (listing: SharedServiceListing, action: GuideAction) => boolean;

export function CatalogSharedInspector({ mobileOpen, headingRef, onBack, data, reference, failure, onRetry, onRefreshResults, onGuideAction,
  instructionsTarget, onInstructionsReady, onInstructionsUnavailable, onShowListingRequests }: InspectorNavigation & {
  data: SharedServiceListing | undefined;
  reference?: string;
  failure?: 'unavailable' | 'retryable';
  onRetry: () => void;
  onGuideAction: GuideHandler;
  onRefreshResults?: () => void;
  instructionsTarget?: ServiceRequestDto;
  onInstructionsReady?: (request: ServiceRequestDto, button: HTMLButtonElement) => void;
  onInstructionsUnavailable?: (request: ServiceRequestDto, element: HTMLParagraphElement) => void;
  onShowListingRequests?: (request: ServiceRequestDto, heading?: HTMLHeadingElement) => void;
}) {
  const t = useMessages(catalogMessages);
  const requests = useMessages(serviceRequestMessages);
  const isLocal = data?.mode === 'localProfile';
  const Icon = isLocal ? LaptopMinimal : Globe2;

  return (
    <InspectorFrame mobileOpen={mobileOpen} onBack={onBack}>
      {data && (
        <div className="flex min-h-20 items-center justify-between gap-4 border-b border-border bg-muted/65 px-4 sm:px-5">
          <span className="flex size-10 shrink-0 items-center justify-center rounded-lg border border-border bg-card">
            <Icon className="size-5" aria-hidden="true" />
          </span>
          <span className="text-xs font-medium text-foreground">{isLocal ? t.localRuntime : t.remoteHttp}</span>
        </div>
      )}
      <div className="min-w-0 space-y-4 p-4 sm:p-5">
        <div className="space-y-2">
          {data && <Badge variant="outline" className="bg-muted/40">{t.listingStatus}</Badge>}
          <h3 ref={headingRef} tabIndex={-1} className="text-xl font-semibold tracking-tight outline-none wrap-anywhere">
            {data?.name ?? t.details}
          </h3>
        </div>
        {data ? (
          <>
            <dl className="grid gap-x-4 gap-y-1 border-y border-border py-2.5 text-sm min-[480px]:grid-cols-[minmax(0,1fr)_minmax(0,2fr)] min-[480px]:gap-y-2">
              <dt className="min-w-0 text-muted-foreground wrap-anywhere">{t.listingOrganization}</dt>
              <dd className="min-w-0 font-medium wrap-anywhere">{data.organizationName}</dd>
              <dt className="min-w-0 text-muted-foreground wrap-anywhere">{t.space}</dt>
              <dd className="min-w-0 font-medium wrap-anywhere">{data.spaceName}</dd>
              <dt className="min-w-0 text-muted-foreground wrap-anywhere">{t.listingApprovedAt}</dt>
              <dd className="min-w-0 font-medium wrap-anywhere"><AccessReviewTime value={data.approvedAt} /></dd>
              {reference && <>
                <dt className="min-w-0 text-muted-foreground wrap-anywhere">{requests.publication}</dt>
                <dd className="min-w-0 text-xs wrap-anywhere"><code>{reference}</code></dd>
              </>}
            </dl>
            <CurrentListingRequests listing={data} onGuideAction={onGuideAction}
              instructionsTarget={instructionsTarget} onInstructionsReady={onInstructionsReady}
              onInstructionsUnavailable={onInstructionsUnavailable}
              onShowListingRequests={onShowListingRequests} />
            <p className="text-sm text-muted-foreground">{isLocal ? t.listingLocalMode : t.listingRemoteMode}</p>
            <p className="text-sm text-muted-foreground">{t.listingDescription}</p>
          </>
        ) : failure ? (
          <p role="alert" className="text-sm">{failure === 'unavailable' ? t.listingUnavailable : t.listingFailed}</p>
        ) : <p role="status" className="text-sm text-muted-foreground">{t.listingChecking}</p>}
        {(failure === 'retryable' || onRefreshResults) && (
          <div className="flex flex-wrap gap-3">
            {failure === 'retryable' && (
              <Button type="button" variant="outline" className="min-h-11" onClick={onRetry}>{t.listingRetry}</Button>
            )}
            {onRefreshResults && (
              <Button type="button" variant="outline" className="min-h-11 h-auto whitespace-normal" onClick={onRefreshResults}>
                {t.backToRefreshedResults}
              </Button>
            )}
          </div>
        )}
      </div>
    </InspectorFrame>
  );
}

function CurrentListingRequests({ listing, onGuideAction, instructionsTarget, onInstructionsReady, onInstructionsUnavailable,
  onShowListingRequests }: {
  listing: SharedServiceListing;
  onGuideAction: GuideHandler;
  instructionsTarget?: ServiceRequestDto;
  onInstructionsReady?: (request: ServiceRequestDto, button: HTMLButtonElement) => void;
  onInstructionsUnavailable?: (request: ServiceRequestDto, element: HTMLParagraphElement) => void;
  onShowListingRequests?: (request: ServiceRequestDto, heading?: HTMLHeadingElement) => void;
}) {
  const inbox = useContext(SentRequestsContext);
  const refresh = inbox?.refresh;
  const [checked, setChecked] = useState<{ listing: SharedServiceListing; verified: boolean }>();

  // This component mounts only after the exact listing has been verified.
  // A previous selection's queue must never drive the new instructions.
  useEffect(() => {
    let current = true;
    void refresh?.().then(verified => { if (current) setChecked({ listing, verified }); });
    return () => { current = false; };
  }, [listing, refresh]);

  if (!inbox || inbox.accountId !== normalizeAccountId(listing.accountId)) {
    return instructionsTarget && (
      <InstructionsUnavailable onReady={element => onInstructionsUnavailable?.(instructionsTarget, element)} />
    );
  }
  const state: SentRequestState = inbox.state.kind === 'ready' && !(checked?.listing === listing && checked.verified)
    ? { kind: instructionsTarget && checked?.listing === listing ? 'unavailable' : 'checking' } : inbox.state;
  return <ListingRequests state={state} now={inbox.now} onOpen={request => {
    if (instructionsTarget && (!sameNavigationRequest(request, instructionsTarget, Date.now())
      || !inbox.isCurrent() || !onGuideAction(listing, 'review'))) return;
    inbox.open(request);
  }} listing={listing}
    onGuideAction={action => inbox.isCurrent() && onGuideAction(listing, action)}
    withdrawalReceipts={inbox.withdrawalReceipts} instructionsTarget={instructionsTarget} onInstructionsReady={(request, button) => {
      if (instructionsTarget && sameNavigationRequest(request, instructionsTarget, Date.now())
        && inbox.isCurrent() && onGuideAction(listing, 'review')) onInstructionsReady?.(request, button);
    }} onInstructionsUnavailable={onInstructionsUnavailable}
    onShowListingRequests={(request, heading) => {
      if (inbox.isCurrent() && onGuideAction(listing, 'review')) onShowListingRequests?.(request, heading);
    }} />;
}

export function CatalogInspectorPlaceholder() {
  const t = useMessages(catalogMessages);

  return (
    <aside className="hidden min-[1024px]:flex min-h-48 flex-col justify-center gap-2 rounded-xl border border-dashed border-border bg-muted/25 p-5">
      <Box className="size-5 text-muted-foreground" aria-hidden="true" />
      <p className="font-medium">{t.nothingSelected}</p>
      <p className="text-sm text-muted-foreground">{t.selectResult}</p>
    </aside>
  );
}

export function CatalogSetupDialog({ entry, onClose, onCloseAutoFocus }: {
  entry: SetupEntry;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  const t = useMessages(catalogMessages);

  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
      <DialogContent className="max-h-[calc(100dvh-2rem)] overflow-y-auto sm:max-w-lg" onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader className="pr-8">
          <DialogTitle className="leading-snug">{t.setupTitle}</DialogTitle>
          <DialogDescription className="wrap-anywhere">
            {formatMessage(t.setupDescription, { space: entry.spaceName })}
          </DialogDescription>
        </DialogHeader>
        <AgentConnectSteps
          endpoint={spaceMcpEndpoint(window.location.origin, entry.spaceId)}
          spaceId={entry.spaceId}
          empty={false}
        />
      </DialogContent>
    </Dialog>
  );
}
