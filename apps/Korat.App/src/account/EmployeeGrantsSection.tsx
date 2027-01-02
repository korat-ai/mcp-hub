import { useCallback, useContext, useEffect, useId, useLayoutEffect, useRef, useState, useSyncExternalStore } from 'react';
import type { FocusEvent, ReactNode, RefObject } from 'react';
import { onlineManager } from '@tanstack/react-query';
import { ArrowDown, ArrowLeft, ArrowRight, ChevronRight, RefreshCw } from 'lucide-react';
import { AccessReviewTime } from '@/components/domain/AccessReviewTime';
import { Button } from '@/components/ui/button';
import { formatMessage, useLocale, useMessages } from '@/i18n';
import { employeeGrantMessages } from '@/i18n/employeeGrants';
import { serviceRequestMessages } from '@/i18n/serviceRequests';
import { ApiError } from '@/lib/api';
import { visibleName } from '@/lib/format';
import type { EmployeeActionComparison, EmployeeActionFieldChange, EmployeeActionFieldSummary, EmployeeActionProjection, EmployeeActionRow, EmployeeActionSource, EmployeeGrant, EmployeeGrantActionList } from '@/types/api';
import { useMe } from './hooks';
import { normalizeAccountId } from './organizationSharing';
import { OwnerRevocationCheckingContext } from './serviceRequests';
import { RequestGrantReviewContext, snapshotIsCurrent, useEmployeeGrantSnapshot, watchSnapshotLifetime } from './employeeGrants';
import type { GrantReference, GrantReviewTarget, SnapshotLifetime } from './employeeGrants';

type Messages = typeof employeeGrantMessages.en;
type ActionReadOutcome =
  | { status: 'ready'; hasBaseline: boolean; projection: EmployeeActionProjection; lifetime: SnapshotLifetime }
  | { status: 'expired' | 'unavailable' | 'unauthorized' | 'gone' | 'invalid' };
const firstPage = { kind: 'page', after: null } satisfies GrantReviewTarget;
const idClass = 'block min-w-0 font-mono text-xs text-muted-foreground wrap-anywhere';
const mobileFocusMargin = 'max-[720px]:scroll-mb-[calc(5rem+env(safe-area-inset-bottom))] max-[720px]:scroll-mt-4';
const buttonClass = `h-auto min-h-10 max-w-full whitespace-normal wrap-anywhere max-sm:min-h-11 ${mobileFocusMargin}`;
const summaryClass = `flex min-h-11 cursor-pointer list-none items-center gap-1 rounded-sm text-sm font-medium wrap-anywhere outline-none focus-visible:ring-2 focus-visible:ring-ring [&::-webkit-details-marker]:hidden ${mobileFocusMargin}`;
const subscribeOnline = (notify: () => void) => onlineManager.subscribe(notify);
const isOnline = () => onlineManager.isOnline();

function keepFocusVisible(event: FocusEvent<HTMLElement>) {
  const control = event.target;
  if (window.innerWidth >= 720 || !(control instanceof HTMLElement) || !control.matches(':focus-visible')) return;
  // The fixed mobile tab bar is outside the scroller. Apply the local focus
  // margin after native tabbing so the focused control clears that bar.
  window.requestAnimationFrame(() => {
    if (document.activeElement === control && control.isConnected) {
      control.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
    }
  });
}

type ReviewProps = {
  me: ReturnType<typeof useMe>;
  onRefreshRequests: (accountId: string) => boolean;
  decisionAccountId?: string;
};

export function EmployeeGrantsSection({ me, onRefreshRequests, decisionAccountId }: ReviewProps) {
  const accountId = typeof me.data?.userId === 'string' ? normalizeAccountId(me.data.userId) : undefined;
  if (!accountId || me.data?.employeeGrantReviewEnabled !== true) return null;
  return <ReviewForAccount key={accountId} accountId={accountId} me={me} onRefreshRequests={onRefreshRequests} decisionAccountId={decisionAccountId} />;
}

