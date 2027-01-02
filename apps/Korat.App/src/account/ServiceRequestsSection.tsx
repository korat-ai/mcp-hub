import { useCallback, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore } from 'react';
import type { ReactNode } from 'react';
import { onlineManager, useQueryClient } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { ChevronDown, RefreshCw } from 'lucide-react';
import { useMe } from '@/account/hooks';
import { RequestGrantReviewContext } from '@/account/employeeGrants';
import type { RequestGrantReview, RequestGrantTarget } from '@/account/employeeGrants';
import { normalizeAccountId } from '@/account/organizationSharing';
import { advanceDecision, decisionPending, requestDecision, useRequestDecision, type DecisionPhase } from '@/account/requestDecision';
import { accessUntilRevoked, availableActions, connectionAttemptHint, connectionLimit, confirmsOwnerRevocation, confirmsWithdrawal, forgetOwnerRevocationAttempt, markOwnerRevocationRejected, ownerRevocationAttemptsKey, OwnerRevocationCheckingContext, reconcileOwnerRevocationAttempts, rememberOwnerRevocationAttempt, rememberWithdrawalReceipt, requestHint, requestStatus, sameRequestDetails, SentRequestsContext, serviceNavigationHint, serviceRequestsKey, stillReviewable, stillReviewableNow, useOwnerRevocationAttempts, useServiceRequests, useWithdrawalReceipts, withdrawalCheckMessage, withdrawalConfirmationHint, withdrawalReceiptFor, withdrawalReceiptsKey } from '@/account/serviceRequests';
import type { SentRequestState, ServiceRequestDirection, ServiceRequestTarget } from '@/account/serviceRequests';
import { AccessReviewTime } from '@/components/domain/AccessReviewTime';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { useNow } from '@/hooks/useNow';
import { formatMessage, useMessages } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { api, ApiError } from '@/lib/api';
import { repeatedLabels, visibleName } from '@/lib/format';
import { queryKeys } from '@/lib/queryKeys';
import type { MeDto, ServiceRequestDto, ServiceRequestsDto } from '@/types/api';

const titles = { approve: 'approveTitle', deny: 'denyTitle', withdraw: 'withdrawTitle', revoke: 'revokeTitle' } as const;
const hints = { approve: 'approveHint', deny: 'denyHint', withdraw: 'withdrawHint', revoke: 'revokeHint' } as const;
const done = { approve: 'requestApproved', deny: 'requestDenied', withdraw: 'requestWithdrawn', revoke: 'approvalRevoked' } as const;
type Feedback =
  | { kind: 'notice' | 'blocked'; message: keyof typeof serviceRequestMessages.en }
  | { kind: 'success'; message: typeof done[keyof typeof done]; revokedRequestId?: string };

// A fast read can replace a request without ever rendering the checking state.
// Keep its native disclosure only for the same facts, regardless of field order.
function sentRowKey(row: ServiceRequestDto) {
  const facts = { ...row, callbackNumber: row.callbackNumber ?? null, confirmation: row.confirmation ?? null };
  // The check and the historical connection attempt can progress independently of the request's reviewable facts.
  delete facts.withdrawalCheck;
  delete facts.connectionAttemptRecorded;
  return JSON.stringify(facts, Object.keys(facts).sort());
}

type SummaryVisibility = 'hidden' | 'partial' | 'full';

function summaryVisibility(summary: HTMLElement): SummaryVisibility {
  const { top, bottom } = summary.getBoundingClientRect();
  if (top >= 0 && bottom <= window.innerHeight) return 'full';
  const center = (top + bottom) / 2;
  return center >= 0 && center <= window.innerHeight ? 'partial' : 'hidden';
}

function observeNavigation(moved: (event: Event) => void, activate?: (event: KeyboardEvent) => boolean) {
  const navigated = (event: KeyboardEvent) => {
    if ((event.key === ' ' || event.key === 'Enter') && activate?.(event)) return;
    if (['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End', ' '].includes(event.key)) moved(event);
  };
  document.addEventListener('keydown', navigated);
  document.addEventListener('focusin', moved);
  document.addEventListener('pointerdown', moved);
  document.addEventListener('touchmove', moved, { passive: true });
  document.addEventListener('wheel', moved, { passive: true });
  return () => {
    document.removeEventListener('keydown', navigated);
    document.removeEventListener('focusin', moved);
    document.removeEventListener('pointerdown', moved);
    document.removeEventListener('touchmove', moved);
    document.removeEventListener('wheel', moved);
  };
}

