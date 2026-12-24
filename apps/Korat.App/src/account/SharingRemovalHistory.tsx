import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { ChevronDown, History, RefreshCw } from 'lucide-react';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { formatMessage, useLocale, useMessages } from '@/i18n';
import { removalHistoryMessages } from '@/i18n/removalHistory';
import { api, ApiError } from '@/lib/api';
import { utcTimestamp } from '@/lib/time';
import type { SharingRemovalEntry, SharingRemovalScope, SharingRemovalSummary } from '@/types/api';
import { removalScopeKey } from './organizationSharing';
import { SharingSignIn } from './SharingSignIn';

type Messages = typeof removalHistoryMessages.en;
type DetailPosition = { cursor: string | null; preceding: number };
const firstPage: DetailPosition = { cursor: null, preceding: 0 };

function nextCursor(
  page: { next?: string | null },
  _pages: unknown[],
  _cursor: string | null,
  usedCursors: Array<string | null>,
) {
  const next = page.next;
  return typeof next === 'string' && next && !usedCursors.includes(next) ? next : undefined;
}

const readOptions = {
  gcTime: 0,
  staleTime: 0,
  retry: false,
  refetchOnWindowFocus: false,
  refetchOnReconnect: false,
};

function statusMessage(t: Messages, status: SharingRemovalSummary['status'], completedAt?: string | null) {
  if (status === 'completed' && !utcTimestamp(completedAt)) return t.unknownStatus;
  return ['pending', 'incomplete', 'completed', 'no_grants', 'cancelled'].includes(status) ? t[status] : t.unknownStatus;
}

function validTime(value: string | null | undefined): value is string {
  return typeof value === 'string' && Number.isFinite(Date.parse(value));
}

function hasCompletion(summary: SharingRemovalSummary) {
  return Number.isSafeInteger(summary.issuanceCount) && Number.isSafeInteger(summary.serviceCount)
    && summary.serviceCount > 0 && summary.serviceCount <= summary.issuanceCount && !!utcTimestamp(summary.completedAt);
}

function permissionCompletion(entry: SharingRemovalEntry) {
  return entry.status === 'completed' && entry.reason == null ? utcTimestamp(entry.completedAt) : null;
}

function canAdvance(next: unknown, positions: DetailPosition[]): next is string {
  return typeof next === 'string' && next.trim().length > 0 && !positions.some(p => p.cursor === next);
}

function consistentCompletion(
  summary: SharingRemovalSummary, entries: SharingRemovalEntry[], positions: DetailPosition[], next?: string | null,
) {
  const aggregate = utcTimestamp(summary.completedAt);
  if (!aggregate || !hasCompletion(summary) || entries.length === 0) return false;
  // Only carry forward counts. An earlier page can still be pending when a fresh read is complete.
  const preceding = positions.at(-1)?.preceding ?? 0;
  const seen = preceding + entries.length;
  if (next == null ? seen !== summary.issuanceCount : !canAdvance(next, positions) || seen >= summary.issuanceCount) {
    return false;
  }
  let latest = '';
  for (const entry of entries) {
    const completion = permissionCompletion(entry);
    if (!completion || completion > aggregate) return false;
    if (completion > latest) latest = completion;
  }
  return preceding > 0 || next != null || latest === aggregate;
}

function HistoryTime({ value, label, fallback, date }: {
  value: string | null | undefined;
  label: string;
  fallback?: string;
  date: Intl.DateTimeFormat;
}) {
  if (validTime(value)) {
    return <span>{label} <time dateTime={value}>{date.format(new Date(value))}</time></span>;
  }
  return fallback ? <span>{label} · {fallback}</span> : null;
}