function ReviewForAccount({ accountId, me, onRefreshRequests, decisionAccountId }: ReviewProps & { accountId: string }) {
  const t = useMessages(employeeGrantMessages);
  const review = useContext(RequestGrantReviewContext);
  const revocationCheck = useContext(OwnerRevocationCheckingContext);
  const requestText = useMessages(serviceRequestMessages);
  const requestReview = review && normalizeAccountId(review.target.request.ownerId) === accountId ? review : undefined;
  const headingId = useId();
  const heading = useRef<HTMLHeadingElement>(null);
  const [page, setPage] = useState<GrantReviewTarget & { kind: 'page' }>(firstPage);
  const [detail, setDetail] = useState<Exclude<GrantReviewTarget, { kind: 'page' }> | null>(null);
  const requestTarget = requestReview?.target;
  const [previousRequest, setPreviousRequest] = useState(requestTarget);
  const [searchDraft, setSearchDraft] = useState('');
  const [hasActionBaseline, setHasActionBaseline] = useState(false);
  const [actionProjection, setActionProjection] = useState<EmployeeActionProjection>();
  const [actionSearchState, setActionSearchState] = useState<'active' | 'checking' | 'unavailable' | 'expired' | 'unauthorized' | 'gone' | 'invalid'>('checking');
  // Keep only the two deadlines across page and search reads. The previous
  // rows remain owned by the child that is replaced on every new request.
  const [actionLifetime, setActionLifetime] = useState<SnapshotLifetime | null>(null);
  const [revision, setRevision] = useState(0);
  const [refreshingAccount, setRefreshingAccount] = useState(false);
  const refreshEpoch = useRef(0);
  const [visible, setVisible] = useState(() => document.visibilityState !== 'hidden');
  const online = useSyncExternalStore(subscribeOnline, isOnline);
  const { refetch: refetchAccount } = me;

  if (previousRequest !== requestTarget) {
    setPreviousRequest(requestTarget);
    setDetail(null);
    setSearchDraft('');
    setHasActionBaseline(false);
    setActionProjection(undefined);
    setActionSearchState('checking');
    setActionLifetime(null);
    setRevision(current => current + 1);
  }

  useEffect(() => {
    if (requestTarget) heading.current?.focus();
  }, [requestTarget]);

  const clearActionSearch = useCallback(() => {
    setActionLifetime(null);
    setHasActionBaseline(false);
    setActionProjection(undefined);
    setSearchDraft('');
    setDetail(current => current?.kind === 'actions'
      ? { ...current, query: null, changesOnly: false, after: null, offset: 0, expectedProjection: undefined } : current);
  }, []);

  const expireActionSearch = useCallback(() => {
    setActionSearchState('expired');
    clearActionSearch();
  }, [clearActionSearch]);

  useLayoutEffect(() => {
    if (actionLifetime) return watchSnapshotLifetime(actionLifetime, expireActionSearch);
  }, [actionLifetime, expireActionSearch]);

  const actionReadBlocked = actionSearchState === 'unauthorized' || actionSearchState === 'gone' || actionSearchState === 'invalid';
  const refresh = useCallback((foreground = false) => {
    const resetSearch = actionReadBlocked || actionSearchState === 'unavailable' || actionSearchState === 'expired'
      || (actionLifetime !== null && !snapshotIsCurrent(actionLifetime));
    if (resetSearch) {
      setSearchDraft('');
      setActionLifetime(null);
      setHasActionBaseline(false);
      setActionProjection(undefined);
      setActionSearchState('checking');
    } else if (foreground) setActionSearchState(state => state === 'active' ? 'checking' : state);
    setDetail(current => {
      if (current?.kind !== 'actions') return current;
      if (resetSearch) {
        return { ...current, query: null, changesOnly: false, after: null, offset: 0, expectedProjection: undefined };
      }
      if (current.query === null && !current.changesOnly) {
        return { ...current, after: null, offset: 0, expectedProjection: undefined };
      }
      return current.after !== null ? { ...current, after: null, offset: 0 } : current;
    });
    setRevision(current => current + 1);
    if (!isOnline()) return;
    const epoch = ++refreshEpoch.current;
    setRefreshingAccount(true);
    function finish() {
      if (refreshEpoch.current === epoch) setRefreshingAccount(false);
    }
    void refetchAccount({ cancelRefetch: false }).then(finish, finish);
  }, [actionReadBlocked, actionLifetime, actionSearchState, refetchAccount]);

  useEffect(() => {
    function visibilityChanged() {
      const foreground = document.visibilityState !== 'hidden';
      setVisible(foreground);
      if (foreground) refresh(true);
    }
    function focused() {
      refresh(true);
    }
    function restored(event: PageTransitionEvent) {
      if (event.persisted) refresh(true);
    }
    document.addEventListener('visibilitychange', visibilityChanged);
    window.addEventListener('focus', focused);
    window.addEventListener('pageshow', restored);
    return () => {
      document.removeEventListener('visibilitychange', visibilityChanged);
      window.removeEventListener('focus', focused);
      window.removeEventListener('pageshow', restored);
    };
  }, [refresh]);

  function moveToPage(after: string | null) {
    setPage({ kind: 'page', after });
    setDetail(null);
    setRevision(current => current + 1);
    heading.current?.focus();
  }
  function openDetail({ activationId, grantId }: GrantReference) {
    setDetail({ kind: 'details', activationId, grantId });
    setRevision(current => current + 1);
    heading.current?.focus();
  }
  function openActions({ activationId, grantId }: GrantReference) {
    if (requestReview && !requestReview.isCurrent(Date.now())) return;
    setSearchDraft('');
    setHasActionBaseline(false);
    setActionProjection(undefined);
    setActionSearchState('checking');
    setActionLifetime(null);
    setDetail({ kind: 'actions', activationId, grantId, request: requestTarget?.request, query: null, changesOnly: false, after: null, offset: 0 });
    setRevision(current => current + 1);
    heading.current?.focus();
  }
  const onActionRead = useCallback((outcome: ActionReadOutcome) => {
    if (outcome.status === 'expired' || outcome.status === 'unauthorized' || outcome.status === 'gone' || outcome.status === 'invalid') {
      // The target also contains the applied filter and cursor. Discard it
      // before a connectivity or account recheck can remount the reader.
      setActionSearchState(outcome.status);
      clearActionSearch();
      return;
    }
    if (outcome.status === 'ready') {
      setActionLifetime(outcome.lifetime);
      setHasActionBaseline(outcome.hasBaseline);
      setActionProjection(outcome.projection);
      setActionSearchState('active');
    } else {
      setActionSearchState('unavailable');
      clearActionSearch();
    }
  }, [clearActionSearch]);

  function moveActionPage(after: string | null, offset: number) {
    if (actionLifetime === null || !snapshotIsCurrent(actionLifetime)) return;
    setDetail(current => current?.kind === 'actions' ? { ...current, after, offset,
      expectedProjection: actionProjection } : current);
    setRevision(current => current + 1);
    heading.current?.focus();
  }
  function applyActionSearch(query: string | null, changesOnly: boolean) {
    if (actionLifetime === null || !snapshotIsCurrent(actionLifetime)) return;
    setDetail(current => current?.kind === 'actions' ? { ...current, query, changesOnly, after: null, offset: 0,
      expectedProjection: actionProjection } : current);
    setRevision(current => current + 1);
  }
  function back() {
    setSearchDraft('');
    setHasActionBaseline(false);
    setActionProjection(undefined);
    setActionLifetime(null);
    setActionSearchState('checking');
    if (detail?.kind === 'actions') {
      const { activationId, grantId } = detail;
      setDetail(requestTarget ? { ...requestTarget, expected: { activationId, grantId } }
        : { kind: 'details', activationId, grantId });
    } else {
      requestReview?.close();
      setDetail(null);
    }
    setRevision(current => current + 1);
    heading.current?.focus();
  }

  const target = detail ?? requestTarget ?? page;
  const actionSearchExpired = actionSearchState === 'expired'
    || (actionLifetime !== null && !snapshotIsCurrent(actionLifetime));
  const accountChecking = refreshingAccount || me.isFetching || me.isPending;
  const offline = !online || me.isPaused;
  const accountError = me.isError && !accountChecking;
  const accountStatus = me.error instanceof ApiError ? me.error.status : undefined;
  const accountProblem = offline ? t.offline : accountError ? errorMessage(t, accountStatus, false) : null;
  return (
    <section data-employee-grants aria-labelledby={headingId} onFocus={keepFocusVisible} className="min-w-0 space-y-3 border-b border-border pb-5">
      <header className="flex min-w-0 flex-wrap items-start justify-between gap-3">
        <div className="min-w-0 flex-1 basis-48 space-y-1">
          <h3 id={headingId} ref={heading} tabIndex={-1} className={`text-lg font-semibold tracking-tight ${mobileFocusMargin}`}>{t.title}</h3>
          <p className="text-sm text-muted-foreground">{t.description}</p>
        </div>
        <Button type="button" variant="outline" className={buttonClass} disabled={offline || accountChecking || decisionAccountId === accountId} onClick={() => {
          if (onRefreshRequests(accountId)) refresh();
        }}>
          <RefreshCw aria-hidden="true" /> {t.refresh}
        </Button>
      </header>
      {target.kind !== 'page' && (
        <Button type="button" variant="ghost" className={`${buttonClass} px-1`} onClick={back}>
          <ArrowLeft aria-hidden="true" /> {target.kind === 'actions' ? t.backToDetail : t.back}
        </Button>
      )}
      {accountProblem ? <p role="alert" className="text-sm text-destructive">{accountProblem}</p>
        : !visible || accountChecking || revocationCheck === 'checking' || requestReview?.availability === 'checking' ? <p role="status" className="text-sm text-muted-foreground">{t.checking}</p>
        : requestReview?.availability === 'unavailable' ? <p role="alert" className="text-sm text-destructive">{t.requestUnavailable}</p>
        : revocationCheck === 'unverified' && !requestReview ? <p role="status" className="text-sm">{requestText.revocationAwaitingRead}</p>
        : me.isSuccess && <>
          {target.kind === 'actions' && !actionSearchExpired && actionSearchState === 'active' && <ActionSearch draft={searchDraft} query={target.query} changesOnly={target.changesOnly} hasBaseline={hasActionBaseline}
            projection={actionProjection ?? 'legacy'}
            onDraftChange={setSearchDraft} onApply={applyActionSearch} t={t} />}
          {target.kind === 'actions' && actionReadBlocked ? <p role="alert" className="text-sm text-destructive">
            {actionSearchState === 'invalid' ? t.failed : actionSearchState === 'unauthorized' ? t.auth : t.actionUnavailable}
          </p> : target.kind === 'actions' && actionSearchExpired ? <p role="status" className="text-sm">{t.expired}</p>
            : <ReviewRead key={revision} heading={heading} accountId={accountId} target={target} onOpen={openDetail} onPage={moveToPage}
            onOpenActions={openActions} onActionPage={moveActionPage} onActionRead={onActionRead} />}
        </>}
      {target.kind === 'page' && page.after !== null && (
        <Button type="button" variant="outline" className={buttonClass} onClick={() => moveToPage(null)}>
          <ArrowLeft aria-hidden="true" /> {t.first}
        </Button>
      )}
      {target.kind === 'actions' && !actionReadBlocked && !actionSearchExpired && actionSearchState !== 'unavailable' && target.after !== null && (!requestReview || requestReview.availability === 'ready') && (
        <Button type="button" variant="outline" className={buttonClass} onClick={() => moveActionPage(null, 0)}>
          <ArrowLeft aria-hidden="true" /> {t.first}
        </Button>
      )}
    </section>
  );
}