// The list is removed while checking. Capture native disclosure state before
// removal, even if the browser has not delivered its asynchronous toggle yet.
function useRequestDisclosures(rows: readonly ServiceRequestDto[], direction: ServiceRequestDirection,
  preserve: boolean, checking: boolean, receipts: readonly ServiceRequestDto[]) {
  // Reuse the same identity for fast and delayed reads, including the request ID.
  // Only the effective status can change on a clock tick.
  const sentKeys = useMemo(() => direction === 'sent'
    ? new Map(rows.map(row => [row.id, sentRowKey(row)])) : undefined, [direction, rows]);
  const disclosures = useRef(new Map<string, HTMLDetailsElement>());
  const saved = useRef<{ choices: Map<string, boolean>; focused?: string; visibility: SummaryVisibility; checking: boolean } | null>(null);
  const anchor = useRef<{ summary: HTMLElement; visibility: SummaryVisibility } | null>(null);
  const listRef = useCallback((list: HTMLUListElement | null) => {
    if (!list || !preserve || !sentKeys) return;
    const elements = disclosures.current;
    // The catalog can shrink in an earlier commit than the inbox. Capture
    // the visible selection before a window-focus/visibility refresh starts.
    let dismissed: HTMLElement | undefined;
    const observe = (event: Event) => {
      if (event.type === 'focus' && event.target !== window) return;
      if (event.type === 'visibilitychange' && document.hidden) return;
      const summary = document.activeElement;
      // Returning to the tab can focus the same summary again without a choice.
      if (summary === dismissed) return;
      anchor.current = summary instanceof HTMLElement && summary.tagName === 'SUMMARY' && list.contains(summary)
        ? { summary, visibility: summaryVisibility(summary) } : null;
    };
    window.addEventListener('focus', observe, true);
    document.addEventListener('visibilitychange', observe, true);
    // The reader can navigate while only the catalog is loading. Home or a
    // swipe can leave the old summary focused until the inbox disappears.
    const selectSummary = (summary: HTMLElement) => {
      dismissed = undefined;
      if (anchor.current?.summary !== summary) anchor.current = null;
    };
    const stopNavigation = observeNavigation(event => {
      // Only a new selection supersedes earlier navigation away.
      if (event.type === 'focusin' || event.type === 'pointerdown') {
        const selected = event.target instanceof Element && event.target.closest('summary');
        if (selected instanceof HTMLElement && list.contains(selected)) {
          if (event.type === 'pointerdown' || selected !== dismissed) selectSummary(selected);
          return;
        }
        if (event.type === 'focusin') dismissed = undefined;
      }
      // A different summary may already have cleared the refresh anchor.
      // Navigation still dismisses restoration of the summary currently focused.
      const focused = document.activeElement;
      if (focused instanceof HTMLElement && focused.tagName === 'SUMMARY' && list.contains(focused)) {
        dismissed = focused;
      }
      anchor.current = null;
    }, event => {
      // Space and Enter activate a focused native summary. Space elsewhere
      // still counts as navigation, including while the list is absent.
      const selected = event.target;
      if (!(selected instanceof HTMLElement) || selected.tagName !== 'SUMMARY'
        || selected !== document.activeElement || !list.contains(selected)) return false;
      selectSummary(selected);
      return true;
    });
    return () => {
      stopNavigation();
      window.removeEventListener('focus', observe, true);
      document.removeEventListener('visibilitychange', observe, true);
      const choices = new Map<string, boolean>();
      let focused: string | undefined;
      let visibility: SummaryVisibility = 'hidden';
      for (const row of rows) {
        const element = elements.get(row.id);
        if (!element || withdrawalReceiptFor(receipts, row)) continue;
        const summary = element.querySelector('summary');
        if (summary && summary !== dismissed && summary === document.activeElement) {
          focused = row.id;
          visibility = anchor.current?.summary === summary ? anchor.current.visibility : summaryVisibility(summary);
        }
        if (element.open || focused === row.id) choices.set(sentKeys.get(row.id)!, element.open);
      }
      saved.current = { choices, focused, visibility, checking: false };
    };
  }, [preserve, rows, receipts, sentKeys]);

  useLayoutEffect(() => {
    const previous = saved.current;
    if (!previous) return;
    if (preserve && checking) {
      previous.checking = true;
      return observeNavigation(() => {
        previous.focused = undefined;
        anchor.current = null;
      });
    }
    saved.current = null;
    if (!preserve || !sentKeys) {
      anchor.current = null;
      return;
    }
    // Ignore ref changes that did not span a check, including ordinary rerenders.
    if (previous.checking) {
      let summaryToRestore: HTMLElement | null = null;
      for (const row of rows) {
        const open = previous.choices.get(sentKeys.get(row.id)!);
        if (open === undefined) continue;
        const element = disclosures.current.get(row.id);
        if (!element || requestStatus(row, Date.now()) === 'expired' || withdrawalReceiptFor(receipts, row)) continue;
        element.open = open;
        if (previous.focused === row.id && document.activeElement === document.body) {
          summaryToRestore = element.querySelector('summary');
        }
      }
      anchor.current = null;
      if (summaryToRestore) {
        summaryToRestore.focus({ preventScroll: true });
        if (previous.visibility !== 'hidden') {
          anchor.current = { summary: summaryToRestore, visibility: previous.visibility };
        }
      }
    }
    // The catalog/listing can start another inbox read after their own response.
    // Preserve the selected summary's visibility goal between those checks,
    // while focus and manual navigation still belong to the same selection.
    const selected = anchor.current;
    if (!selected || document.activeElement !== selected.summary) {
      anchor.current = null;
      return;
    }
    const current = summaryVisibility(selected.summary);
    if (current === 'hidden' || (selected.visibility === 'full' && current !== 'full')) {
      selected.summary.scrollIntoView?.({ block: 'center' });
    }
  }, [checking, preserve, rows, receipts, sentKeys]);
  return { disclosures, listRef, sentKeys };
}

const noRequests: readonly ServiceRequestDto[] = [];
const isOnline = () => onlineManager.isOnline();
const statusOf = (error: unknown) => error instanceof ApiError ? error.status : undefined;
const isAuthError = (error: unknown) => statusOf(error) === 401 || statusOf(error) === 403;

// Compare the visible names only. Preserve the original spelling in the UI and decision.
function visibleLabel(value?: string | null) {
  return visibleName(value?.replace(/\p{Default_Ignorable_Code_Point}/gu, ''));
}

function employeeNameKey(row: ServiceRequestDto) {
  return visibleLabel(row.employeeName) || row.employeeId;
}

function employeeAppLabel(row: ServiceRequestDto) {
  return JSON.stringify([normalizeAccountId(row.employeeId), visibleLabel(row.clientName)]);
}

function canCheckPermission(row: ServiceRequestDto, accountId: string, now: number) {
  // An unconfirmed approval expires. Older inboxes omit the confirmation hint.
  return normalizeAccountId(row.ownerId) === accountId && requestStatus(row, now) === 'approved' && row.withdrawalCheck == null
    && (row.confirmation == null || row.confirmation === 'confirmed');
}

/** One explicit refresh of the received queue for the account reviewing grants. */
export type OwnerInboxRefresh = { accountId: string };