export function SharingRemovalHistory({ scope, open, revision, confirmedAssignmentId, resultRequest, onOpenChange }: {
  scope: SharingRemovalScope;
  open: boolean;
  revision: number;
  confirmedAssignmentId?: string;
  resultRequest?: number;
  onOpenChange: (open: boolean) => void;
}) {
  const t = useMessages(removalHistoryMessages);
  const id = useId();

  return (
    <section aria-labelledby={`${id}-title`} className="min-w-0 border-t border-border pt-3">
      <h6 id={`${id}-title`}>
        <Button type="button" variant="ghost" className="h-auto min-h-10 w-full justify-start px-2 text-left whitespace-normal"
          aria-expanded={open} aria-controls={`${id}-history`} onClick={() => onOpenChange(!open)}>
          <History aria-hidden="true" className="text-muted-foreground" />
          <span className="min-w-0 flex-1">{t.title}</span>
          <ChevronDown aria-hidden="true" className={open ? 'rotate-180 text-muted-foreground' : 'text-muted-foreground'} />
        </Button>
      </h6>
      <div id={`${id}-history`} hidden={!open}>
        {open && (
          <HistoryContents key={JSON.stringify([...removalScopeKey(scope), revision])} scope={scope} revision={revision}
            confirmedAssignmentId={confirmedAssignmentId} resultRequest={resultRequest} />
        )}
      </div>
    </section>
  );
}