function ActionSearch({ draft, query, changesOnly, hasBaseline, projection, onDraftChange, onApply, t }: {
  draft: string;
  query: string | null;
  changesOnly: boolean;
  hasBaseline: boolean;
  projection: EmployeeActionProjection;
  onDraftChange: (value: string) => void;
  onApply: (query: string | null, changesOnly: boolean) => void;
  t: Messages;
}) {
  const id = useId();
  const input = useRef<HTMLInputElement>(null);
  const trimmed = draft.trim();
  const tooLong = trimmed.length > 256;
  return <form className="min-w-0 space-y-2 rounded-lg border border-border bg-card p-3" autoComplete="off" onSubmit={event => {
    event.preventDefault();
    if ((trimmed || changesOnly) && !tooLong) {
      onApply(trimmed || null, changesOnly);
      input.current?.focus({ preventScroll: true });
    }
  }}>
    {(hasBaseline || changesOnly) && <Button type="button" variant={changesOnly ? 'default' : 'outline'} className={buttonClass}
      data-employee-action-changes-only aria-pressed={changesOnly} onClick={() => {
        onApply(query, !changesOnly);
        if (changesOnly && !hasBaseline) input.current?.focus({ preventScroll: true });
      }}>{t.actionChangesOnly}</Button>}
    <label htmlFor={id} className="block text-sm font-medium">{projection !== 'legacy' ? t.actionSearchLabelSeparate : t.actionSearchLabel}</label>
    <p id={`${id}-scope`} className="text-xs text-muted-foreground">{projection !== 'legacy' ? t.separateSearchScope : t.legacySearchScope}</p>
    <div className="flex min-w-0 flex-col gap-2 sm:flex-row sm:items-center">
      <input id={id} ref={input} type="text" dir="auto" autoComplete="off" autoCapitalize="none" spellCheck={false}
        value={draft} onChange={event => onDraftChange(event.target.value)} aria-invalid={tooLong} aria-describedby={tooLong ? `${id}-scope ${id}-error` : `${id}-scope`}
        className={`min-h-11 w-full min-w-0 rounded-md border border-input bg-background px-3 py-2 text-base focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring sm:text-sm ${mobileFocusMargin}`} />
      <div className="grid min-w-0 grid-cols-[repeat(auto-fit,minmax(min(100%,7rem),1fr))] gap-2 sm:flex sm:shrink-0">
        <Button type="submit" variant="outline" className={buttonClass} disabled={(!trimmed && !changesOnly) || tooLong}>{t.actionSearch}</Button>
        <Button type="button" variant="ghost" className={buttonClass} disabled={query === null && !draft} onClick={() => {
          onDraftChange('');
          onApply(null, changesOnly);
          input.current?.focus();
        }}>{t.actionClearSearch}</Button>
      </div>
    </div>
    {tooLong && <p id={`${id}-error`} role="alert" className="text-xs text-destructive">{t.actionSearchTooLong}</p>}
    {changesOnly && <p role="status" className="text-sm text-muted-foreground">{t.actionAppliedChangesOnly}</p>}
    {query !== null && <p role="status" className="text-sm text-muted-foreground wrap-anywhere">
      {t.actionAppliedSearch} <bdi className="font-medium text-foreground whitespace-pre-wrap">{query}</bdi>
    </p>}
  </form>;
}

