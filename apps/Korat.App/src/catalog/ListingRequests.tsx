import { useId } from 'react';
import { requestHint, requestStatus } from '@/account/serviceRequests';
import type { SentRequestState } from '@/account/serviceRequests';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { useMessages } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { formatTimestamp } from '@/lib/time';
import type { ServiceRequestDto, SharedServiceListing } from '@/types/api';
import { RequestGuide } from './RequestGuide';

export function ListingRequests({ state, now, onOpen, listing, onStartGuide }: {
  state: SentRequestState;
  now: number;
  onOpen: (request: ServiceRequestDto) => void;
  listing: SharedServiceListing;
  onStartGuide: () => void;
}) {
  const headingId = useId();
  const t = useMessages(catalogMessages);
  const requests = useMessages(serviceRequestMessages);

  if (state.kind === 'hidden') return null;

  return (
    <section aria-labelledby={headingId} className="min-w-0 space-y-2 border-b border-border pb-3">
      <h4 id={headingId} className="text-sm font-semibold">{t.listingRequests}</h4>
      {state.kind === 'checking' && <p role="status" className="text-sm text-muted-foreground">{requests.checking}</p>}
      {state.kind === 'unavailable' && <p role="status" className="text-sm">{t.listingRequestsUnavailable}</p>}
      {state.kind === 'ready' && (
        <>
          {state.registrationChanged && <p role="status" className="text-sm">{t.listingRequestsRegistrationChanged}</p>}
          {state.rows.length > 0 ? (
            <ListingRequestRows rows={state.rows} now={now} onOpen={onOpen} />
          ) : !state.registrationChanged ? (
            <RequestGuide key={JSON.stringify([listing.accountId, listing.id, listing.revision])}
              listing={listing} onStart={onStartGuide} />
          ) : (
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

function ListingRequestRows({ rows, now, onOpen }: {
  rows: readonly ServiceRequestDto[];
  now: number;
  onOpen: (request: ServiceRequestDto) => void;
}) {
  const detailsPrefix = useId();
  const t = useMessages(catalogMessages);
  const requests = useMessages(serviceRequestMessages);
  const clientReference = compactReferences(rows.map(row => row.clientId));
  const requestReference = compactReferences(rows.map(row => row.id));

  return (
    <ul role="list" className="divide-y divide-border">
      {rows.map(row => {
        const status = requestStatus(row, now);
        const hint = requestHint(row, 'sent', now);
        const appDescriptionId = `${detailsPrefix}-${row.id}-app`;
        const requestDescriptionId = `${detailsPrefix}-${row.id}-request`;
        const guidance = hint ? requests[hint]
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
              </div>
              <Badge variant={status === 'pending' ? 'secondary' : 'outline'}>{requests[status]}</Badge>
            </div>
            <dl className="flex flex-wrap gap-x-4 gap-y-1 text-xs">
              <div className="min-w-0">
                <dt className="inline text-muted-foreground">{requests.expiresAt}</dt>{' '}
                <dd className="inline wrap-anywhere">
                  <time dateTime={row.expiresAt}>{formatTimestamp(row.expiresAt)}</time>
                </dd>
              </div>
              <div id={requestDescriptionId} className="min-w-0">
                <dt className="inline text-muted-foreground">{requests.requestReference}</dt>{' '}
                <dd className="inline wrap-anywhere">
                  <code title={row.id}><bdi>{requestReference(row.id)}</bdi></code>
                </dd>
              </div>
            </dl>
            {guidance && <p className="text-sm text-muted-foreground">{guidance}</p>}
            <Button type="button" variant="outline" size="sm" className="h-auto min-h-11 whitespace-normal"
              aria-describedby={`${appDescriptionId} ${requestDescriptionId}`} onClick={() => onOpen(row)}>
              {t.viewListingRequest}
            </Button>
          </li>
        );
      })}
    </ul>
  );
}