function HistoryContents({ scope, revision, confirmedAssignmentId, resultRequest }: {
  scope: SharingRemovalScope;
  revision: number;
  confirmedAssignmentId?: string;
  resultRequest?: number;
}) {
  const t = useMessages(removalHistoryMessages);
  const locale = useLocale();
  const date = useMemo(() => new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeStyle: 'medium' }), [locale]);
  const number = useMemo(() => new Intl.NumberFormat(locale), [locale]);
  const resultRegion = useRef<HTMLDivElement>(null);
  const resultRow = useRef<HTMLButtonElement>(null);
  const focusedResult = useRef<{ request: number; rowFocused: boolean }>(undefined);
  const [detailRead, setDetailRead] = useState({
    revision: 0,
    listRevision: 0,
    resultRequest,
    selection: (resultRequest ? confirmedAssignmentId ?? null : null) as string | null,
    positions: [firstPage],
    paging: false,
    summaries: new Map<string, { summary?: SharingRemovalSummary; failed: boolean; withheld: boolean }>(),
  });
  const { selection, positions } = detailRead;
  const selectedResult = selection !== null && selection === confirmedAssignmentId;
  const { cursor, preceding } = positions.at(-1) ?? firstPage;
  const scopeKey = ['sharing-removals', ...removalScopeKey(scope), revision, detailRead.listRevision];
  const list = useInfiniteQuery({
    ...readOptions,
    initialPageParam: null as string | null,
    getNextPageParam: nextCursor,
    queryKey: scopeKey,
    queryFn: async ({ pageParam, signal }) => {
      const page = await api.organizationSharing.removals.list(scope, pageParam, signal);
      if (!Array.isArray(page?.items) || !page.items.every((item) => typeof item?.assignmentId === 'string')) {
        throw new Error('Missing removal history');
      }
      return page;
    },
  });
  const listFailed = list.isError || list.isPaused;
  const listReady = list.isFetchedAfterMount && !listFailed && (!list.isFetching || list.isFetchingNextPage);
  const summaries = new Map<string, SharingRemovalSummary>();
  if (listReady) {
    for (const page of list.data?.pages ?? []) {
      for (const item of page.items) {
        if (!summaries.has(item.assignmentId)) summaries.set(item.assignmentId, item);
      }
    }
  }
  // An exact detail read can find the confirmed removal before the list has paged to it.
  const exactSummary = listReady && confirmedAssignmentId ? detailRead.summaries.get(confirmedAssignmentId)?.summary : undefined;
  const rows = exactSummary && !summaries.has(exactSummary.assignmentId)
    ? [exactSummary, ...summaries.values()] : [...summaries.values()];
  // Same-second removals can straddle pages. Number tied rows in display order
  // without presenting internal assignment IDs as user-facing references.
  const stamps = new Map<string, number>();
  const closedStamp = (row: SharingRemovalSummary) =>
    validTime(row.closedAt) ? date.format(new Date(row.closedAt)) : t.unknownTime;
  for (const row of rows) {
    const stamp = closedStamp(row);
    stamps.set(stamp, (stamps.get(stamp) ?? 0) + 1);
  }
  const details = useQuery({
    ...readOptions,
    queryKey: [...scopeKey, 'details', detailRead.revision, selection],
    enabled: listReady && selection !== null && (
      selectedResult || summaries.has(selection) || exactSummary?.assignmentId === selection
    ),
    queryFn: async ({ signal }) => {
      if (selection === null) throw new Error('Missing removal selection');
      const assignmentId = selection;
      let withheld = false;
      function recordSummary(summary: SharingRemovalSummary | null) {
        if (signal.aborted) return;
        // Keep the latest detail aggregate without changing the outcome of the scoped list read.
        setDetailRead((current) => current.revision === detailRead.revision ? {
          ...current,
          // Keep the last detail label, including an explicitly withheld name.
          // A failed read only invalidates the status and permission details.
          summaries: new Map(current.summaries).set(assignmentId, {
            summary: summary ?? current.summaries.get(assignmentId)?.summary,
            failed: summary === null,
            withheld: withheld || (!summary && !!current.summaries.get(assignmentId)?.withheld),
          }),
        } : current);
      }
      try {
        const page = await api.organizationSharing.removals.details(scope, assignmentId, cursor, signal);
        // A failed status check must not bring back a name withheld for this assignment.
        withheld = page?.summary?.assignmentId === assignmentId && !page.summary.recipientName;
        if (page?.summary?.assignmentId !== assignmentId || !Array.isArray(page.items) || page.items.some((item) => !item)) {
          throw new Error('Mismatched removal details');
        }
        if (page.summary.status === 'completed' && !consistentCompletion(page.summary, page.items, positions, page.next)) {
          throw new Error('Conflicting removal status');
        }
        recordSummary(page.summary);
        return page;
      } catch (error) {
        recordSummary(null);
        throw error;
      }
    },
  });
  const listStatus = list.error instanceof ApiError ? list.error.status : undefined;
  const detailStatus = details.error instanceof ApiError ? details.error.status : undefined;
  const needsSignIn = [listStatus, detailStatus].some(status => status === 401 || status === 403);
  const detailsFailed = details.isError || details.isPaused;
  const historyUnavailable = detailStatus === 404 || detailStatus === 409;
  if (resultRequest !== detailRead.resultRequest) {
    // A new detail query clears its previous error. After access was lost,
    // require a new list as well so the old rows cannot reappear underneath it.
    const reread = needsSignIn || historyUnavailable || listFailed;
    setDetailRead({
      ...detailRead,
      resultRequest,
      revision: detailRead.revision + 1,
      listRevision: detailRead.listRevision + (reread ? 1 : 0),
      summaries: reread ? new Map() : detailRead.summaries,
      selection: confirmedAssignmentId ?? null,
      positions: [firstPage],
      paging: false,
    });
  }
  const detailPage = details.isFetchedAfterMount && details.isSuccess && details.fetchStatus === 'idle'
    ? details.data : undefined;
  function visibleDetails(summary: SharingRemovalSummary) {
    // A later list page can catch up to an earlier exact lookup. Respect a
    // withheld name in either response, including in the live announcement.
    const listed = summaries.get(summary.assignmentId);
    const withheld = detailRead.summaries.get(summary.assignmentId)?.withheld;
    return withheld || (listed && !listed.recipientName) ? { ...summary, recipientName: null } : summary;
  }
  const freshSummary = detailPage ? visibleDetails(detailPage.summary) : undefined;
  const next = detailPage?.next;
  const canGoNext = canAdvance(next, positions);
  const canGoPrevious = !details.isFetching && positions.length > 1;
  const loading = !listFailed && (!listReady || list.isFetchingNextPage);
  const awaitingExactRow = selectedResult && !rows.some((row) => row.assignmentId === selection);

  useEffect(() => {
    if (resultRequest === undefined || !selectedResult) return;
    const row = resultRow.current;
    const previous = focusedResult.current;
    const focusStarted = previous?.request === resultRequest;
    if (focusStarted) {
      const lostRow = previous.rowFocused && !row && (historyUnavailable || needsSignIn)
        && document.activeElement === document.body;
      const foundRow = !previous.rowFocused && row && (
        document.activeElement === resultRegion.current || document.activeElement === document.body
      );
      if (!lostRow && !foundRow) return;
    }
    const target = row ?? resultRegion.current;
    target?.focus({ preventScroll: true });
    target?.scrollIntoView?.({ block: 'center' });
    focusedResult.current = { request: resultRequest, rowFocused: row !== null };
  }, [resultRequest, selectedResult, awaitingExactRow, listReady, historyUnavailable, needsSignIn]);

  function refresh() {
    if (list.isFetching) return;
    setDetailRead((current) => ({
      ...current,
      revision: current.revision + 1,
      selection: historyUnavailable && !selectedResult ? null : current.selection,
      positions: [firstPage],
      paging: false,
      summaries: new Map(),
    }));
    void list.refetch({ cancelRefetch: false });
  }

  function select(assignmentId: string) {
    setDetailRead((current) => ({
      ...current,
      revision: current.revision + 1,
      selection: current.selection === assignmentId ? null : assignmentId,
      positions: [firstPage],
      paging: false,
    }));
  }

  function goToPage(nextPositions: DetailPosition[]) {
    setDetailRead((current) => ({
      ...current,
      revision: current.revision + 1,
      positions: nextPositions,
      paging: true,
    }));
  }

  const detailError = (
    <div className="space-y-2">
      <p role="alert" className="text-destructive">{t.detailsFailed}</p>
      <Button type="button" size="sm" variant="outline" className="h-auto min-h-9 whitespace-normal"
        onClick={() => void details.refetch({ cancelRefetch: false })}>{t.retryDetails}</Button>
    </div>
  );

  if (needsSignIn) {
    return (
      <div ref={resultRegion} role="group" tabIndex={-1} aria-label={t.title} className="mt-2">
        <SharingSignIn workAccount message={t.authRequired} />
      </div>
    );
  }

  return (
    <div ref={resultRegion} role="group" tabIndex={-1} aria-label={t.title} className="mt-2 space-y-3 rounded-lg bg-muted/30 p-2 sm:p-3">
      <div className="flex flex-wrap items-center justify-end gap-2">
        <Button type="button" size="sm" variant="outline" className="h-auto min-h-9 whitespace-normal aria-disabled:opacity-50"
          aria-disabled={list.isFetching} onClick={refresh}>
          <RefreshCw aria-hidden="true" />{t.refresh}
        </Button>
      </div>
      <p role="status" className="sr-only">
        {loading ? t.loading : listFailed || historyUnavailable ? ''
          : freshSummary ? formatMessage(t.detailsUpdated, {
            name: freshSummary.recipientName || t.unknownRecipient,
            status: statusMessage(t, freshSummary.status, freshSummary.completedAt),
          }) : t.loaded}
      </p>
      {listReady && !historyUnavailable && awaitingExactRow && (
        detailsFailed ? detailError : <p role="status" className="text-muted-foreground">{t.detailsLoading}</p>
      )}
      {listFailed || historyUnavailable ? <p role="alert" className="text-destructive">{t.loadFailed}</p>
        : !listReady ? <p className="text-muted-foreground">{t.loading}</p>
          : rows.length === 0 ? !awaitingExactRow && <p className="text-muted-foreground">{t.empty}</p>
            : (
              <ul className="space-y-2">
                {rows.map((summary, index) => {
                  const selected = selection === summary.assignmentId;
                  const confirmed = confirmedAssignmentId === summary.assignmentId;
                  const detailSummary = detailRead.summaries.get(summary.assignmentId);
                  const visibleSummary = selected ? freshSummary : undefined;
                  return (
                    <RemovalRow key={summary.assignmentId}
                      position={(stamps.get(closedStamp(summary)) ?? 0) > 1 ? index + 1 : null}
                      summary={visibleSummary ?? visibleDetails(detailSummary?.summary ?? summary)}
                      statusUnavailable={!visibleSummary && (detailSummary?.failed || (selected && detailsFailed))}
                      confirmed={confirmed} buttonRef={confirmed ? resultRow : undefined}
                      expanded={selected} onToggle={() => select(summary.assignmentId)}
                      t={t} date={date} number={number}>
                      {selected && (
                        <>
                          {detailsFailed ? detailError : detailPage ? (
                            <>
                              {detailPage.summary.status === 'completed' && (
                                <p className="text-sm text-muted-foreground">{t.completedNotice}</p>
                              )}
                              <RemovalEntries t={t} date={date} entries={detailPage.items} summary={detailPage.summary} />
                            </>
                          ) : <p role="status" className="text-muted-foreground">{t.detailsLoading}</p>}
                          {(detailRead.paging || canGoNext) && (
                            <div className="flex flex-wrap gap-2">
                              <Button type="button" size="sm" variant="outline" className="h-auto min-h-9 whitespace-normal aria-disabled:opacity-50"
                                aria-disabled={!canGoPrevious} onClick={() => {
                                  if (canGoPrevious) goToPage(positions.slice(0, -1));
                                }}>{t.previousPage}</Button>
                              <Button type="button" size="sm" variant="outline" className="h-auto min-h-9 whitespace-normal aria-disabled:opacity-50"
                                aria-disabled={!canGoNext} onClick={() => {
                                  if (canGoNext && detailPage) {
                                    goToPage([...positions, { cursor: next, preceding: preceding + detailPage.items.length }]);
                                  }
                                }}>{t.nextPage}</Button>
                            </div>
                          )}
                        </>
                      )}
                    </RemovalRow>
                  );
                })}
              </ul>
            )}
      {!listFailed && !historyUnavailable && listReady && list.hasNextPage && (
        <Button type="button" size="sm" variant="outline" className="h-auto min-h-9 whitespace-normal aria-disabled:opacity-50"
          aria-disabled={list.isFetching} onClick={() => {
            if (!list.isFetching) void list.fetchNextPage({ cancelRefetch: false });
          }}>{t.moreRemovals}</Button>
      )}
      {list.isFetchingNextPage && <p className="text-muted-foreground">{t.loading}</p>}
    </div>
  );
}

