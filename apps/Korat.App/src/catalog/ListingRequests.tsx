import { useEffect, useId, useRef, type Ref } from 'react';
import { accessUntilRevoked, canReviewChangedRequest, connectionAttemptHint, connectionLimit, confirmsWithdrawal, requestDeadline, requestHint, requestStatus, requestsForListing, sameRequestDetails, sameNavigationRequest, withdrawalCheckMessage, withdrawalReceiptFor } from '@/account/serviceRequests';
import type { SentRequestState } from '@/account/serviceRequests';
import { normalizeAccountId } from '@/account/organizationSharing';
import { AccessReviewTime } from '@/components/domain/AccessReviewTime';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { useMessages } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { repeatedLabels } from '@/lib/format';
import type { ServiceRequestDto, SharedServiceListing } from '@/types/api';
import { ConfirmedGuide, RequestGuide, ResumeGuide } from './RequestGuide';
import { InstructionsUnavailable } from './InstructionsUnavailable';
import { verifiedRequestEndpoint } from './requestGuideEndpoint';
import { codexWorkSettings } from './codexWorkProfile';
import type { GuideAction } from './catalog';

export type RequestShortcut = {
  request: ServiceRequestDto;
  observed?: ServiceRequestDto;
  localWithdrawal?: boolean;
  reviewing?: boolean;
};

export type RequestNavigation = {
  shortcut?: RequestShortcut;
  onInstructionsReady: (request: ServiceRequestDto, button: HTMLButtonElement) => void;
  onInstructionsUnavailable: (request: ServiceRequestDto, element: HTMLParagraphElement) => void;
  onShowListingRequests: (request: ServiceRequestDto, history?: { row: ServiceRequestDto; heading: HTMLHeadingElement }) => void;
};