type ServiceRequestsProps = {
  direction: ServiceRequestDirection;
  children?: ReactNode;
  onContinue?: (request: ServiceRequestDto) => void;
  continuing?: boolean;
  onRequestsRefreshed?: () => void;
  onSentRequests?: (rows: readonly ServiceRequestDto[], now: number) => void;
  onReviewStart?: () => void;
  ownerRefresh?: OwnerInboxRefresh;
  reviewPermissions?: boolean;
  onWithdrawalSubmitted?: (request: ServiceRequestDto) => void;
  onWithdrawalSucceeded?: (request: ServiceRequestDto) => void;
};

export function ServiceRequestsSection(props: ServiceRequestsProps) {
  const { direction, children } = props;
  const t = useMessages(serviceRequestMessages);
  const me = useMe();
  const accountId = typeof me.data?.userId === 'string' ? normalizeAccountId(me.data.userId) : undefined;
  if (!accountId && direction === 'received' && me.isError && !isAuthError(me.error)) {
    return (
      <div className="space-y-2">
        <p role="alert" className="text-sm text-destructive">{t.accountLoadFailed}</p>
        <Button type="button" variant="outline" className="h-auto min-h-10 whitespace-normal"
          disabled={me.isFetching} onClick={() => void me.refetch({ cancelRefetch: false })}>
          <RefreshCw aria-hidden="true" /> {t.retryAccount}
        </Button>
      </div>
    );
  }
  return accountId ? (
    <RequestsForAccount key={accountId} accountId={accountId} me={me} {...props} />
  ) : children;
}

