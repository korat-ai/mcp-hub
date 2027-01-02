import { createContext } from 'react';
import { skipToken, useQuery, type QueryClient } from '@tanstack/react-query';
import { normalizeAccountId } from '@/account/organizationSharing';
import { api, ApiError } from '@/lib/api';
import type { ServiceRequestAction, ServiceRequestDto, ServiceRequestStatus, SharedServiceListing } from '@/types/api';

export type ServiceRequestDirection = 'sent' | 'received';
export type ServiceRequestTarget = { request: ServiceRequestDto; action: ServiceRequestAction };

const statuses: ServiceRequestStatus[] = ['pending', 'approved', 'denied', 'withdrawn', 'expired'];
function guid(value: unknown) {
  const id = typeof value === 'string' ? normalizeAccountId(value) : undefined;
  return id === '00000000-0000-0000-0000-000000000000' ? undefined : id;
}
const hasText = (value: unknown) => typeof value === 'string' && value.trim().length > 0;

function isTimestamp(value: unknown) {
  return typeof value === 'string' && /T.*(?:Z|[+-]\d\d:\d\d)$/.test(value) && Number.isFinite(Date.parse(value));
}

function validRequest(row: ServiceRequestDto | null, role: ServiceRequestDirection, accountId: string) {
  return row && guid(row.id) && guid(row.version) && guid(row.publicationId) && guid(row.revision)
    && guid(row.employeeId) && guid(row.ownerId) && guid(row.employeeId) !== guid(row.ownerId)
    && guid(role === 'sent' ? row.employeeId : row.ownerId) === accountId
    && (row.employeeName === null || hasText(row.employeeName)) && (row.ownerName === null || hasText(row.ownerName))
    && hasText(row.name) && hasText(row.clientId) && hasText(row.clientName) && hasText(row.organizationName)
    && (row.callbackNumber == null || (Number.isSafeInteger(row.callbackNumber) && row.callbackNumber > 0))
    && hasText(row.spaceName) && hasText(row.resource) && typeof row.offlineAccess === 'boolean'
    && (row.mode === 'anonymousHttp' || row.mode === 'localProfile') && statuses.includes(row.status)
    && isTimestamp(row.approvedAt) && isTimestamp(row.submittedAt) && isTimestamp(row.expiresAt);
}

export const withdrawalReceiptsKey = (accountId: string) => ['member-service-withdrawals', accountId] as const;

// The server's acknowledged terminal decision is remembered in this signed-in
// app session. This cache has no reader endpoint and never supplies inbox rows.
export function useWithdrawalReceipts(accountId: string) {
  return useQuery<readonly ServiceRequestDto[]>({
    queryKey: withdrawalReceiptsKey(accountId),
    queryFn: skipToken,
    initialData: [],
    gcTime: Infinity,
    staleTime: Infinity,
  });
}

export function withdrawalReceiptFor(receipts: readonly ServiceRequestDto[] | undefined, row: ServiceRequestDto,
  direction: ServiceRequestDirection = 'sent') {
  return receipts?.find(receipt => guid(receipt.id) === guid(row.id)
    && (direction === 'received' ? guid(receipt.ownerId) === guid(row.ownerId) : guid(receipt.employeeId) === guid(row.employeeId)));
}

export function rememberWithdrawalReceipt(client: QueryClient, accountId: string, request: ServiceRequestDto,
  direction: ServiceRequestDirection = 'sent') {
  client.setQueryData<readonly ServiceRequestDto[]>(withdrawalReceiptsKey(accountId), previous =>
    withdrawalReceiptFor(previous, request, direction) ? previous : [...(previous ?? []), request]);
}

export function confirmsWithdrawal(row: ServiceRequestDto, receipt: ServiceRequestDto) {
  return row.status === 'withdrawn' && guid(row.version) !== guid(receipt.version)
    && guid(row.id) === guid(receipt.id) && sameRequestDetails(row, receipt);
}

export function confirmsOwnerRevocation(row: ServiceRequestDto, receipt: ServiceRequestDto) {
  return row.status === 'withdrawn' && guid(row.version) !== guid(receipt.version)
    && guid(row.id) === guid(receipt.id) && sameRequestBinding(row, receipt)
    && row.confirmation == null && row.canRevokeApproval !== true;
}