export function ListingRequests({ state, now, onOpen, listing, onGuideAction, shortcut, onInstructionsReady,
  onInstructionsUnavailable, withdrawalReceipts, onShowListingRequests }: RequestNavigation & {
  state: SentRequestState;
  now: number;
  onOpen: (request: ServiceRequestDto) => void;
  listing: SharedServiceListing;
  onGuideAction: (action: GuideAction) => boolean;
  withdrawalReceipts: readonly ServiceRequestDto[];
}) {
  const headingId = useId();
  const heading = useRef<HTMLHeadingElement>(null);
  const t = useMessages(catalogMessages);
  const requests = useMessages(serviceRequestMessages);

  const listingKey = [listing.accountId, listing.id, listing.revision, listing.requestEndpoint];
  const { rows, inconsistent } = requestsForListing(state.kind === 'ready' ? state.rows : [], listing);
  const endpoint = verifiedRequestEndpoint(listing);
  const instructionsTarget = shortcut?.request;
  const receipt = instructionsTarget && withdrawalReceiptFor(withdrawalReceipts, instructionsTarget);
  const verifiedListing = state.kind === 'ready' && !state.registrationChanged && !inconsistent;
  const target = !shortcut?.localWithdrawal && !shortcut?.observed && !receipt && instructionsTarget && verifiedListing
    ? rows.find(row => sameNavigationRequest(row, instructionsTarget, now) && endpoint && row.resource === endpoint)
    : undefined;
  const withdrawnTarget = receipt && instructionsTarget && receipt.version === instructionsTarget.version
    && receipt.status === instructionsTarget.status && receipt.confirmation === instructionsTarget.confirmation
    && sameRequestDetails(receipt, instructionsTarget) && verifiedListing
    ? rows.find(row => confirmsWithdrawal(row, receipt) && endpoint && row.resource === endpoint)
    : undefined;
  const targetButton = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    if (target && instructionsTarget && targetButton.current) onInstructionsReady(instructionsTarget, targetButton.current);
  }, [target, instructionsTarget, onInstructionsReady]);

  useEffect(() => {
    if (withdrawnTarget && instructionsTarget) onShowListingRequests(instructionsTarget);
  }, [withdrawnTarget, instructionsTarget, onShowListingRequests]);

  const { rows: listingReceipts, inconsistent: receiptListingChanged } = requestsForListing(withdrawalReceipts, listing);
  const unresolvedWithdrawal = receiptListingChanged || listingReceipts.some(acknowledged => !rows.some(row => confirmsWithdrawal(row, acknowledged)))
    || rows.some(row => {
      const acknowledged = withdrawalReceiptFor(withdrawalReceipts, row);
      return acknowledged && !confirmsWithdrawal(row, acknowledged);
    });
  const verifiedHistory = verifiedListing && !unresolvedWithdrawal;
  // Keep ordinary instructions for older revisions. Only offer settings when
  // every row for this publication refers to the selected revision.
  const conflictingRevision = listing.codexWorkProfile && state.kind === 'ready' && state.rows.some(row =>
    normalizeAccountId(row.publicationId) === normalizeAccountId(listing.id)
    && normalizeAccountId(row.revision) !== normalizeAccountId(listing.revision));
  const guideListing = conflictingRevision ? { ...listing, codexWorkProfile: undefined } : listing;
  const changedRequest = instructionsTarget && !shortcut?.localWithdrawal && !receipt && verifiedHistory && endpoint
    ? rows.find(row => row.resource === endpoint && canReviewChangedRequest(row, instructionsTarget, now, shortcut?.observed))
    : undefined;

  if (state.kind === 'hidden' && !instructionsTarget) return null;
  const reviewing = shortcut?.reviewing && Boolean(changedRequest);
  const targetMissing = Boolean(instructionsTarget && state.kind !== 'checking' && !target && !withdrawnTarget && !reviewing);
  const canExplainNextStep = (!instructionsTarget || reviewing) && verifiedHistory && rows.every(row => {
    const status = requestStatus(row, now);
    return status === 'withdrawn' || status === 'expired' || status === 'denied';
  });
  const hasDenial = rows.some(row => row.status === 'denied');

  return (
    <section aria-labelledby={headingId} className="min-w-0 space-y-2 border-b border-border pb-3">
      <h4 ref={heading} id={headingId} tabIndex={-1} className="text-sm font-semibold">{t.listingRequests}</h4>
      {(state.kind === 'checking' || withdrawnTarget) && <p role="status" className="text-sm text-muted-foreground">{requests.checking}</p>}
      {targetMissing && instructionsTarget && (
        <InstructionsUnavailable message={changedRequest ? t.requestStatusChanged : undefined}
          onReady={element => onInstructionsUnavailable(instructionsTarget, element)} />
      )}
      {targetMissing && changedRequest && instructionsTarget && (
        <Button type="button" variant="outline" size="sm" className="h-auto min-h-11 max-w-full whitespace-normal"
          onClick={() => {
            if (heading.current && canReviewChangedRequest(changedRequest, instructionsTarget, Date.now(), shortcut?.observed)) {
              onShowListingRequests(instructionsTarget, { row: changedRequest, heading: heading.current });
            }
          }}>
          {t.reviewServiceRequests}
        </Button>
      )}
      {!instructionsTarget && state.kind === 'unavailable' && <p role="status" className="text-sm">{t.listingRequestsUnavailable}</p>}
      {!targetMissing && !withdrawnTarget && state.kind === 'ready' && (
        <>
          {state.registrationChanged && <p role="status" className="text-sm">{t.listingRequestsRegistrationChanged}</p>}
          {(inconsistent || unresolvedWithdrawal) && <p role="status" className="text-sm">{t.listingRequestsChanged}</p>}
          {rows.length > 0 && (
            <ListingRequestRows rows={rows} now={now} onOpen={onOpen} listing={guideListing}
              target={target} targetButton={target ? targetButton : undefined}
              showConfirmedGuide={!instructionsTarget && verifiedHistory}
              verifiedHistory={verifiedHistory} registrationChanged={state.registrationChanged} inconsistent={inconsistent}
              withdrawalReceipts={withdrawalReceipts} onGuideAction={onGuideAction} />
          )}
          {canExplainNextStep && hasDenial && endpoint && rows.every(row => row.resource === endpoint) && (
            <p className="text-sm text-muted-foreground">{t.afterDenial}</p>
          )}
          {canExplainNextStep && !hasDenial && (
            <RequestGuide key={JSON.stringify([...listingKey, rows.map(row => [row.id, row.version, row.expiresAt])])}
              listing={guideListing} onGuideAction={onGuideAction} newRequest={rows.length > 0} />
          )}
          {!inconsistent && state.registrationChanged && rows.length === 0 && (
            <p className="text-sm text-muted-foreground">{t.listingRequestsContinueInApp}</p>
          )}
        </>
      )}
    </section>
  );
}