function RequestsForAccount({
  accountId, direction, me, children, onContinue, continuing, onRequestsRefreshed, onReviewStart, ownerRefresh,
  onSentRequests, onWithdrawalSubmitted, onWithdrawalSucceeded, reviewPermissions,
}: ServiceRequestsProps & {
  accountId: string;
  me: ReturnType<typeof useMe>;
}) {
  const t = useMessages(serviceRequestMessages);
  const catalog = useMessages(catalogMessages);
  const headingId = useId();
  const queryClient = useQueryClient();
  const decision = useRequestDecision(accountId, direction);
  const [localBusy, setBusy] = useState<'refresh' | 'write'>();
  const busy = decisionPending(decision) ? 'write' : localBusy;
  // A returning view must not start a read that predates the POST's outcome.
  const query = useServiceRequests(accountId, me.isSuccess && (decision.phase !== 'pending' || localBusy === 'write'));
  const { refetch, isFetchedAfterMount } = query;
  const { data: withdrawalReceipts = noRequests } = useWithdrawalReceipts(accountId);
  const receiptKey = withdrawalReceiptsKey(accountId);
  const { data: ownerRevocationAttempts = noRequests } = useOwnerRevocationAttempts(accountId);
  const attemptKey = ownerRevocationAttemptsKey(accountId);
  // A request may already have expired between the previous tick and receipt.
  const now = Math.max(useNow(1_000), query.dataUpdatedAt);
  const heading = useRef<HTMLHeadingElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const epoch = useRef(0);
  const running = useRef(false);
  const [seen, setSeen] = useState(false);
  const [confirmation, setConfirmation] = useState<ServiceRequestTarget>();
  const [grantTarget, setGrantTarget] = useState<RequestGrantTarget>();
  const [localFeedback, setFeedback] = useState<Feedback>();
  const feedback: Feedback | undefined = decision.phase === 'writeFailed' || decision.phase === 'authRequired'
    ? { kind: 'blocked', message: decision.phase } : localFeedback;
  // Mounting already reads the new account; an older signal must not trigger
  // another account's refresh or survive a round trip through account changes.
  const [handledOwnerRefresh, setHandledOwnerRefresh] = useState(ownerRefresh);
  const pendingOwnerRefresh = direction === 'received' && ownerRefresh?.accountId === accountId
    && ownerRefresh !== handledOwnerRefresh ? ownerRefresh : undefined;

  useEffect(() => () => { epoch.current++; }, []);

  const subscribeOnline = useCallback((notify: () => void) => onlineManager.subscribe(online => {
    if (!online) {
      epoch.current++;
      void queryClient.cancelQueries({ queryKey: serviceRequestsKey(accountId), exact: true });
    } else if (requestDecision(queryClient, accountId, direction).phase !== 'pending') {
      void refetch({ cancelRefetch: false });
    }
    notify();
  }), [accountId, direction, queryClient, refetch]);
  const online = useSyncExternalStore(subscribeOnline, isOnline);
  const offline = !online || query.isPaused || me.isPaused;
  const refreshing = me.isFetching || query.isFetching || Boolean(pendingOwnerRefresh && me.isSuccess && online);
  const authRequired = isAuthError(me.error) || isAuthError(query.error) || feedback?.message === 'authRequired';
  const available = !offline && !busy && !authRequired && feedback?.kind !== 'blocked'
    && me.isSuccess && query.isSuccess && query.isFetchedAfterMount;
  const ready = available && !refreshing;
  const employeeReviewEnabled = direction === 'received' && reviewPermissions
    && me.data?.employeeGrantReviewEnabled === true;
  if (grantTarget && !employeeReviewEnabled) setGrantTarget(undefined);
  const availabilityStatus = statusOf(query.error);
  // A cached identity can fail to refresh before the first inbox read.
  // Preserve the generic outcome and its manual retry without showing rows.
  const visible = decision.phase !== 'idle' || query.isFetchedAfterMount && (query.isSuccess || query.isError && availabilityStatus !== 404);
  const rows = ready ? query.data[direction] : noRequests;
  const preserveSent = available && direction === 'sent' && !continuing && !confirmation
    && decision.phase === 'idle' && !query.data.registrationChanged;
  const { disclosures, listRef, sentKeys } = useRequestDisclosures(rows, direction, preserveSent, refreshing, withdrawalReceipts);
  const inboxRead = sentKeys && queryClient.getQueryState(serviceRequestsKey(accountId))?.dataUpdateCount;
  // Compare the labels actually shown, including the original selection while a revocation is unconfirmed.
  const displayed = rows.map(observed => {
    const receipt = withdrawalReceiptFor(withdrawalReceipts, observed, direction)
      ?? (direction === 'received' ? withdrawalReceiptFor(ownerRevocationAttempts, observed, direction) : undefined);
    const staleOwnerReceipt = direction === 'received' && receipt && !confirmsOwnerRevocation(observed, receipt);
    const row = staleOwnerReceipt ? receipt : observed;
    const subtitle = [row.organizationName, row.spaceName, row.clientName].join(' · ');
    const label = JSON.stringify([visibleLabel(row.name), visibleLabel(subtitle)]);
    return { row, receipt, staleOwnerReceipt, subtitle, label };
  });
  const ambiguousApps = repeatedLabels(displayed.map(({ row }) => ({ label: employeeAppLabel(row), id: row.clientId })));
  const ambiguousRequests = repeatedLabels(displayed.map(({ row, label }) => ({ label, id: row.id })));
  const ambiguousConnections = repeatedLabels(displayed.map(({ row, label }) => ({ label, id: String(row.offlineAccess) })));
  const ambiguousPublications = repeatedLabels(displayed.map(({ row, label }) => ({ label, id: row.publicationId })));
  const employeeIdsByName = new Map<string, Set<string>>();
  for (const { row } of displayed) {
    if (direction === 'received') {
      const name = employeeNameKey(row);
      const ids = employeeIdsByName.get(name) ?? new Set<string>();
      ids.add(normalizeAccountId(row.employeeId) ?? row.employeeId);
      employeeIdsByName.set(name, ids);
    }
  }
  if (!seen && visible) setSeen(true);

  const active = confirmation && !withdrawalReceiptFor(withdrawalReceipts, confirmation.request, direction)
    && !(direction === 'received' && withdrawalReceiptFor(ownerRevocationAttempts, confirmation.request, direction))
    && stillReviewable(rows, direction, confirmation, now) ? confirmation : undefined;
  if (confirmation && !active) setConfirmation(undefined);
  const revocationHint = active?.action === 'revoke' ? requestHint(active.request, 'received', now) : undefined;
  const confirmationHint = active?.action === 'withdraw' ? withdrawalConfirmationHint(active.request, now)
    : revocationHint === 'ownerReturnToApp' ? 'confirmationNotRecorded'
      : revocationHint === 'confirmationUnavailable' ? 'ownerConfirmationUnavailable' : revocationHint;

  const verifiedAccount = useCallback(() => {
    const account = queryClient.getQueryState<MeDto>(queryKeys.auth.me());
    return account?.status === 'success' && account.fetchStatus === 'idle' && typeof account.data?.userId === 'string'
      && normalizeAccountId(account.data.userId) === accountId;
  }, [queryClient, accountId]);

  // A focus or account recovery can start an inbox read before the POST
  // settles. Replace that older snapshot in the original view. On return,
  // join the mount read: this view stayed disabled while the POST was pending.
  useEffect(() => {
    if (decision.phase !== 'checking' || !online || me.isPending) return;
    let active = true;
    function finish(result?: Awaited<ReturnType<typeof refetch>>) {
      if (!active || !isOnline() || requestDecision(queryClient, accountId, direction) !== decision) return;
      if (direction === 'received' && result?.isSuccess && verifiedAccount()) {
        reconcileOwnerRevocationAttempts(queryClient, accountId, result.data.received);
      }
      advanceDecision(queryClient, accountId, direction, decision, 'idle');
    }
    if (me.isError) finish();
    else void refetch({ cancelRefetch: isFetchedAfterMount }).then(finish, () => finish());
    return () => { active = false; };
  }, [decision, direction, online, me.isPending, me.isError, refetch, isFetchedAfterMount, queryClient, accountId, verifiedAccount]);

  function hasWithdrawalReceipt(row: ServiceRequestDto) {
    return Boolean(withdrawalReceiptFor(queryClient.getQueryData<readonly ServiceRequestDto[]>(receiptKey), row, direction)
      || direction === 'received' && withdrawalReceiptFor(queryClient.getQueryData<readonly ServiceRequestDto[]>(attemptKey), row, direction));
  }

  async function recheck(target?: ServiceRequestTarget) {
    if (!isOnline() || running.current) return;
    const previous = requestDecision(queryClient, accountId, direction);
    if (decisionPending(previous) || (target && previous.phase !== 'idle')) return;
    if (target && (!ready || !verifiedAccount() || hasWithdrawalReceipt(target.request) || !stillReviewableNow(rows, direction, target))) return;
    const operation = target ? advanceDecision(queryClient, accountId, direction, previous, 'pending', target.action === 'revoke' ? true : undefined) : undefined;
    if (target && !operation) return;
    running.current = true;
    let outcome: DecisionPhase = 'idle';
    setBusy(target ? 'write' : 'refresh');
    setConfirmation(undefined);
    setFeedback(undefined);
    const operationEpoch = epoch.current;
    const current = () => isOnline() && epoch.current === operationEpoch;
    let posting = false;

    try {
      const account = await me.refetch({ cancelRefetch: false, throwOnError: true });
      if (!current()) return;
      if (typeof account.data?.userId !== 'string' || normalizeAccountId(account.data.userId) !== accountId) {
        throw new ApiError(401, 'Account changed');
      }

      // Read the current request and work-SSO authority before posting the decision.
      const latest = await refetch({ throwOnError: true });
      if (!current()) return;
      if (!target) {
        if (verifiedAccount()) {
          if (direction === 'received' && latest.data) reconcileOwnerRevocationAttempts(queryClient, accountId, latest.data.received);
          if (previous.phase !== 'idle') advanceDecision(queryClient, accountId, direction, previous, 'idle');
          onRequestsRefreshed?.();
        }
        return;
      }
      // A focus or visibility change can start another account check while
      // the request is being re-read. Join that check, then require the same
      // settled account and the exact, still-current request before posting.
      while (queryClient.getQueryState(queryKeys.auth.me())?.fetchStatus === 'fetching') {
        const checked = await me.refetch({ cancelRefetch: false, throwOnError: true });
        if (!current()) return;
        if (typeof checked.data?.userId !== 'string' || normalizeAccountId(checked.data.userId) !== accountId) {
          throw new ApiError(401, 'Account changed');
        }
      }
      if (!verifiedAccount() || requestDecision(queryClient, accountId, direction) !== operation) throw new ApiError(401, 'Account changed');
      const cached = queryClient.getQueryState<ServiceRequestsDto>(serviceRequestsKey(accountId));
      if (cached?.status !== 'success' || cached.fetchStatus !== 'idle' || cached.data !== latest.data
        || !latest.data || hasWithdrawalReceipt(target.request) || !stillReviewableNow(latest.data[direction], direction, target, true)) {
        setFeedback({ kind: 'notice', message: 'changed' });
        return;
      }

      const { request, action } = target;
      // The server checks the original pending version if approval won a withdrawal race.
      posting = true;
      outcome = 'writeFailed';
      if (direction === 'sent' && action === 'withdraw') onWithdrawalSubmitted?.(request);
      if (action === 'revoke') rememberOwnerRevocationAttempt(queryClient, accountId, request);
      await api.organizationSharing.serviceRequests.update(request.id, action, { accountId, version: request.version });
      outcome = 'checking';
      if ((action === 'withdraw' || action === 'revoke') && requestDecision(queryClient, accountId, direction) === operation) {
        // The operation belongs to the initiating account, even if another
        // account is now visible. Sign-out clears the operation and receipts.
        rememberWithdrawalReceipt(queryClient, accountId, request, direction);
        if (action === 'revoke') forgetOwnerRevocationAttempt(queryClient, accountId, request);
      }
      if (!current()) return;
      setFeedback({ kind: 'success', message: done[action], revokedRequestId: action === 'revoke' ? request.id : undefined });
      if (direction === 'sent' && action === 'withdraw') onWithdrawalSucceeded?.(request);
      await refetch();
      if (current()) outcome = 'idle';
    } catch (error) {
      const status = statusOf(error);
      if (isAuthError(error)) outcome = 'authRequired';
      else if (posting && (status === 404 || status === 409)) {
        outcome = 'checking';
        if (target?.action === 'revoke' && requestDecision(queryClient, accountId, direction) === operation) {
          markOwnerRevocationRejected(queryClient, accountId, target.request);
        }
      }
      if (!current()) return;
      if (isAuthError(error)) {
        setFeedback({ kind: 'blocked', message: 'authRequired' });
      } else if (status === 404 || status === 409) {
        setFeedback({ kind: 'notice', message: 'changed' });
        if (posting) {
          const result = await refetch();
          if (current()) {
            if (direction === 'received' && result.isSuccess && verifiedAccount()) {
              reconcileOwnerRevocationAttempts(queryClient, accountId, result.data.received);
            }
            outcome = 'idle';
          }
        }
      } else {
        setFeedback({ kind: 'blocked', message: posting ? 'writeFailed' : 'loadFailed' });
      }
    } finally {
      running.current = false;
      setBusy(undefined);
      if (operation) advanceDecision(queryClient, accountId, direction, operation, outcome);
    }
  }

  // A read already in flight when a listing or grant review was requested may
  // predate it. Do not interrupt a decision's own recheck or POST.
  const refreshCurrentRequests = useCallback(async () => {
    if (running.current || !isOnline()) return false;
    const key = serviceRequestsKey(accountId);
    const before = queryClient.getQueryState(key)?.dataUpdateCount ?? 0;
    void queryClient.cancelQueries({ queryKey: key, exact: true });
    const result = await refetch();
    const success = result.isSuccess && (queryClient.getQueryState(key)?.dataUpdateCount ?? 0) > before;
    if (direction === 'received' && success && result.data && verifiedAccount()
      && requestDecision(queryClient, accountId, direction).phase === 'idle') {
      reconcileOwnerRevocationAttempts(queryClient, accountId, result.data.received);
    }
    return success;
  }, [accountId, direction, queryClient, refetch, verifiedAccount]);

  useEffect(() => {
    if (!pendingOwnerRefresh || !online || busy || running.current || !me.isSuccess || me.isFetching || !verifiedAccount()) return;
    let current = true;
    function finish(success: boolean) {
      if (!current) return;
      setHandledOwnerRefresh(pendingOwnerRefresh);
      // A new observation can retire old success/change receipts, but it
      // cannot establish the outcome of an unsuccessful decision POST.
      setFeedback(previous => previous?.message === 'writeFailed' || (!success && previous?.kind === 'blocked')
        ? previous : undefined);
    }
    void refreshCurrentRequests().then(finish, () => finish(false));
    return () => { current = false; };
  }, [pendingOwnerRefresh, online, busy, me.isSuccess, me.isFetching, verifiedAccount, refreshCurrentRequests]);

  function isCurrent() {
    const current = queryClient.getQueryState<ServiceRequestsDto>(serviceRequestsKey(accountId));
    return ready && !running.current && isOnline() && verifiedAccount()
      && current?.status === 'success' && current.fetchStatus === 'idle' && current.data === query.data
      && queryClient.getQueryData<readonly ServiceRequestDto[]>(receiptKey) === withdrawalReceipts
      && (direction === 'sent' || queryClient.getQueryData<readonly ServiceRequestDto[]>(attemptKey) === ownerRevocationAttempts);
  }

  // The employee may refresh the inbox while the listing is unavailable.
  useEffect(() => {
    if (direction === 'sent' && ready && !query.data.registrationChanged && !running.current && verifiedAccount()) {
      onSentRequests?.(rows, now);
    }
  }, [direction, ready, query.data, verifiedAccount, onSentRequests, rows, now]);

  function openRequest(request: ServiceRequestDto) {
    if (!isCurrent() || !rows.includes(request)) return;
    const disclosure = disclosures.current.get(request.id);
    if (!disclosure) return;
    disclosure.open = true;
    const summary = disclosure.querySelector('summary');
    summary?.focus();
    summary?.scrollIntoView?.({ block: 'center' });
  }

  // Only the current result can point back to a request. An older receipt
  // or a new approval of the same service cannot stand in for the fresh row.
  const revokedId = direction === 'received' && feedback?.kind === 'success' ? feedback.revokedRequestId : undefined;
  const revokedReceipt = revokedId && withdrawalReceipts.find(receipt => receipt.id === revokedId);
  const revokedRequest = revokedReceipt && rows.find(row => confirmsOwnerRevocation(row, revokedReceipt));

  const hidden = availabilityStatus === 404;
  const showSignIn = !offline && !refreshing && authRequired;
  const returnUrl = encodeURIComponent(direction === 'sent' ? '/app/catalog' : '/app/grants');
  const problem = offline ? 'offline' : busy || refreshing ? undefined : authRequired ? 'authRequired'
    : feedback?.kind === 'blocked' ? feedback.message : query.isError || me.isError ? 'loadFailed' : undefined;

  function currentGrantRequest(target: RequestGrantTarget, time: number) {
    const { request } = target;
    return rows.some(row => row.id === request.id && row.version === request.version
      && sameRequestDetails(row, request) && !hasWithdrawalReceipt(row) && canCheckPermission(row, accountId, time));
  }

  function isGrantRequestCurrent(time: number) {
    return Boolean(grantTarget && isCurrent() && queryClient.getQueryData<MeDto>(queryKeys.auth.me())?.employeeGrantReviewEnabled === true
      && currentGrantRequest(grantTarget, time));
  }

  const grantReview: RequestGrantReview | undefined = employeeReviewEnabled && grantTarget ? {
    target: grantTarget,
    // A fresh account or inbox read must finish before the card can be checked again.
    availability: !ready && !problem && !hidden ? 'checking'
      : currentGrantRequest(grantTarget, now) ? 'ready' : 'unavailable',
    isCurrent: isGrantRequestCurrent,
    close: () => setGrantTarget(undefined),
  } : undefined;

  const section = (!seen && !visible) || hidden ? null : (
    <section aria-labelledby={headingId} className="min-w-0 space-y-3" data-service-requests={direction}>
      <header className="flex flex-wrap items-center justify-between gap-2">
        <h3 ref={heading} id={headingId} tabIndex={-1} className="text-lg font-semibold tracking-tight">{t[direction]}</h3>
        <Button type="button" variant="outline" className="h-auto min-h-10 max-w-full whitespace-normal aria-disabled:opacity-50"
          aria-disabled={offline || refreshing || Boolean(busy)} onClick={() => {
            if (!refreshing) void recheck();
          }}>
          <RefreshCw aria-hidden="true" /> {t.refresh}
        </Button>
      </header>
      {problem && <p role="alert" className="text-sm text-destructive">{t[problem]}</p>}
      {!problem && (busy || refreshing) && (
        <p role="status" className="text-sm text-muted-foreground">{t[busy === 'write' ? 'saving' : 'checking']}</p>
      )}
      {!offline && !busy && !pendingOwnerRefresh && feedback?.kind === 'notice' && <p role="alert" className="text-sm">{t[feedback.message]}</p>}
      {!offline && !busy && !pendingOwnerRefresh && feedback?.kind === 'success' && (
        <div className="flex flex-wrap items-center gap-x-3">
          <p role="status" id={`${headingId}-result`} className="text-sm">{t[feedback.message]}</p>
          {revokedRequest && (
            <Button type="button" variant="link" className="h-auto min-h-11 max-w-full whitespace-normal px-0"
              aria-describedby={`${headingId}-result`} onClick={() => openRequest(revokedRequest)}>
              {catalog.viewListingRequest}
            </Button>
          )}
        </div>
      )}
      {showSignIn && (
        <Button asChild variant="outline" className="min-h-10 h-auto whitespace-normal">
          <a href={`/signin/korat?returnUrl=${returnUrl}`}>{t.signIn}</a>
        </Button>
      )}
      {ready && direction === 'sent' && query.data.registrationChanged && (
        <p role="status" className="text-sm">{t.registrationChanged}</p>
      )}
      {ready && rows.length === 0 && <p className="text-sm text-muted-foreground">{t.empty}</p>}
      {direction === 'received' && rows.length > 0 && (
        <Button asChild variant="link" className="h-auto min-h-10 max-w-full justify-start px-0 text-left whitespace-normal">
          <Link to="/account/sharing">{t.manageEmployeeAccess}</Link>
        </Button>
      )}
      {rows.length > 0 && (
        <ul ref={listRef} className="space-y-2">
          {displayed.map(({ row, receipt, staleOwnerReceipt, subtitle, label }) => {
            const status = requestStatus(row, now);
            const check = !query.data?.registrationChanged && (!receipt || (direction === 'received'
              ? confirmsOwnerRevocation(row, receipt) : confirmsWithdrawal(row, receipt)))
              ? withdrawalCheckMessage(row) : undefined;
            // A registration change invalidates the next step, but not a recorded confirmation.
            const requestStep = receipt ? undefined : requestHint(row, direction, now);
            const hint = requestStep === 'employeeReturnToApp' && query.data?.registrationChanged ? undefined : requestStep;
            const showRegistration = (direction === 'received' || hint === 'employeeReturnToApp')
              && ambiguousApps.has(employeeAppLabel(row));
            const attempt = !receipt && !query.data?.registrationChanged
              ? connectionAttemptHint(row, direction, accountId, now) : undefined;
            const ownerUnavailableHint = direction === 'received' && hint === 'confirmationUnavailable';
            const hintMessage = ownerUnavailableHint ? t.ownerConfirmationUnavailable : hint && t[hint];
            const nameKey = direction === 'received' ? employeeNameKey(row) : row.employeeId;
            const showEmployeeName = nameKey !== row.employeeId;
            const showEmployeeId = staleOwnerReceipt || !showEmployeeName || (employeeIdsByName.get(nameKey)?.size ?? 0) > 1;
            const summaryId = `${headingId}-${row.id}`;
            // An expiry tick updates the current summary in place. Only a new
            // response can invalidate its selection without a checking render.
            const resetOnRead = query.data?.registrationChanged || receipt || requestStatus(row, query.dataUpdatedAt) === 'expired';
            const itemKey = sentKeys ? `${sentKeys.get(row.id)}:${resetOnRead ? inboxRead : 'current'}` : row.id;
            const navigation = direction === 'sent' && onContinue && !query.data?.registrationChanged
              && (hint === 'employeeReturnToApp' || hint === 'confirmationRecorded') && (
                <Button type="button" variant="outline" className="h-auto min-h-11 whitespace-normal"
                  aria-describedby={summaryId} disabled={continuing} onClick={() => {
                    if (!isCurrent() || hasWithdrawalReceipt(row) || serviceNavigationHint(row, Date.now()) !== hint) {
                      setFeedback({ kind: 'notice', message: 'instructionsUnavailable' });
                      return;
                    }
                    setFeedback(undefined);
                    onContinue(row);
                  }}>
                  {hint === 'confirmationRecorded' ? catalog.viewConfirmedService : t.continueInstructions}
                </Button>
              );
            return (
              <li key={itemKey} className="overflow-hidden rounded-xl border border-border bg-card">
                <details data-request-id={row.id} className="group" ref={element => {
                  if (element) disclosures.current.set(row.id, element);
                  else disclosures.current.delete(row.id);
                }}>
                  <summary id={summaryId} className="flex min-h-12 cursor-pointer list-none flex-wrap items-center justify-between gap-2 px-3 py-2.5 outline-none focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-ring sm:px-4 [&::-webkit-details-marker]:hidden">
                    <span className="min-w-0 flex-1 basis-32">
                      <span className="block text-sm font-semibold wrap-anywhere">{row.name}</span>
                      <span className="block text-xs text-muted-foreground wrap-anywhere">{subtitle}</span>
                      {direction === 'received' && (
                        <span className="block text-xs text-muted-foreground wrap-anywhere">
                          {t.employee}: {showEmployeeName && <bdi className="wrap-anywhere">{row.employeeName}</bdi>}
                          {showEmployeeId && <>{showEmployeeName && ' '}<bdi dir="ltr" className="font-mono wrap-anywhere">{row.employeeId}</bdi></>}
                        </span>
                      )}
                      {ambiguousPublications.has(label) && (
                        <span className="block text-xs text-muted-foreground wrap-anywhere">{t.publication} <Reference id={row.publicationId} /></span>
                      )}
                      {ambiguousConnections.has(label) && (
                        <span className="block text-xs text-muted-foreground wrap-anywhere">{t.connection}: {t[connectionLimit(row)]}</span>
                      )}
                      {(staleOwnerReceipt || ambiguousRequests.has(label)) && (
                        <span className="block text-xs text-muted-foreground wrap-anywhere">{t.requestReference} <Reference id={row.id} /></span>
                      )}
                    </span>
                    <span className="flex min-w-0 max-w-full items-center gap-2">
                      <Badge className="h-auto min-w-0 whitespace-normal wrap-anywhere" variant={status === 'pending' ? 'secondary' : 'outline'}>{staleOwnerReceipt ? t.revocationAwaitingRead : t[status]}</Badge>
                      <ChevronDown aria-hidden="true" className="size-4 text-muted-foreground group-open:rotate-180" />
                    </span>
                    {showRegistration && (
                      <span className="min-w-0 basis-full text-xs text-muted-foreground wrap-anywhere">
                        {t.client}
                        <bdi dir="ltr" className="block font-mono text-foreground wrap-anywhere">{row.clientId}</bdi>
                      </span>
                    )}
                    {direction === 'sent' && receipt && !confirmsWithdrawal(row, receipt) && (
                      <span className="min-w-0 basis-full text-sm text-muted-foreground wrap-anywhere">{t.changed}</span>
                    )}
                    {hintMessage && (
                      <span className="min-w-0 basis-full text-sm text-muted-foreground wrap-anywhere">{hintMessage}</span>
                    )}
                    {attempt && (
                      <span className="min-w-0 basis-full text-sm text-muted-foreground wrap-anywhere">{t[attempt]}</span>
                    )}
                    {direction === 'sent' && hint === 'confirmationRecorded' && (
                      <span className="min-w-0 basis-full text-sm text-muted-foreground wrap-anywhere">{catalog.confirmedAppCheck}</span>
                    )}
                  </summary>
                  <div className="space-y-3 border-t border-border px-3 py-3 sm:px-4">
                    {hint === 'confirmationRecorded' && navigation}
                    {ownerUnavailableHint && (
                      <p className="text-sm text-muted-foreground wrap-anywhere">{t.ownerSourceCheck}</p>
                    )}
                    <RequestFacts request={row} withdrawalMessage={check && t[check]} />
                    <div className="flex flex-wrap gap-2">
                      {employeeReviewEnabled && !receipt && canCheckPermission(row, accountId, now) && (
                        <Button type="button" variant="outline" className="h-auto min-h-11 max-w-full whitespace-normal" onClick={() => {
                          if (!isCurrent() || queryClient.getQueryData<MeDto>(queryKeys.auth.me())?.employeeGrantReviewEnabled !== true
                            || !canCheckPermission(row, accountId, Date.now())) return;
                          setGrantTarget({ kind: 'request', request: { ...row } });
                        }}>
                          {t.checkPermission}
                        </Button>
                      )}
                      {hint === 'employeeReturnToApp' && navigation}
                      {!receipt && availableActions(row, direction, now).map(action => (
                        <Button key={action} type="button" variant={action === 'approve' ? 'default' : 'outline'}
                          className="min-h-11 h-auto max-w-full whitespace-normal wrap-anywhere" onClick={event => {
                            if (running.current || !isOnline() || !verifiedAccount() || hasWithdrawalReceipt(row)
                              || (action === 'revoke' && !isCurrent()) || !availableActions(row, direction, Date.now()).includes(action)) return;
                            trigger.current = event.currentTarget;
                            onReviewStart?.();
                            setConfirmation({ request: { ...row }, action });
                          }}>
                          {t[action]}
                        </Button>
                      ))}
                    </div>
                  </div>
                </details>
              </li>
            );
          })}
        </ul>
      )}
      <ConfirmDialog open={Boolean(active)} onOpenChange={open => { if (!open) setConfirmation(undefined); }}
        title={active ? formatMessage(t[titles[active.action]], { service: active.request.name }) : ''}
        description={active ? t[hints[active.action]] : undefined}
        confirmLabel={active ? t[active.action] : ''}
        destructive={active?.action !== 'approve'}
        focusTitleOnOpen
        onConfirm={() => { if (active) void recheck(active); }}
        onCloseAutoFocus={event => {
          event.preventDefault();
          if (trigger.current?.isConnected) trigger.current.focus();
          else heading.current?.focus();
        }}>
        {active && (
          <RequestFacts request={active.request} review={{ confirmation: confirmationHint && t[confirmationHint] }} />
        )}
      </ConfirmDialog>
    </section>
  );

  if (direction !== 'sent') {
    const ownerReceipts = withdrawalReceipts.filter(receipt => normalizeAccountId(receipt.ownerId) === accountId);
    const ownerSelections = [...ownerReceipts, ...ownerRevocationAttempts];
    // A disappeared request must not prevent the owner from reviewing other
    // current grants. Keep its receipt to guard against a delayed return.
    const staleSelection = rows.some(row => {
      const receipt = withdrawalReceiptFor(ownerSelections, row, direction);
      return receipt && !confirmsOwnerRevocation(row, receipt);
    });
    const checkingRevocation = decision.ownerRevocation && decisionPending(decision) || ownerSelections.length > 0 && refreshing
      ? 'checking' : decision.ownerRevocation || staleSelection || ownerSelections.length > 0 && !ready
        ? 'unverified' : undefined;
    return (
      <>
        {section}
        <OwnerRevocationCheckingContext.Provider value={checkingRevocation}>
          <RequestGrantReviewContext.Provider value={grantReview}>{children}</RequestGrantReviewContext.Provider>
        </OwnerRevocationCheckingContext.Provider>
      </>
    );
  }
  const state: SentRequestState = hidden ? { kind: 'hidden' }
    : ready ? { kind: 'ready', rows, registrationChanged: query.data.registrationChanged === true }
      : problem ? { kind: 'unavailable' } : { kind: 'checking' };
  // An inspector opened during a manual refresh must wait for it, then
  // verify the inbox again. The earlier operation cannot cover that visit.
  const refresh = busy || feedback?.kind === 'blocked' ? undefined : refreshCurrentRequests;
  return (
    <>
      <SentRequestsContext.Provider value={{ accountId, now, state, withdrawalReceipts, refresh,
        reviewingWithdrawal: Boolean(active), isCurrent, open: openRequest }}>
        {children}
      </SentRequestsContext.Provider>
      {section}
    </>
  );
}