export const ownerRevocationAttemptsKey = (accountId: string) => ['owner-revocation-attempts', accountId] as const;
type OwnerRevocationAttempt = ServiceRequestDto & { rejected?: true };

// Keep the exact selection across navigation while a write may have committed.
// A subsequent read is the only way to resolve an attempt with no reply.
export function useOwnerRevocationAttempts(accountId: string) {
  return useQuery<readonly OwnerRevocationAttempt[]>({
    queryKey: ownerRevocationAttemptsKey(accountId), queryFn: skipToken,
    initialData: [], gcTime: Infinity, staleTime: Infinity,
  });
}

export function rememberOwnerRevocationAttempt(client: QueryClient, accountId: string, request: ServiceRequestDto) {
  client.setQueryData<readonly OwnerRevocationAttempt[]>(ownerRevocationAttemptsKey(accountId), previous =>
    withdrawalReceiptFor(previous, request, 'received') ? previous : [...(previous ?? []), request]);
}

export function markOwnerRevocationRejected(client: QueryClient, accountId: string, request: ServiceRequestDto) {
  client.setQueryData<readonly OwnerRevocationAttempt[]>(ownerRevocationAttemptsKey(accountId), previous =>
    previous?.map(attempt => attempt.id === request.id && attempt.version === request.version
      ? { ...attempt, rejected: true as const } : attempt));
}

export function forgetOwnerRevocationAttempt(client: QueryClient, accountId: string, request: ServiceRequestDto) {
  client.setQueryData<readonly OwnerRevocationAttempt[]>(ownerRevocationAttemptsKey(accountId), previous =>
    previous?.filter(receipt => receipt !== request && receipt.id !== request.id));
}

export function reconcileOwnerRevocationAttempts(client: QueryClient, accountId: string, rows: readonly ServiceRequestDto[]) {
  for (const attempt of client.getQueryData<readonly OwnerRevocationAttempt[]>(ownerRevocationAttemptsKey(accountId)) ?? []) {
    const observed = rows.find(row => guid(row.id) === guid(attempt.id));
    if (!observed || !sameRequestBinding(observed, attempt)) continue;
    if (confirmsOwnerRevocation(observed, attempt)) {
      rememberWithdrawalReceipt(client, accountId, attempt, 'received');
      forgetOwnerRevocationAttempt(client, accountId, attempt);
    } else if ((attempt.rejected && requestStatus(observed, Date.now()) === 'approved' && observed.withdrawalCheck == null)
      || availableActions(observed, 'received', Date.now()).includes('revoke')
      || requestStatus(observed, Date.now()) === 'expired') {
      // A fresh approval can only be acted on with a new explicit selection.
      // An older server may omit the capability after an explicit rejection.
      forgetOwnerRevocationAttempt(client, accountId, attempt);
    }
  }
}

// A grant snapshot cannot identify a revoked request by its display names.
// Hide earlier snapshots while the owner's decision is still being reconciled.
export const OwnerRevocationCheckingContext = createContext<'checking' | 'unverified' | undefined>(undefined);

export const serviceRequestsKey = (accountId: string) => ['member-service-requests', accountId] as const;

export function useServiceRequests(accountId: string, enabled: boolean) {
  return useQuery({
    queryKey: serviceRequestsKey(accountId),
    enabled,
    queryFn: async ({ signal }) => {
      const list = await api.organizationSharing.serviceRequests.list(signal);
      if (!list || guid(list.accountId) !== accountId) throw new ApiError(401, 'Account changed');
      if ((list.registrationChanged !== undefined && typeof list.registrationChanged !== 'boolean')
        || !Array.isArray(list.sent) || !Array.isArray(list.received)
        || !list.sent.every(row => validRequest(row, 'sent', accountId))
        || !list.received.every(row => validRequest(row, 'received', accountId))) {
        throw new Error('Invalid service requests');
      }
      const ids = [...list.sent, ...list.received].map(row => guid(row.id));
      if (new Set(ids).size !== ids.length) throw new Error('Duplicate service requests');
      return list;
    },
    retry: false,
    gcTime: 0,
    staleTime: 0,
    refetchOnMount: 'always',
    refetchOnReconnect: false,
    refetchOnWindowFocus: 'always',
  });
}