function errorMessage(t: Messages, code: number | undefined, detail: boolean) {
  if (code === 401 || code === 403) return t.auth;
  if (code === 409) return t.accountChanged;
  if (code === 404) return detail ? t.gone : t.unavailable;
  return t.failed;
}

function nameOf(name: string | null, id: string) {
  return name && visibleName(name) ? name : id;
}

function ReviewRead({ accountId, target: initialTarget, heading, onOpen, onPage, onOpenActions, onActionPage, onActionRead }: {
  heading: RefObject<HTMLHeadingElement | null>;
  accountId: string;
  target: GrantReviewTarget;
  onOpen: (grant: GrantReference) => void;
  onPage: (after: string) => void;
  onOpenActions: (grant: GrantReference) => void;
  onActionPage: (after: string, offset: number) => void;
  onActionRead: (outcome: ActionReadOutcome) => void;
}) {
  const t = useMessages(employeeGrantMessages);
  // Each revision owns a single read. A valid but unavailable comparison
  // clears the next target while this mounted reader still shows its grant.
  const [target] = useState(initialTarget);
  const read = useEmployeeGrantSnapshot(accountId, target);
  const firstResult = useRef<HTMLLIElement>(null);
  useLayoutEffect(() => {
    if (target.kind !== 'actions') return;
    if (read.status === 'expired') onActionRead({ status: 'expired' });
    else if (read.status === 'ready') {
      const { comparison, deadline, monotonicDeadline } = read.snapshot;
      onActionRead(comparison === null ? { status: 'unavailable' }
        : { status: 'ready', hasBaseline: comparison.hasBaseline, projection: comparison.projection ?? 'legacy', lifetime: { deadline, monotonicDeadline } });
    } else if (read.status === 'failed') {
      if (read.code === 401 || read.code === 403) onActionRead({ status: 'unauthorized' });
      else if (read.code === 404) onActionRead({ status: 'gone' });
      else if (read.code === undefined) onActionRead({ status: 'invalid' });
    }
  }, [onActionRead, read, target.kind]);
  useEffect(() => {
    // The short loading state may have left the heading at the bottom of the phone.
    // Leave the viewport alone if the owner has already moved to another control.
    const element = heading.current;
    if (target.kind === 'request' && read.status === 'ready' && element && document.activeElement === element) {
      element.scrollIntoView?.({ block: 'start', inline: 'nearest', behavior: 'instant' });
    }
  }, [heading, read.status, target.kind]);
  if (read.status === 'checking') return <p role="status" className="text-sm text-muted-foreground">{t.checking}</p>;
  if (read.status === 'expired') return <p role="status" className="text-sm">{t.expired}</p>;
  if (read.status === 'failed') {
    const message = target.kind === 'actions' && (read.code === 400 || read.code === 409) ? t.actionStale
      : target.kind === 'actions' && read.code === 404 ? t.actionUnavailable
      : target.kind === 'request' && read.code === 404 ? t.requestUnavailable
      : errorMessage(t, read.code, target.kind !== 'page');
    return <p role="alert" className="text-sm text-destructive">{message}</p>;
  }
  const { snapshot } = read;
  const filtered = target.kind === 'actions' && (target.changesOnly || target.query !== null);
  return (
    <>
      {filtered && <div className="flex min-w-0 flex-wrap items-center gap-x-3 gap-y-2">
        <p role="status" className="min-w-0 flex-1 basis-full text-sm text-muted-foreground sm:basis-48">{comparisonStatus(snapshot.comparison, t)}</p>
        {snapshot.comparison && snapshot.comparison.rows.length > 0 && (
          <Button type="button" variant="outline" size="sm" className={buttonClass} onClick={() => {
            const row = firstResult.current;
            if (row?.isConnected && snapshotIsCurrent(snapshot)) {
              row.focus({ preventScroll: true });
              row.scrollIntoView({ block: 'start', inline: 'nearest', behavior: 'instant' });
            }
          }}>
            {t.actionGoToResults} <ArrowDown aria-hidden="true" />
          </Button>
        )}
      </div>}
      <div className="rounded-lg border border-border bg-muted/30 px-3 py-2.5 space-y-1">
        <p className="text-sm">{target.kind === 'actions' ? t.actionScope : target.kind === 'page' ? t.scope : t.detailScope}</p>
        <p role="status" className="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
          <span>{t.checked} <AccessReviewTime value={snapshot.checkedAt} /></span>
          <span>{t.recheck} <AccessReviewTime value={snapshot.recheckAt} /></span>
        </p>
      </div>
      {target.kind === 'details' || target.kind === 'request' ? <GrantDetail grant={snapshot.grants[0]} actionList={snapshot.actionList} t={t}
        requestId={target.kind === 'request' ? target.request.id : undefined}
        onOpenActions={() => { if (snapshotIsCurrent(snapshot)) onOpenActions(snapshot.grants[0]); }} />
        : target.kind === 'actions' ? <ActionReview grant={snapshot.grants[0]} actionList={snapshot.actionList} comparison={snapshot.comparison} t={t}
          filtered={filtered} firstResult={firstResult}
          onNext={() => {
            if (snapshotIsCurrent(snapshot) && snapshot.comparison?.next) {
              onActionPage(snapshot.comparison.next, snapshot.comparison.offset + snapshot.comparison.rows.length);
            }
          }} />
        : snapshot.grants.length === 0 ? <p className="text-sm text-muted-foreground">{t.empty}</p>
        : <ul className="grid min-w-0 gap-3 xl:grid-cols-2">
          {snapshot.grants.map(grant => (
            <GrantRow key={grant.grantId} grant={grant} page={snapshot.grants} t={t} onOpen={() => {
              if (snapshotIsCurrent(snapshot)) onOpen(grant);
            }} />
          ))}
        </ul>}
      {target.kind === 'page' && snapshot.next !== null && (
        <Button type="button" variant="outline" className={buttonClass} onClick={() => {
          if (snapshotIsCurrent(snapshot) && snapshot.next !== null) onPage(snapshot.next);
        }}>
          {t.next} <ArrowRight aria-hidden="true" />
        </Button>
      )}
    </>
  );
}