function RemovalRow({ summary, position, statusUnavailable, confirmed, buttonRef, expanded, onToggle, t, date, number, children }: {
  summary: SharingRemovalSummary;
  position: number | null;
  statusUnavailable: boolean;
  confirmed: boolean;
  buttonRef?: React.Ref<HTMLButtonElement>;
  expanded: boolean;
  onToggle: () => void;
  t: Messages;
  date: Intl.DateTimeFormat;
  number: Intl.NumberFormat;
  children: React.ReactNode;
}) {
  const id = useId();
  const unavailable = statusUnavailable || (summary.status === 'completed' && !hasCompletion(summary));
  const count = (n: number) => Number.isSafeInteger(n) && n >= 0 ? number.format(n) : '—';
  return (
    <li className="min-w-0 rounded-md border border-border bg-card">
      <button ref={buttonRef} type="button" className="w-full rounded-md px-3 py-2.5 text-left hover:bg-muted/50 focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-ring focus-visible:outline-none"
        aria-expanded={expanded} aria-controls={`${id}-details`} onClick={onToggle}>
        <span className="flex items-start gap-2">
          <span className="min-w-0 flex-1 space-y-1 [overflow-wrap:anywhere]">
            <span className="block font-medium">{summary.recipientName || t.unknownRecipient}</span>
            <span className="flex flex-wrap gap-x-3 gap-y-1 text-xs text-muted-foreground">
              {position !== null && <span>{formatMessage(t.entryPosition, { position: number.format(position) })}</span>}
              <HistoryTime value={summary.closedAt} date={date} fallback={t.unknownTime}
                label={summary.status === 'cancelled' ? t.invitationCancelledOn : t.accessClosedOn} />
              {!unavailable && summary.status === 'completed' && (
                <HistoryTime value={summary.completedAt} label={t.checksCompletedOn} date={date} />
              )}
            </span>
            <span className="flex flex-wrap gap-x-3 gap-y-1 text-xs text-muted-foreground">
              <span>{t.services} <span className="font-medium text-foreground">{count(summary.serviceCount)}</span></span>
              <span>{t.issuances} <span className="font-medium text-foreground">{count(summary.issuanceCount)}</span></span>
            </span>
          </span>
          <ChevronDown aria-hidden="true" className={`mt-0.5 size-4 shrink-0 text-muted-foreground ${expanded ? 'rotate-180' : ''}`} />
        </span>
        <span className="mt-2 flex flex-wrap gap-1">
          <Badge variant="secondary" className="h-auto max-w-full text-left whitespace-normal">
            {unavailable ? t.unknownStatus : statusMessage(t, summary.status, summary.completedAt)}
          </Badge>
          {confirmed && (
            <Badge variant="outline" className="h-auto max-w-full text-left whitespace-normal">{t.yourSelection}</Badge>
          )}
        </span>
      </button>
      <div id={`${id}-details`} hidden={!expanded} className="min-w-0 space-y-2 border-t border-border px-3 py-2.5">
        {children}
      </div>
    </li>
  );
}