export function accessUntilRevoked(row: ServiceRequestDto) {
  return row.status === 'approved' && row.accessUntilRevoked === true;
}

// The request's deadline limits its review and confirmation, not access already confirmed.
export function requestDeadline(row: ServiceRequestDto) {
  return accessUntilRevoked(row) ? Infinity : Date.parse(row.expiresAt);
}

// How long the app stays connected is separate from the request deadline and the
// access. It follows from what the app asked for and never promises an endless session.
export function connectionLimit(row: Pick<ServiceRequestDto, 'offlineAccess'>) {
  return row.offlineAccess ? 'connectionRenewable' as const : 'connectionOnline' as const;
}

export function requestStatus(row: ServiceRequestDto, now: number): ServiceRequestStatus {
  return (row.status === 'pending' || row.status === 'approved') && requestDeadline(row) <= now
    ? 'expired' : row.status;
}

export function requestHint(row: ServiceRequestDto, direction: ServiceRequestDirection, now: number) {
  if (requestStatus(row, now) !== 'approved' || row.withdrawalCheck != null) return;
  switch (row.confirmation) {
    case 'returnToApp': return direction === 'sent' ? 'employeeReturnToApp' : 'ownerReturnToApp';
    case 'confirmed': return 'confirmationRecorded';
    case 'otherConfirmed': return 'otherRequestConfirmed';
    case 'unavailable': return 'confirmationUnavailable';
  }
}

export function connectionAttemptHint(row: ServiceRequestDto, direction: ServiceRequestDirection, accountId: string, now: number) {
  if (row.connectionAttemptRecorded === true && validRequest(row, direction, guid(accountId) ?? '')
    && requestHint(row, direction, now) === 'confirmationRecorded') {
    return direction === 'sent' ? 'employeeConnectionAttemptRecorded' : 'ownerConnectionAttemptRecorded';
  }
}

export function withdrawalCheckMessage(request: ServiceRequestDto) {
  if (request.status !== 'withdrawn' || request.confirmation != null) return;
  switch (request.withdrawalCheck) {
    case 'no_grants': return 'withdrawalNoGrants';
    case 'pending': return 'withdrawalPending';
    case 'incomplete': return 'withdrawalIncomplete';
    case 'completed': return 'withdrawalCompleted';
  }
}

export function withdrawalConfirmationHint(row: ServiceRequestDto, now: number) {
  const hint = requestHint(row, 'sent', now);
  return hint === 'employeeReturnToApp' ? 'confirmationNotRecorded' : hint;
}

// The inspector can read the employee's own queue and open a disclosure.
// All writes and uncertainty about their outcome stay with the queue.
export type SentRequestState =
  | { kind: 'checking' | 'unavailable' | 'hidden' }
  | { kind: 'ready'; rows: readonly ServiceRequestDto[]; registrationChanged: boolean };

export const SentRequestsContext = createContext<{
  accountId: string;
  state: SentRequestState;
  withdrawalReceipts: readonly ServiceRequestDto[];
  isCurrent: () => boolean;
  now: number;
  reviewingWithdrawal: boolean;
  refresh?: () => Promise<boolean>;
  open: (request: ServiceRequestDto) => void;
} | null>(null);

export function requestsForListing(rows: readonly ServiceRequestDto[], listing: SharedServiceListing) {
  const sameRevision = rows.filter(row =>
    guid(row.employeeId) === guid(listing.accountId) && guid(row.publicationId) === guid(listing.id)
    && guid(row.revision) === guid(listing.revision));
  const matching = sameRevision.filter(row => row.mode === listing.mode
    && row.approvedAt === listing.approvedAt && row.organizationName === listing.organizationName
    && row.spaceName === listing.spaceName && row.name === listing.name);
  // A rename between the two reads can hide a live request. Do not infer an empty history.
  return { rows: matching, inconsistent: sameRevision.length !== matching.length };
}