function Reference({ value }: { value: string }) {
  return <bdi className={idClass}>{value}</bdi>;
}

function Field({ label, children }: { label: string; children: ReactNode }) {
  return <div className="min-w-0">
    <dt className="text-xs text-muted-foreground">{label}</dt>
    <dd className="min-w-0 text-sm wrap-anywhere">{children}</dd>
  </div>;
}

function Expiry({ grant, t }: { grant: EmployeeGrant; t: Messages }) {
  return grant.expiresAt === null ? t.untilRevoked : <AccessReviewTime value={grant.expiresAt} />;
}

type IdentityName = 'employeeName' | 'clientName' | 'serviceName' | 'spaceName' | 'organizationName';
type IdentityId = 'employeeId' | 'clientId' | 'serverId' | 'spaceId' | 'organizationId';

function ListIdentity({ grant, page, nameField, idField }: {
  grant: EmployeeGrant;
  page: EmployeeGrant[];
  nameField: IdentityName;
  idField: IdentityId;
}) {
  const id = grant[idField];
  const name = nameOf(grant[nameField], id);
  const comparison = visibleName(name);
  const ambiguous = page.some(other => other[idField] !== id
    && visibleName(nameOf(other[nameField], other[idField])) === comparison);
  return name === id ? <Reference value={id} /> : <>
    <bdi className="font-medium wrap-anywhere">{name}</bdi>
    {ambiguous && <Reference value={id} />}
  </>;
}

function compactGrantId(id: string, page: EmployeeGrant[]) {
  for (const length of [8, 12, 16, 20, 24, 28]) {
    const end = id.slice(-length);
    if (!page.some(other => other.grantId !== id && other.grantId.endsWith(end))) return `…${end}`;
  }
  return id;
}

function ContextField({ label, children }: { label: string; children: ReactNode }) {
  return <div className="grid grid-cols-[minmax(0,6rem)_minmax(0,1fr)] items-baseline gap-2 text-sm">
    <dt className="text-xs text-muted-foreground wrap-anywhere">{label}</dt>
    <dd className="min-w-0 wrap-anywhere">{children}</dd>
  </div>;
}