function compactReferences(ids: readonly string[]) {
  const compactById = new Map<string, string>();
  const seen = new Set<string>();
  const collisions = new Set<string>();
  for (const id of new Set(ids)) {
    const characters = Array.from(id);
    const compact = characters.length > 18
      ? `${characters.slice(0, 8).join('')}…${characters.slice(-8).join('')}` : id;
    compactById.set(id, compact);
    if (seen.has(compact)) collisions.add(compact);
    seen.add(compact);
  }
  return (id: string) => {
    const compact = compactById.get(id) ?? id;
    return collisions.has(compact) ? id : compact;
  };
}

function ListingRequestRows({ rows, now, onOpen, listing, registrationChanged, inconsistent, verifiedHistory, showConfirmedGuide, onGuideAction, withdrawalReceipts, target, targetButton }: {
  rows: readonly ServiceRequestDto[];
  now: number;
  onOpen: (request: ServiceRequestDto) => void;
  listing: SharedServiceListing;
  registrationChanged: boolean;
  inconsistent: boolean;
  verifiedHistory: boolean;
  showConfirmedGuide: boolean;
  withdrawalReceipts: readonly ServiceRequestDto[];
  onGuideAction: (action: GuideAction) => boolean;
  target?: ServiceRequestDto;
  targetButton?: Ref<HTMLButtonElement>;
}) {
  const detailsPrefix = useId();
  const t = useMessages(catalogMessages);
  const requests = useMessages(serviceRequestMessages);
  const addressBlocked = registrationChanged || inconsistent;
  const clientReference = compactReferences(rows.map(row => row.clientId));
  const requestReference = compactReferences(rows.map(row => row.id));
  const endpoint = verifiedRequestEndpoint(listing);
  // One registration can have two approvals for this service. Show what
  // each one requested, even when only one can currently be confirmed.
  const onlineOnly = new Set<string>();
  const withOfflineAccess = new Set<string>();
  if (verifiedHistory && endpoint) {
    for (const row of rows) {
      if (row.resource !== endpoint) continue;
      (row.offlineAccess ? withOfflineAccess : onlineOnly).add(row.clientId);
    }
  }
  const onlyActiveRequest = rows.filter(row => {
    const status = requestStatus(row, now);
    return status === 'pending' || status === 'approved';
  }).length === 1;

  // A confirmed app hides the general request guide. Only explain a new request
  // for another registration when its withdrawn row is its sole request here.
  const hasConfirmedApp = !target && verifiedHistory && endpoint && rows.every(row => row.resource === endpoint)
    && rows.some(row => requestHint(row, 'sent', now) === 'confirmationRecorded');
  const repeatedClients = hasConfirmedApp && repeatedLabels(rows.map(row => ({ label: row.clientId, id: row.id })));

  return (
    <ul role="list" className="divide-y divide-border">
      {(target ? [target] : rows).map(row => {
        const status = requestStatus(row, now);
        const receipt = withdrawalReceiptFor(withdrawalReceipts, row);
        const check = verifiedHistory && endpoint && endpoint === row.resource
          ? withdrawalCheckMessage(row) : undefined;
        const requestAgainInApp = repeatedClients && !repeatedClients.has(row.clientId)
          && (check === 'withdrawalCompleted' || check === 'withdrawalNoGrants');
        const hint = receipt ? undefined : requestHint(row, 'sent', now);
        const attempt = !receipt && verifiedHistory && endpoint === row.resource
          ? connectionAttemptHint(row, 'sent', listing.accountId, now) : undefined;
        const appDescriptionId = `${detailsPrefix}-${row.id}-app`;
        const requestDescriptionId = `${detailsPrefix}-${row.id}-request`;
        const withdrawalId = `${detailsPrefix}-${row.id}-withdrawal`;
        const describedBy = `${appDescriptionId} ${requestDescriptionId}${check ? ` ${withdrawalId}` : ''}`;
        const canResume = hint === 'employeeReturnToApp' && endpoint && endpoint === row.resource && !addressBlocked;
        const settings = canResume && verifiedHistory && onlyActiveRequest ? codexWorkSettings(listing, { now, row }) : undefined;
        const canCheckConfirmed = target && hint === 'confirmationRecorded' && endpoint === row.resource && !addressBlocked;
        const canExpandConfirmed = showConfirmedGuide && hint === 'confirmationRecorded' && endpoint && endpoint === row.resource;
        const checkDescriptionId = `${detailsPrefix}-${row.id}-check`;
        const readDescriptionId = `${detailsPrefix}-${row.id}-read`;
        const recoveryDescriptionId = `${detailsPrefix}-${row.id}-recovery`;
        // Older listings may omit the address. A changed registration still invalidates the return step.
        const unverifiedResumeAddress = hint === 'employeeReturnToApp' && !canResume
          && (registrationChanged || listing.requestEndpoint !== undefined);
        const guidance = receipt ? undefined : unverifiedResumeAddress ? t.resumeAddressUnverified
          : hint ? requests[hint]
          : status === 'pending' ? t.listingRequestPending
          : status === 'approved' ? t.listingRequestOwnerApproved
          : undefined;

        return (
          <li key={row.id} className="min-w-0 space-y-2 py-3 first:pt-1 last:pb-0">
            <div className="flex flex-wrap items-start justify-between gap-x-3 gap-y-1">
              <div id={appDescriptionId} className="min-w-0 flex-1 basis-28">
                <bdi className="block text-sm font-medium wrap-anywhere">{row.clientName}</bdi>
                <code title={row.clientId} className="block text-xs text-muted-foreground wrap-anywhere">
                  <bdi>{clientReference(row.clientId)}</bdi>
                </code>
                {row.resource === endpoint && onlineOnly.has(row.clientId) && withOfflineAccess.has(row.clientId) && (
                  <p className="mt-1 text-xs wrap-anywhere">
                    <span className="block text-muted-foreground">{requests.scopes}</span>{' '}
                    <code>korat:mcp</code>{row.offlineAccess && <> <code>offline_access</code></>}
                  </p>
                )}
              </div>
              <Badge variant={status === 'pending' ? 'secondary' : 'outline'}>{requests[status]}</Badge>
            </div>
            <dl className="flex flex-wrap gap-x-4 gap-y-1 text-xs">
              <div className="min-w-0">
                <dt className="inline text-muted-foreground">{requests.expiresAt}</dt>{' '}
                <dd className="inline wrap-anywhere">
                  {accessUntilRevoked(row) ? requests.accessUntilRevoked : <AccessReviewTime value={row.expiresAt} />}
                </dd>
              </div>
              {(status === 'pending' || status === 'approved') && (
                <div className="min-w-0">
                  <dt className="inline text-muted-foreground">{requests.connection}</dt>{' '}
                  <dd className="inline wrap-anywhere">{requests[connectionLimit(row)]}</dd>
                </div>
              )}
              <div id={requestDescriptionId} className="min-w-0">
                <dt className="inline text-muted-foreground">{requests.requestReference}</dt>{' '}
                <dd className="inline wrap-anywhere">
                  <code title={row.id}><bdi>{requestReference(row.id)}</bdi></code>
                </dd>
              </div>
            </dl>
            {check && (
              <div id={withdrawalId} className="space-y-2 text-sm text-muted-foreground">
                <p>{requests[check]}</p>
                {requestAgainInApp && <p>{t.requestAgainInApp}</p>}
              </div>
            )}
            {guidance && <p className="text-sm text-muted-foreground">{guidance}</p>}
            {attempt && <p className="text-sm text-muted-foreground wrap-anywhere">{requests[attempt]}</p>}
            {hint === 'confirmationRecorded' && <p id={checkDescriptionId} className="text-sm text-muted-foreground">{t.confirmedAppCheck}</p>}
            {canCheckConfirmed && (
              <div className="space-y-2 text-sm text-muted-foreground">
                <p id={readDescriptionId}>{t.confirmedAppRead}</p>
                <p id={recoveryDescriptionId}>{t.confirmedAppRecovery}</p>
              </div>
            )}
            {canExpandConfirmed && (
              <ConfirmedGuide key={JSON.stringify([listing.accountId, listing.id, listing.revision, row.id, row.version,
                row.clientId, endpoint, row.expiresAt])} describedBy={describedBy} expiresAt={requestDeadline(row)}
                onGuideAction={onGuideAction} />
            )}
            {canResume && (
              <ResumeGuide key={JSON.stringify([listing.accountId, listing.id, listing.revision, row.id, row.version,
                row.clientId, endpoint, row.expiresAt])} endpoint={endpoint} describedBy={describedBy}
                onGuideAction={onGuideAction} expiresAt={Date.parse(row.expiresAt)} buttonRef={targetButton} settings={settings} />
            )}
            <Button ref={canCheckConfirmed ? targetButton : undefined} type="button" variant="outline" size="sm" className="h-auto min-h-11 whitespace-normal"
              aria-describedby={canCheckConfirmed ? `${describedBy} ${checkDescriptionId} ${readDescriptionId} ${recoveryDescriptionId}` : describedBy}
              onClick={() => onOpen(row)}>
              {t.viewListingRequest}
            </Button>
          </li>
        );
      })}
    </ul>
  );
}