export function availableActions(
  row: ServiceRequestDto, direction: ServiceRequestDirection, now: number,
): ServiceRequestAction[] {
  const status = requestStatus(row, now);
  if (direction === 'received' && status === 'pending') return ['approve', 'deny'];
  if (direction === 'received' && status === 'approved' && row.canRevokeApproval === true && row.withdrawalCheck == null) return ['revoke'];
  if (direction === 'sent' && (status === 'pending' || status === 'approved')) return ['withdraw'];
  return [];
}

export function stillReviewable(
  rows: readonly ServiceRequestDto[], direction: ServiceRequestDirection, target: ServiceRequestTarget, now: number,
  allowConcurrentApproval = false,
) {
  const expected = target.request;
  return rows.some(row => row.id === expected.id
    && (row.version === expected.version && row.status === expected.status
        && (target.action !== 'withdraw'
          || withdrawalConfirmationHint(row, now) === withdrawalConfirmationHint(expected, now))
        && (target.action !== 'revoke' || (row.confirmation ?? null) === (expected.confirmation ?? null))
      || allowConcurrentApproval && direction === 'sent' && target.action === 'withdraw'
        && expected.status === 'pending' && row.status === 'approved' && row.version !== expected.version)
    && sameRequestDetails(row, expected)
    && availableActions(row, direction, now).includes(target.action));
}

// A decision can expire between the last render and confirmation, or during its recheck.
export function stillReviewableNow(rows: readonly ServiceRequestDto[], direction: ServiceRequestDirection,
  target: ServiceRequestTarget, allowConcurrentApproval = false) {
  return stillReviewable(rows, direction, target, Date.now(), allowConcurrentApproval);
}

// A later receipt can display updated names for the same request and issuance.
// Keep the stable binding separate from the names reviewed before a decision.
function sameRequestBinding(row: ServiceRequestDto, expected: ServiceRequestDto) {
  return row.employeeId === expected.employeeId && row.ownerId === expected.ownerId && row.clientId === expected.clientId
    && (row.callbackNumber ?? null) === (expected.callbackNumber ?? null)
    && row.publicationId === expected.publicationId && row.revision === expected.revision && row.mode === expected.mode
    && row.resource === expected.resource && row.offlineAccess === expected.offlineAccess
    && row.approvedAt === expected.approvedAt && row.submittedAt === expected.submittedAt && row.expiresAt === expected.expiresAt;
}

export function sameRequestDetails(row: ServiceRequestDto, expected: ServiceRequestDto) {
  return sameRequestBinding(row, expected)
    && row.employeeName === expected.employeeName && row.ownerName === expected.ownerName
    && row.name === expected.name && row.clientName === expected.clientName
    && row.organizationName === expected.organizationName && row.spaceName === expected.spaceName;
}

export function serviceNavigationHint(row: ServiceRequestDto, now: number) {
  const hint = requestHint(row, 'sent', now);
  return hint === 'employeeReturnToApp' || hint === 'confirmationRecorded' ? hint : undefined;
}

export function sameNavigationRequest(row: ServiceRequestDto, expected: ServiceRequestDto, now: number) {
  const hint = serviceNavigationHint(expected, now);
  return hint !== undefined && serviceNavigationHint(row, now) === hint
    && row.id === expected.id && row.version === expected.version && sameRequestDetails(row, expected);
}

// A changed request can lead back to its history, never to the old instructions.
export function canReviewChangedRequest(row: ServiceRequestDto, original: ServiceRequestDto, now: number, observed?: ServiceRequestDto) {
  if (row.id !== original.id || !sameRequestDetails(row, original)) return false;
  // A withdrawal or expiry is final. The server can persist a previously
  // projected expiry with a new version after a subsequent submission.
  if (observed?.status === 'withdrawn' && (row.status !== 'withdrawn' || row.version !== observed.version)) return false;
  if (observed?.status === 'expired' && row.status !== 'expired') return false;
  if (row.status === 'approved') {
    return original.confirmation === 'returnToApp' && row.version === original.version
      && serviceNavigationHint(row, now) === 'confirmationRecorded';
  }
  if (row.confirmation != null) return false;
  // Local time alone can close the guide. Wait for the inbox to report expiry.
  return confirmsWithdrawal(row, original) || (row.status === 'expired' && Date.parse(original.expiresAt) <= now);
}