function GrantRow({ grant, page, t, onOpen }: { grant: EmployeeGrant; page: EmployeeGrant[]; t: Messages; onOpen: () => void }) {
  return (
    <li className="min-w-0 space-y-3 rounded-xl border border-border bg-card p-3 sm:p-4">
      <dl className="grid min-w-0 gap-x-4 gap-y-2 sm:grid-cols-2">
        <Field label={t.application}><ListIdentity grant={grant} page={page} nameField="clientName" idField="clientId" /></Field>
        <Field label={t.service}><ListIdentity grant={grant} page={page} nameField="serviceName" idField="serverId" /></Field>
      </dl>
      <dl className="grid min-w-0 gap-1.5">
        <ContextField label={t.employee}><ListIdentity grant={grant} page={page} nameField="employeeName" idField="employeeId" /></ContextField>
        <ContextField label={t.organization}><ListIdentity grant={grant} page={page} nameField="organizationName" idField="organizationId" /></ContextField>
        <ContextField label={t.space}><ListIdentity grant={grant} page={page} nameField="spaceName" idField="spaceId" /></ContextField>
        <ContextField label={t.expires}><Expiry grant={grant} t={t} /></ContextField>
      </dl>
      <div className="flex min-w-0 flex-wrap items-center justify-between gap-2 border-t border-border pt-2">
        <p className="flex min-w-0 flex-wrap items-baseline gap-x-2 text-xs text-muted-foreground">{t.grantId}<Reference value={compactGrantId(grant.grantId, page)} /></p>
        <Button type="button" variant="outline" className={`${buttonClass} max-sm:w-full`} data-employee-grant-open data-grant-id={grant.grantId}
          aria-label={formatMessage(t.open, { app: nameOf(grant.clientName, grant.clientId), service: nameOf(grant.serviceName, grant.serverId), id: grant.grantId })}
          onClick={onOpen}>
          {t.view} <ChevronRight aria-hidden="true" />
        </Button>
      </div>
    </li>
  );
}

function ActionListEvidence({ actionList, t }: { actionList: EmployeeGrantActionList; t: Messages }) {
  const messages = {
    verified: t.actionListVerified,
    observed: t.actionListObserved,
    unconfirmed: t.actionListUnconfirmed,
    refreshRequired: t.actionListRefreshRequired,
    unsupported: t.actionListUnsupported,
  };
  return (
    <div data-employee-action-status={actionList.status} className="min-w-0 space-y-2 border-t border-border pt-3">
      <h5 className="text-sm font-medium">{t.actionList}</h5>
      <p role="status" className="text-sm">{messages[actionList.status]}</p>
      <dl>
        <Field label={t.lastCompletedAt}>
          {actionList.lastCompletedAt === null ? t.completionTimeUnknown : <AccessReviewTime value={actionList.lastCompletedAt} />}
        </Field>
      </dl>
    </div>
  );
}

function GrantContext({ grant, t }: { grant: EmployeeGrant; t: Messages }) {
  return <dl className="grid min-w-0 gap-x-6 gap-y-3 sm:grid-cols-2">
    <Field label={t.application}><bdi className="font-semibold">{nameOf(grant.clientName, grant.clientId)}</bdi></Field>
    <Field label={t.service}><bdi className="font-semibold">{nameOf(grant.serviceName, grant.serverId)}</bdi></Field>
    <Field label={t.employee}><bdi>{nameOf(grant.employeeName, grant.employeeId)}</bdi></Field>
    <Field label={t.organization}><bdi>{nameOf(grant.organizationName, grant.organizationId)}</bdi></Field>
    <Field label={t.space}><bdi>{nameOf(grant.spaceName, grant.spaceId)}</bdi></Field>
    <Field label={t.expires}><Expiry grant={grant} t={t} /></Field>
  </dl>;
}

function GrantIdentifiers({ grant, t, includeGrantId = true, includeClientId = true }: {
  grant: EmployeeGrant; t: Messages; includeGrantId?: boolean; includeClientId?: boolean;
}) {
  return <dl className="grid min-w-0 gap-x-6 gap-y-2 sm:grid-cols-2">
    {includeClientId && <Field label={t.clientId}><Reference value={grant.clientId} /></Field>}
    <Field label={t.serverId}><Reference value={grant.serverId} /></Field>
    <Field label={t.employeeId}><Reference value={grant.employeeId} /></Field>
    <Field label={t.organizationId}><Reference value={grant.organizationId} /></Field>
    <Field label={t.spaceId}><Reference value={grant.spaceId} /></Field>
    <Field label={t.publicationId}><Reference value={grant.publicationId} /></Field>
    <Field label={t.activationId}><Reference value={grant.activationId} /></Field>
    {includeGrantId && <Field label={t.grantId}><Reference value={grant.grantId} /></Field>}
  </dl>;
}

function GrantDetail({ grant, actionList, t, onOpenActions, requestId }: {
  grant: EmployeeGrant; actionList: EmployeeGrantActionList; t: Messages; onOpenActions: () => void; requestId?: string;
}) {
  const requests = useMessages(serviceRequestMessages);
  return (
    <article data-employee-grant-detail className="min-w-0 space-y-4 rounded-xl border border-border bg-card p-4">
      <h4 className="font-semibold">{t.details}</h4>
      {requestId && <dl className="grid min-w-0 gap-3 sm:grid-cols-2">
        <Field label={requests.requestReference}><Reference value={requestId} /></Field>
        <Field label={t.clientId}><Reference value={grant.clientId} /></Field>
      </dl>}
      <GrantContext grant={grant} t={t} />
      <ActionListEvidence actionList={actionList} t={t} />
      {actionList.status === 'verified' && <Button type="button" variant="outline" data-employee-action-open className={buttonClass} onClick={onOpenActions}>
        {t.viewActions} <ChevronRight aria-hidden="true" />
      </Button>}
      <div className="space-y-2 rounded-lg bg-muted/30 p-3">
        <dl className="grid min-w-0 gap-3 sm:grid-cols-2">
          <Field label={t.mode}>{t[grant.mode]}</Field>
          <Field label={t.execution}><Reference value={grant.executionBinding} /></Field>
          <Field label={t.issued}><AccessReviewTime value={grant.issuedAt} /></Field>
        </dl>
        <p className="text-xs text-muted-foreground">{grant.mode === 'anonymousHttp' ? t.anonymousHint : t.profileHint}</p>
      </div>
      <div className="space-y-2 border-t border-border pt-3">
        <h5 className="text-sm font-medium">{t.identifiers}</h5>
        <GrantIdentifiers grant={grant} t={t} includeClientId={!requestId} />
      </div>
    </article>
  );
}