function RequestFacts({ request, review, withdrawalMessage }: {
  request: ServiceRequestDto;
  review?: { confirmation?: string };
  withdrawalMessage?: string;
}) {
  const t = useMessages(serviceRequestMessages);
  return (
    <dl className="grid min-w-0 gap-x-5 gap-y-2.5 text-sm min-[480px]:grid-cols-2">
      <Fact label={t.requestReference}><Reference id={request.id} /></Fact>
      {withdrawalMessage && <Fact label={t.withdrawalCheck}>{withdrawalMessage}</Fact>}
      {review?.confirmation && <Fact label={t.appConfirmation}>{review.confirmation}</Fact>}
      <Fact label={t.employee}><Reference id={request.employeeId} label={request.employeeName} /></Fact>
      <Fact label={t.owner}><Reference id={request.ownerId} label={request.ownerName} /></Fact>
      <Fact label={t.client}><Reference id={request.clientId} label={request.clientName} /></Fact>
      {request.callbackNumber != null && <Fact label={t.callbackNumber}>{request.callbackNumber}</Fact>}
      <Fact label={t.organization}>{request.organizationName}</Fact>
      <Fact label={t.space}>{request.spaceName}</Fact>
      <Fact label={t.mode}>{t[request.mode]}</Fact>
      <Fact label={t.publication}><Reference id={request.publicationId} /></Fact>
      <Fact label={t.revision}><Reference id={request.revision} /></Fact>
      <Fact label={t.reviewedAt}><AccessReviewTime value={request.approvedAt} /></Fact>
      <Fact label={t.submittedAt}><AccessReviewTime value={request.submittedAt} /></Fact>
      <Fact label={t.expiresAt}>{accessUntilRevoked(request) ? t.accessUntilRevoked : <AccessReviewTime value={request.expiresAt} />}</Fact>
      <Fact label={t.connection}>{t[connectionLimit(request)]} {t[`${connectionLimit(request)}Next`]}</Fact>
      <Fact label={t.scopes}>
        <Reference id="korat:mcp" />
        {request.offlineAccess && <Reference id="offline_access" />}
      </Fact>
      <Fact label={t.resource}><Reference id={request.resource} /></Fact>
    </dl>
  );
}

function Fact({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="min-w-0">
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className="wrap-anywhere">{children}</dd>
    </div>
  );
}

function Reference({ label, id }: { label?: string | null; id: string }) {
  return <>{label && <span className="block">{label}</span>}<code className="block font-mono text-xs wrap-anywhere">{id}</code></>;
}