function RemovalEntries({ entries, summary, t, date }: {
  entries: SharingRemovalEntry[];
  summary: SharingRemovalSummary;
  t: Messages;
  date: Intl.DateTimeFormat;
}) {
  if (entries.length === 0) {
    const hasNoPermissions = summary.status === 'no_grants' || summary.status === 'cancelled';
    return <p className="text-muted-foreground">{hasNoPermissions ? t[summary.status] : t.detailsEmpty}</p>;
  }
  return (
    <ul className="divide-y divide-border">
      {entries.map((entry, index) => {
        const completion = permissionCompletion(entry) ? entry.completedAt : null;
        const distinctCheck = !completion || Date.parse(entry.checkedAt ?? '') !== Date.parse(completion);
        const pendingStatus = validTime(entry.checkedAt) || entry.reason ? t.pendingAfterCheck : t.noCheckResult;
        const status = entry.status === 'pending' ? pendingStatus : statusMessage(t, entry.status, completion);
        return (
          <li key={index} className="min-w-0 space-y-1 py-2 first:pt-0 last:pb-0 [overflow-wrap:anywhere]">
            <div className="flex flex-wrap items-start justify-between gap-1 sm:gap-2">
              <div className="min-w-0">
                <p className="font-medium">{entry.serviceName || t.unknownService}</p>
                <p className="text-xs text-muted-foreground">{entry.clientName || t.unknownClient}</p>
              </div>
              <Badge variant="secondary" className="h-auto max-w-full text-left whitespace-normal">
                {status}
                {completion && <time dateTime={completion}>{date.format(new Date(completion))}</time>}
              </Badge>
            </div>
            {entry.reason && ['history', 'confirmation', 'timeout', 'checking'].includes(entry.reason) && (
              <p className="text-sm">{t[entry.reason]}</p>
            )}
            <p className="flex flex-wrap gap-x-3 gap-y-1 text-xs text-muted-foreground">
              <HistoryTime value={entry.issuedAt} label={t.issuedOn} fallback={t.unknownTime} date={date} />
              {distinctCheck && <HistoryTime value={entry.checkedAt} label={t.checkedOn} date={date} />}
            </p>
          </li>
        );
      })}
    </ul>
  );
}