function comparisonStatus(value: EmployeeActionComparison | null, t: Messages) {
  if (value === null) return t.actionUnavailable;
  const all = value.unfilteredTotalCount;
  if (all !== undefined && value.changesOnly && !value.hasBaseline) return formatMessage(t.actionChangesNoBaseline, { all });
  if (all === 0 || (all === undefined && value.totalCount === 0)) return t.actionEmpty;
  const range = { from: value.offset + 1, to: value.offset + value.rows.length, total: value.totalCount };
  if (all === undefined) return formatMessage(t.actionRange, range);
  if (value.totalCount === 0) return formatMessage(value.changesOnly ? t.actionNoMatchingChanges : t.actionNoMatches, { all });
  if (value.totalCount === value.rows.length) return formatMessage(t.actionMatchCount, { total: value.totalCount, all });
  const position = range.from === range.to ? range.from : `${range.from}–${range.to}`;
  return formatMessage(t.actionMatchRange, { total: value.totalCount, all, position });
}

function ActionReview({ grant, actionList, comparison, t, onNext, filtered, firstResult }: {
  grant: EmployeeGrant;
  actionList: EmployeeGrantActionList;
  comparison: EmployeeActionComparison | null;
  t: Messages;
  onNext: () => void;
  filtered: boolean;
  firstResult: RefObject<HTMLLIElement | null>;
}) {
  const locale = useLocale();
  const projection = comparison?.projection ?? 'legacy';
  return <article data-employee-action-view={comparison === null ? undefined : projection} className="min-w-0 space-y-4 rounded-xl border border-border bg-card p-3 sm:p-4">
    <h4 className="font-semibold">{t.actionComparison}</h4>
    <GrantContext grant={grant} t={t} />
    <dl><Field label={t.grantId}><Reference value={grant.grantId} /></Field></dl>
    <details key={locale} className="group">
      <summary className={summaryClass}><ChevronRight className="size-4 shrink-0 group-open:rotate-90" aria-hidden="true" /> {t.identifiers}</summary>
      <div className="min-w-0 space-y-3 rounded-md bg-muted/30 p-3">
        <dl className="grid min-w-0 gap-x-6 gap-y-2 sm:grid-cols-2">
          <Field label={t.mode}>{t[grant.mode]}</Field>
          <Field label={t.execution}><Reference value={grant.executionBinding} /></Field>
        </dl>
        <GrantIdentifiers grant={grant} t={t} includeGrantId={false} />
      </div>
    </details>
    <ActionListEvidence actionList={actionList} t={t} />
    {comparison === null && !filtered && <p role="status" className="text-sm text-muted-foreground">{t.actionUnavailable}</p>}
    {comparison !== null && <>
      <div className="space-y-1 border-t border-border pt-3">
        <p className="text-sm">{comparison.hasBaseline ? t.actionBaseline : t.actionNoBaseline}</p>
        {!filtered && <p role="status" className="text-sm text-muted-foreground">{comparisonStatus(comparison, t)}</p>}
      </div>
      {projection !== 'legacy' && <p data-employee-action-hint-policy className="text-xs text-muted-foreground">{t.hintPolicyAsReported}</p>}
      {comparison.rows.length > 0 && <>
        <p className="text-xs text-muted-foreground">{t.metadataCaveat}</p>
        {comparison.rows.some(row => row.inputFields || row.outputFields) &&
          <p className="text-xs text-muted-foreground">{t.fieldScope}</p>}
        <ul className="min-w-0 divide-y divide-border rounded-lg border border-border">
          {comparison.rows.map((row, index) => <ActionRow key={`${locale}:${projection}:${comparison.offset + index}`} row={row} projection={projection} t={t}
            firstResult={filtered && index === 0 ? firstResult : undefined} />)}
        </ul>
      </>}
      {comparison.next !== null && <Button type="button" variant="outline" data-employee-action-next className={buttonClass} onClick={onNext}>
        {t.next} <ArrowRight aria-hidden="true" />
      </Button>}
    </>}
  </article>;
}

function ActionRow({ row, projection, t, firstResult }: { row: EmployeeActionRow; projection: EmployeeActionProjection; t: Messages; firstResult?: RefObject<HTMLLIElement | null> }) {
  return <li data-employee-action-row data-action-status={row.status} ref={firstResult} tabIndex={firstResult ? -1 : undefined}
    className={`min-w-0 space-y-2 px-[min(0.75rem,4%)] py-3${firstResult ? ` scroll-mt-4 focus:outline-none focus:ring-2 focus:ring-inset focus:ring-ring ${mobileFocusMargin}` : ''}`}>
    <div className="flex min-w-0 flex-wrap items-start justify-between gap-2">
      <div className="min-w-0 flex-1 basis-32 space-y-0.5">
        <p className="text-xs text-muted-foreground">{t.sourceRoutingName}</p>
        <bdi data-employee-action-name className="block min-w-0 font-mono text-sm font-medium whitespace-pre-wrap wrap-anywhere">{row.name ?? t.nameUnavailable}</bdi>
      </div>
      <span className="rounded-md bg-muted px-2 py-0.5 text-xs font-medium wrap-anywhere">{t[row.status]}</span>
    </div>
    {row.status === 'removed' && <p className="text-xs text-muted-foreground">{t.removedHistorical}</p>}
    {row.changes.length > 0 && <dl>
      <Field label={t.changedFields}>{row.changes.map(change => t[change]).join(', ')}</Field>
    </dl>}
    {(row.inputFields || row.outputFields) && <div className="grid min-w-0 items-start gap-x-4 gap-y-2 md:grid-cols-2">
      {row.inputFields && <ActionFieldSummary direction="input" value={row.inputFields} t={t} />}
      {row.outputFields && <ActionFieldSummary direction="output" value={row.outputFields} t={t} />}
    </div>}
    <details className="group">
      <summary className={summaryClass}>
        <ChevronRight className="size-4 shrink-0 group-open:rotate-90" aria-hidden="true" /> {t.actionMetadata}
      </summary>
      <div className="grid min-w-0 gap-3 rounded-md bg-muted/30 p-3 sm:grid-cols-2">
        <ActionSource version="previous" projection={projection} label={t.previousSource} source={row.previous} missing={row.status === 'noBaseline' ? t.noPreviousSource : t.absentSource} t={t} />
        <ActionSource version="current" projection={projection} label={t.currentSource} source={row.current} missing={t.absentSource} t={t} />
      </div>
    </details>
  </li>;
}

function fieldChangeLabels(item: EmployeeActionFieldChange, t: Messages): string[] {
  if (item.previousRequired === null) return [item.currentRequired ? t.fieldAddedRequired : t.fieldAddedOptional];
  if (item.currentRequired === null) return [item.previousRequired ? t.fieldRemovedRequired : t.fieldRemovedOptional];
  const labels: string[] = [];
  if (item.previousRequired !== item.currentRequired) {
    labels.push(item.currentRequired ? t.fieldNowRequired : t.fieldNowOptional);
  }
  if (item.definitionChanged) labels.push(t.fieldDefinitionChanged);
  return labels;
}

function ActionFieldSummary({ direction, value, t }: {
  direction: 'input' | 'output';
  value: EmployeeActionFieldSummary;
  t: Messages;
}) {
  return <details data-employee-action-fields={direction} className="group min-w-0">
    <summary className={summaryClass}>
      <ChevronRight className="size-4 shrink-0 group-open:rotate-90" aria-hidden="true" />
      {direction === 'input' ? t.inputFieldChanges : t.outputFieldChanges}
    </summary>
    <div className="min-w-0 space-y-2 rounded-md bg-muted/30 p-3">
      {'unavailable' in value ? <p data-employee-action-fields-unavailable className="text-sm text-muted-foreground">{t.fieldDetailsUnavailable}</p> : <>
        {value.items.length > 0 && <ul className="min-w-0 divide-y divide-border">
          {value.items.map(item => <li key={item.name} data-employee-action-field-item className="flex min-w-0 flex-wrap items-baseline justify-between gap-x-3 gap-y-1 py-2 first:pt-0 last:pb-0">
            <bdi data-employee-action-field-name className="min-w-0 max-w-full font-mono text-sm font-medium wrap-anywhere">{item.name}</bdi>
            <span className="min-w-0 text-sm wrap-anywhere">{fieldChangeLabels(item, t).join(' · ')}</span>
          </li>)}
        </ul>}
        {value.omittedCount > 0 && <p data-employee-action-fields-omitted className="text-sm text-muted-foreground">{formatMessage(t.fieldOmitted, { count: value.omittedCount })}</p>}
        {value.otherChanges && <p data-employee-action-fields-other className="text-sm text-muted-foreground">{t.fieldOtherChanges}</p>}
      </>}
    </div>
  </details>;
}

function ActionSource({ version, projection, label, source, missing, t }: {
  version: 'previous' | 'current'; projection: EmployeeActionProjection; label: string;
  source: EmployeeActionSource | null; missing: string; t: Messages;
}) {
  function hint(value: boolean | null) {
    return value === null ? t.unknown : value ? t.hintYes : t.hintNo;
  }
  const title = (field: 'title' | 'annotationTitle' | 'legacy', name: string, value: string | null) =>
    <div data-employee-action-title={field} className="min-w-0">
      <dt className="text-xs text-muted-foreground wrap-anywhere">{name}</dt>
      <dd className="min-w-0 text-sm wrap-anywhere">{value === null ? t.unknown : <bdi className="whitespace-pre-wrap wrap-anywhere">{value}</bdi>}</dd>
    </div>;
  return <div data-employee-action-source={version} className="min-w-0 space-y-2">
    <h5 className="text-sm font-medium wrap-anywhere">{label}</h5>
    {source === null ? <p className="text-sm text-muted-foreground">{missing}</p> : <dl className="min-w-0 space-y-1.5">
      {projection !== 'legacy' ? <>
        {title('title', t.sourceTitleSeparate, source.title)}
        {title('annotationTitle', t.sourceAnnotationTitle, source.annotationTitle ?? null)}
      </> : title('legacy', t.sourceLegacyLabel, source.title)}
      {(['readOnlyHint', 'destructiveHint', 'idempotentHint', 'openWorldHint'] as const).map(field =>
        <div key={field} data-employee-action-hint={field} className="flex min-w-0 flex-wrap items-baseline gap-x-2 gap-y-0.5">
          <dt className="min-w-0 flex-[1_1_10ch] text-xs text-muted-foreground wrap-anywhere">{t[field]}</dt>
          <dd className="max-w-full shrink-0 text-sm wrap-anywhere">{hint(source[field])}</dd>
        </div>)}
    </dl>}
  </div>;
}
