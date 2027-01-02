import { useCallback, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore } from 'react';
import type { Ref, RefObject } from 'react';
import { focusManager, matchQuery, onlineManager, useQueryClient } from '@tanstack/react-query';
import { LibraryBig, RefreshCw, Search, X } from 'lucide-react';
import { useMe } from '@/account/hooks';
import { normalizeAccountId } from '@/account/organizationSharing';
import { ServiceRequestsSection } from '@/account/ServiceRequestsSection';
import { canReviewChangedRequest, requestDeadline, sameNavigationRequest, sameRequestDetails, serviceRequestsKey, withdrawalReceiptFor, withdrawalReceiptsKey } from '@/account/serviceRequests';
import { Button } from '@/components/ui/button';
import { Skeleton } from '@/components/ui/skeleton';
import { formatMessage, useLocale, useMessages } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { catalogReturnMessages } from '@/i18n/catalogReturn';
import { ApiError, apiErrorCode } from '@/lib/api';
import { cn } from '@/lib/utils';
import type { CatalogDto, ServiceRequestDto, SharedServiceListing } from '@/types/api';
import { catalogEntries, catalogLabelKey, catalogQueryKey, isAuthFailure, sharedListingQueryKey, useCatalog, useSharedListing } from './catalog';
import type { CatalogEntry, GuideAction, SharedCatalogEntry } from './catalog';
import { useCatalogReturn } from './catalogReturn';
import { CatalogInspector, CatalogInspectorPlaceholder, CatalogServiceRow, CatalogSetupDialog, CatalogSharedInspector } from './CatalogInspector';
import { InstructionsUnavailable } from './InstructionsUnavailable';
import type { RequestShortcut } from './ListingRequests';

const RETURN_URL = encodeURIComponent('/app/catalog');
const DESKTOP_CATALOG = '(min-width: 1024px)';
const COLUMN_LAYOUT = 'grid items-start gap-5 min-[1024px]:grid-cols-[minmax(0,7fr)_minmax(0,5fr)]';

type ListingBlock = { kind: 'auth' | 'unavailable' } | { kind: 'retryable'; entry: SharedCatalogEntry; retrying: boolean };

function stopListingRetry(block: ListingBlock | undefined): ListingBlock | undefined {
  return block?.kind === 'retryable' && block.retrying ? { ...block, retrying: false } : block;
}

function isRetryableCatalogFailure(error: unknown): boolean {
  // Match the listing reader's failure categories for an explicit recovery.
  return !isAuthFailure(error) && !(error instanceof ApiError && error.status === 404);
}

function entryForRequest(entries: CatalogEntry[], request: ServiceRequestDto): SharedCatalogEntry | undefined {
  const candidates = entries.filter((entry): entry is SharedCatalogEntry => entry.kind === 'listing'
    && normalizeAccountId(entry.id) === normalizeAccountId(request.publicationId));
  return candidates.length === 1 && candidates[0].sharedMode === request.mode ? candidates[0] : undefined;
}

function subscribeToDesktop(callback: () => void) {
  const media = window.matchMedia(DESKTOP_CATALOG);
  media.addEventListener('change', callback);
  return () => media.removeEventListener('change', callback);
}

const desktopMatches = () => window.matchMedia(DESKTOP_CATALOG).matches;
const isOnline = () => onlineManager.isOnline();

export function CatalogPage() {
  const me = useMe();
  const { refetch: refetchAccount } = me;
  const focusResultsAfterRefreshRef = useRef(false);
  const [instructionsAccount, setInstructionsAccount] = useState<string>();
  const accountFailureFocused = useRef(false);
  const accountId = me.isSuccess && typeof me.data?.userId === 'string' ? normalizeAccountId(me.data.userId) : undefined;

  const refreshAccount = useCallback(async () => {
    const fresh = await refetchAccount();
    if (fresh.isSuccess && typeof fresh.data?.userId === 'string') return normalizeAccountId(fresh.data.userId);
    return undefined;
  }, [refetchAccount]);
  const rememberInstructionsAccount = useCallback((attemptAccount: string | undefined) => {
    accountFailureFocused.current = false;
    setInstructionsAccount(attemptAccount);
  }, []);

  return (
    <section aria-labelledby="catalog-heading" className="min-w-0 space-y-5">
      {instructionsAccount && instructionsAccount !== accountId && (
        <InstructionsUnavailable onReady={element => {
          if (accountFailureFocused.current) return;
          accountFailureFocused.current = true;
          focusAndScroll(element);
        }} />
      )}
      {accountId ? (
        <CatalogForAccount key={accountId} accountId={accountId} checkingAccount={me.isFetching}
          accountPaused={me.isPaused} onRefreshAccount={refreshAccount} focusResultsAfterRefreshRef={focusResultsAfterRefreshRef}
          onInstructionsAccount={rememberInstructionsAccount} />
      ) : (
        <>
          <CatalogHeader refreshing={me.isFetching} onRefresh={() => { void me.refetch(); }} />
          {me.isPaused ? <CatalogOffline /> : me.isPending ? <CatalogLoading /> : <CatalogLoadError error={me.error} />}
        </>
      )}
    </section>
  );
}

function CatalogHeader({ refreshing, onRefresh }: { refreshing: boolean; onRefresh: () => void }) {
  const t = useMessages(catalogMessages);

  return (
    <header className="flex flex-wrap items-start justify-between gap-x-4 gap-y-3">
      <div className="min-w-0 space-y-1.5">
        <h1 id="catalog-heading" className="text-3xl font-semibold tracking-tight sm:text-4xl">{t.heading}</h1>
        <p id="catalog-search-help" className="text-sm text-muted-foreground">{t.intro}</p>
      </div>
      <Button type="button" variant="outline" className="h-auto min-h-10 max-w-full whitespace-normal" disabled={refreshing} onClick={onRefresh}>
        <RefreshCw aria-hidden="true" /> {t.refresh}
      </Button>
    </header>
  );
}

function CatalogLoading({ refreshing = false }: { refreshing?: boolean }) {
  const t = useMessages(catalogMessages);

  return (
    <div className="space-y-3">
      <p role="status" className="text-sm text-muted-foreground">{refreshing ? t.refreshing : t.loading}</p>
      <div className={COLUMN_LAYOUT} aria-hidden="true">
        <div className="space-y-2">
          <Skeleton className="h-11 w-full rounded-lg" />
          <Skeleton className="h-36 w-full rounded-xl" />
        </div>
        <Skeleton className="hidden h-56 min-[1024px]:block" />
      </div>
    </div>
  );
}

function CatalogOffline() {
  const t = useMessages(catalogMessages);

  return (
    <div className="rounded-xl border border-border bg-card p-4">
      <p role="alert" className="text-sm text-foreground">{t.offlineNotice}</p>
    </div>
  );
}

function CatalogLoadError({ error, listingAuthFailed = false }: { error?: unknown; listingAuthFailed?: boolean }) {
  const t = useMessages(catalogMessages);
  if (apiErrorCode(error, 403) === 'no_default_space') {
    return (
      <div className="rounded-xl border border-border bg-card p-4">
        <p role="status" className="text-sm text-muted-foreground">{t.noPersonalSpace}</p>
      </div>
    );
  }
  const authRequired = isAuthFailure(error);
  return (
    <div className="space-y-3 rounded-xl border border-border bg-card p-4">
      <p role="alert" className="text-sm text-foreground">
        {listingAuthFailed ? t.listingAuthRequired : authRequired ? t.authRequired : t.loadFailed}
      </p>
      {(listingAuthFailed || authRequired) && (
        <Button asChild variant="outline" className="min-h-10">
          <a href={`${listingAuthFailed ? '/signin/korat' : '/app/signin'}?returnUrl=${RETURN_URL}`}>
            {listingAuthFailed ? t.continueSso : t.signIn}
          </a>
        </Button>
      )}
    </div>
  );
}

function focusNextFrame(ref: { current: HTMLElement | null }) {
  window.requestAnimationFrame(() => ref.current?.focus());
}

function focusAndScroll(element: HTMLElement) {
  element.focus();
  element.scrollIntoView?.({ block: 'center' });
}

function CatalogForAccount({ accountId, checkingAccount, accountPaused, onRefreshAccount, focusResultsAfterRefreshRef, onInstructionsAccount }: {
  accountId: string;
  checkingAccount: boolean;
  accountPaused: boolean;
  onRefreshAccount: () => Promise<string | undefined>;
  focusResultsAfterRefreshRef: RefObject<boolean>;
  onInstructionsAccount: (accountId: string | undefined) => void;
}) {
  const locale = useLocale();
  const t = catalogMessages[locale];
  const returnText = catalogReturnMessages[locale];
  const { hint: returnHint, remember: rememberReturn, clear: clearReturn } = useCatalogReturn(accountId);
  const [returnVerified, setReturnVerified] = useState<{ hint: typeof returnHint; updatedAt: number }>();
  const returnRevision = useRef<{ id: string; revision: string } | undefined>(undefined);
  const focusReturnedRef = useRef(false);
  const [returnMissing, setReturnMissing] = useState(false);
  const mountedRef = useRef(true);
  const client = useQueryClient();
  const [listingBlock, setListingBlock] = useState<ListingBlock>();
  const catalogBlocked = listingBlock !== undefined;
  const [verifying, setVerifying] = useState(false);
  const [shortcut, setShortcut] = useState<RequestShortcut>();
  const instructionsTarget = shortcut?.request;
  const [instructionsFailed, setInstructionsFailed] = useState(false);
  const [selected, setSelected] = useState<string | null>();
  const instructionsActive = useRef(false);
  const navigationRunning = useRef(false);
  const pendingInstructionsFocus = useRef<ServiceRequestDto | undefined>(undefined);
  const pendingInstructionsFailure = useRef<ServiceRequestDto | undefined>(undefined);
  const disconnections = useRef(0);
  const query = useCatalog(accountId, !catalogBlocked);
  const catalogRead = client.getQueryState(catalogQueryKey(accountId))?.dataUpdateCount ?? 0;
  const { refetch: refreshCatalog } = query;
  const desktop = useSyncExternalStore(subscribeToDesktop, desktopMatches);
  const subscribeToOnline = useCallback((notify: () => void) => onlineManager.subscribe((connected) => {
    if (!connected) {
      disconnections.current++;
      // A reconnect must not reuse a response started before the disconnect, even on the first read.
      void client.cancelQueries({ queryKey: catalogQueryKey(accountId), exact: true });
      void client.cancelQueries({ queryKey: sharedListingQueryKey(accountId) });
      setListingBlock(stopListingRetry);
      if (instructionsActive.current) {
        pendingInstructionsFocus.current = undefined;
        setInstructionsFailed(true);
        setSelected(null);
      }
    } else if (!catalogBlocked) {
      // Start the new catalog read before reopening the inspector.
      void refreshCatalog({ cancelRefetch: false });
    }
    notify();
  }), [accountId, client, catalogBlocked, refreshCatalog]);
  const online = useSyncExternalStore(subscribeToOnline, isOnline);
  const [search, setSearch] = useState('');
  const [listingVisit, setListingVisit] = useState(0);
  const latestListingVisit = useRef(0);
  const startListingVisit = useCallback(() => {
    latestListingVisit.current++;
    setListingVisit(latestListingVisit.current);
  }, []);
  const [mobileOpen, setMobileOpen] = useState(false);
  const [setup, setSetup] = useState<{ key: string; loadedAt: number }>();
  const searchRef = useRef<HTMLInputElement>(null);
  const headingRef = useRef<HTMLHeadingElement>(null);
  const rowRef = useRef<HTMLButtonElement>(null);
  const pendingRowFocus = useRef(false);
  const setupTriggerRef = useRef<HTMLButtonElement>(null);
  const offline = !online || accountPaused || query.isPaused;
  const refreshing = query.isFetching || checkingAccount || verifying;
  const data = !offline && !refreshing && !catalogBlocked && query.isSuccess && query.isFetchedAfterMount ? query.data : undefined;
  const catalogRows = query.isSuccess && query.isFetchedAfterMount ? catalogEntries(query.data) : [];
  const entries = data ? catalogRows : [];
  const terms = catalogLabelKey(search).toLocaleLowerCase(locale).split(/\s+/).filter(Boolean);
  const filteredRows = catalogRows.filter(({ name, spaceName }) => {
    const text = catalogLabelKey(`${name} ${spaceName}`).toLocaleLowerCase(locale);
    return terms.every((term) => text.includes(term));
  });
  const matches = data ? filteredRows : [];
  // The current selection stays open during an account check even while its data is hidden.
  const returnSelectionOpen = Boolean(returnHint && (desktop || mobileOpen)
    && selected === `shared:${returnHint.publicationId}` && filteredRows.some(entry => entry.key === selected));
  const potentiallySelected = selected === undefined
    ? matches.find(({ kind }) => kind !== 'listing')
    : matches.find(({ key }) => key === selected);
  const instructionsEntry = instructionsTarget ? entryForRequest(entries, instructionsTarget) : undefined;
  const selectedEntry = instructionsTarget && (instructionsFailed
    || potentiallySelected !== instructionsEntry)
    ? undefined : potentiallySelected;
  const showingMobileDetail = mobileOpen && selectedEntry?.key === selected;
  const retryingListing = listingBlock?.kind === 'retryable' && listingBlock.retrying;
  const explicitRetry = !offline && !refreshing && listingBlock?.kind === 'retryable' && listingBlock.retrying ? listingBlock.entry : undefined;
  const sharedEntry = selectedEntry?.kind === 'listing' && (desktop || showingMobileDetail) ? selectedEntry : explicitRetry;
  // The search field contains only the user's filter. Keep the field mounted while
  // verifying the profile for a reminder, but withhold all catalog and inspector data.
  const preservingSearch = !offline && !catalogBlocked && !verifying && checkingAccount
    && query.isSuccess && query.isFetchedAfterMount && !query.isFetching
    && (desktop || !mobileOpen);
  const { listing, queryKey: listingKey } = useSharedListing({
    accountId, entry: sharedEntry, visit: listingVisit, catalogRead, refreshOnFocus: false,
    expectedRevision: () => sharedEntry?.id === returnRevision.current?.id ? returnRevision.current?.revision : undefined,
    onFailure: (failure, entry) => {
      if (latestListingVisit.current !== listingVisit) return;
      clearReturn();
      setListingBlock(failure === 'retryable' ? { kind: 'retryable', entry, retrying: false } : { kind: failure });
    },
  });
  const checkingListing = listing.isFetching || listing.isPaused || !listing.isFetchedAfterMount;
  const blockedInspector = listingBlock?.kind === 'unavailable' || listingBlock?.kind === 'retryable';
  const listingFailure = listingBlock?.kind === 'unavailable' ? 'unavailable'
    : listingBlock?.kind === 'retryable' && !listingBlock.retrying ? 'retryable' : undefined;
  const setupEntry = setup?.loadedAt === query.dataUpdatedAt
    ? entries.find((entry) => entry.key === setup.key && entry.kind === 'setup')
    : undefined;

  const clearInstructions = useCallback(() => {
    instructionsActive.current = false;
    pendingInstructionsFocus.current = undefined;
    pendingInstructionsFailure.current = undefined;
    setShortcut(undefined);
    setInstructionsFailed(false);
    onInstructionsAccount(undefined);
  }, [onInstructionsAccount]);

  // Retain only the latest change to this shortcut. A fresh listing and
  // matching inbox are still required before showing any history or action.
  const observeSentRequests = useCallback((rows: readonly ServiceRequestDto[], now: number) => {
    if (!shortcut || shortcut.localWithdrawal) return;
    const observed = rows.find(row => canReviewChangedRequest(row, shortcut.request, now, shortcut.observed));
    if (observed && observed.status !== shortcut.observed?.status) {
      setShortcut(current => current === shortcut ? { ...current, observed } : current);
    }
  }, [shortcut]);

  function selectEntry(entry: CatalogEntry) {
    pendingRowFocus.current = false;
    clearInstructions();
    focusReturnedRef.current = false;
    setReturnMissing(false);
    returnRevision.current = undefined;
    setSelected(entry.key);
    startListingVisit();
    setMobileOpen(true);
    if (!desktop) focusNextFrame(headingRef);
  }

  function handleGuideAction(source: SharedServiceListing, action: GuideAction) {
    // A refresh can start before React removes the previous controls.
    if (latestListingVisit.current !== listingVisit) return false;
    const catalog = client.getQueryState(catalogQueryKey(accountId));
    const detail = client.getQueryState(listingKey);
    const currentCatalog = data !== undefined && catalog?.status === 'success' && catalog.data === data;
    // An explicit retry can verify this exact listing even after a retryable catalog failure.
    // The old results remain blocked and may not provide any guide controls.
    const currentRetry = explicitRetry !== undefined && source.id === explicitRetry.id
      && normalizeAccountId(source.accountId) === accountId && (catalog?.status === 'success'
        || (catalog?.status === 'error' && isRetryableCatalogFailure(catalog.error)));
    if ((!currentCatalog && !currentRetry) || catalog?.fetchStatus !== 'idle'
      || detail?.status !== 'success' || detail.fetchStatus !== 'idle' || detail.data !== source) return false;
    if (action !== 'copy') returnRevision.current = { id: source.id, revision: source.revision };
    if (action === 'request') rememberReturn(source);
    return true;
  }

  useEffect(() => {
    mountedRef.current = true;
    return () => { mountedRef.current = false; };
  }, []);

  // Two catalog reads can finish in one render while the account is being checked.
  // Observe each successful read so a returning ID cannot reopen its old selection.
  useLayoutEffect(() => {
    if (instructionsTarget || !selected?.startsWith('shared:')) return;
    const key = catalogQueryKey(accountId);
    return client.getQueryCache().subscribe(event => {
      if (event.type !== 'updated' || event.action.type !== 'success' || event.action.manual
        || !matchQuery({ queryKey: key, exact: true }, event.query)) return;
      const shared = client.getQueryData<CatalogDto>(key)?.shared;
      if (shared?.status !== 'ready' || shared.services.some(row => `shared:${row.id}` === selected)) return;
      setSelected(null);
      setMobileOpen(false);
      setReturnMissing(true);
    });
  }, [accountId, client, instructionsTarget, selected]);

  // A reminder never supplies a row. Verify the signed-in account against a new
  // catalog read before offering an explicit return, including on window focus.
  useEffect(() => {
    if (!returnHint) return;
    if (catalogBlocked) {
      // Failure clears the old hint. A guide opened after successful retry may create a new one.
      if ((!retryingListing && !verifying) || (query.isError && !isRetryableCatalogFailure(query.error))) clearReturn();
      return;
    }
    if (query.isError) { clearReturn(); return; }
    if (offline || verifying || query.isFetching || !query.isFetchedAfterMount || !query.isSuccess) return;
    if (query.data.shared.status === 'signIn') return;
    if (!catalogEntries(query.data).some(entry => entry.kind === 'listing' && entry.id === returnHint.publicationId)) {
      clearReturn();
      return;
    }
    if (returnSelectionOpen) return;
    let current = true;
    void onRefreshAccount().then(freshAccount => {
      if (!current) return;
      if (freshAccount !== accountId || returnHint.expiresAt <= Date.now()) clearReturn();
      else setReturnVerified({ hint: returnHint, updatedAt: query.dataUpdatedAt });
    });
    return () => { current = false; };
  }, [accountId, catalogBlocked, clearReturn, offline, onRefreshAccount, query.data, query.dataUpdatedAt,
    query.error, query.isError, query.isFetchedAfterMount, query.isFetching, query.isSuccess, returnHint, returnSelectionOpen, retryingListing, verifying]);

  const returnCandidate = returnHint && data && !returnSelectionOpen
    && returnVerified?.hint === returnHint && returnVerified.updatedAt === query.dataUpdatedAt
    ? entries.find((entry): entry is SharedCatalogEntry => entry.kind === 'listing' && entry.id === returnHint.publicationId)
    : undefined;

  async function rereadCatalog() {
    const connection = disconnections.current;
    const current = () => mountedRef.current && connection === disconnections.current && isOnline();
    const freshAccount = await onRefreshAccount();
    if (!mountedRef.current) return { kind: 'cancelled' } as const;
    if (freshAccount !== accountId || !current()) return { kind: 'account' } as const;
    const key = catalogQueryKey(accountId);
    // A still-pending catalog read may have started before the click.
    await client.cancelQueries({ queryKey: key, exact: true });
    if (!current()) return { kind: 'cancelled' } as const;
    const previousReads = client.getQueryState(key)?.dataUpdateCount ?? 0;
    const fresh = await refreshCatalog();
    if (!current()) return { kind: 'cancelled' } as const;
    const reads = client.getQueryState(key)?.dataUpdateCount ?? 0;
    return fresh.isSuccess && reads > previousReads ? { kind: 'ready', data: fresh.data } as const
      : { kind: 'unavailable' } as const;
  }

  async function returnToService() {
    if (!returnCandidate || !returnHint || verifying || navigationRunning.current) return;
    if (returnHint.expiresAt <= Date.now()) { clearReturn(); return; }
    const expected = returnHint;
    clearInstructions();
    pendingRowFocus.current = false;
    setSelected(null);
    setMobileOpen(false);
    navigationRunning.current = true;
    setVerifying(true);
    setSetup(undefined);
    try {
      const fresh = await rereadCatalog();
      if (fresh.kind === 'cancelled') return;
      if (fresh.kind === 'account') { clearReturn(); return; }
      const entry = fresh.kind === 'ready' && expected.expiresAt > Date.now()
        ? catalogEntries(fresh.data).find((item): item is SharedCatalogEntry => item.kind === 'listing' && item.id === expected.publicationId)
        : undefined;
      clearReturn();
      if (!entry) {
        setReturnMissing(true);
        focusNextFrame(searchRef);
        return;
      }
      setReturnMissing(false);
      setSearch('');
      returnRevision.current = { id: entry.id, revision: expected.revision };
      setSelected(entry.key);
      startListingVisit();
      setMobileOpen(true);
      focusReturnedRef.current = true;
    } finally {
      navigationRunning.current = false;
      if (mountedRef.current) setVerifying(false);
    }
  }

  async function openInstructions(request: ServiceRequestDto, retry = false) {
    if (verifying || navigationRunning.current) return;
    instructionsActive.current = true;
    navigationRunning.current = true;
    onInstructionsAccount(accountId);
    // Reordering the inbox can replace its objects. Only a different request or
    // deliberate navigation to the verified confirmation starts a new shortcut.
    const resume = shortcut?.request.id === request.id && (retry || shortcut.localWithdrawal
      || (shortcut.observed && !sameNavigationRequest(request, shortcut.observed, Date.now())));
    if (!resume) setShortcut({ request });
    const original = resume ? shortcut.request : request;
    setInstructionsFailed(false);
    // The previous listing's retry belongs to its own catalog read.
    setListingBlock(undefined);
    pendingInstructionsFocus.current = original;
    pendingInstructionsFailure.current = original;
    pendingRowFocus.current = false;
    focusReturnedRef.current = false;
    setReturnMissing(false);
    returnRevision.current = undefined;
    setSelected(null);
    setMobileOpen(false);
    setSetup(undefined);
    startListingVisit();
    setVerifying(true);
    try {
      const fresh = await rereadCatalog();
      if (!mountedRef.current || !instructionsActive.current) return;
      const receipt = withdrawalReceiptFor(client.getQueryData<readonly ServiceRequestDto[]>(withdrawalReceiptsKey(accountId)), request);
      const entry = fresh.kind === 'ready' && (receipt || (resume && shortcut.observed) || requestDeadline(original) > Date.now())
        ? entryForRequest(catalogEntries(fresh.data), original) : undefined;
      if (!entry) {
        setInstructionsFailed(true);
        return;
      }
      clearReturn();
      setSearch('');
      returnRevision.current = { id: entry.id, revision: original.revision };
      setSelected(entry.key);
      setMobileOpen(true);
    } finally {
      navigationRunning.current = false;
      if (mountedRef.current) setVerifying(false);
    }
  }

  function focusInstructions(request: ServiceRequestDto, button: HTMLButtonElement) {
    if (pendingInstructionsFocus.current !== request || !button.isConnected) return;
    pendingInstructionsFocus.current = undefined;
    pendingInstructionsFailure.current = undefined;
    focusAndScroll(button);
  }

  function focusInstructionsFailure(request: ServiceRequestDto, element: HTMLParagraphElement) {
    if (pendingInstructionsFailure.current !== request || !element.isConnected) return;
    pendingInstructionsFailure.current = undefined;
    pendingInstructionsFocus.current = undefined;
    focusAndScroll(element);
  }

  useEffect(() => {
    if (focusReturnedRef.current && sharedEntry && !checkingListing && listing.isSuccess) {
      focusReturnedRef.current = false;
      focusNextFrame(headingRef);
    }
  }, [checkingListing, listing.isSuccess, sharedEntry]);

  function retryListing() {
    if (listingBlock?.kind !== 'retryable' || offline) return;
    if (instructionsTarget) {
      void openInstructions(instructionsTarget, true);
      return;
    }
    startListingVisit();
    setListingBlock({ ...listingBlock, retrying: true });
  }

  const refresh = useCallback(async () => {
    pendingRowFocus.current = false;
    pendingInstructionsFocus.current = undefined;
    if (!instructionsActive.current) onInstructionsAccount(undefined);
    setSetup(undefined);
    void client.invalidateQueries({ queryKey: serviceRequestsKey(accountId), exact: true });
    if (!catalogBlocked) {
      if (accountPaused) void onRefreshAccount();
      void refreshCatalog();
      return;
    }
    if (offline || verifying || navigationRunning.current) return;

    focusResultsAfterRefreshRef.current = true;
    setListingBlock(stopListingRetry);
    const connection = disconnections.current;
    const sameConnection = () => connection === disconnections.current && isOnline();
    setVerifying(true);
    try {
      if (await onRefreshAccount() !== accountId || !sameConnection()) return;
      const key = catalogQueryKey(accountId);
      const previousReads = client.getQueryState(key)?.dataUpdateCount ?? 0;
      const fresh = await refreshCatalog();
      const reads = client.getQueryState(key)?.dataUpdateCount ?? 0;
      if (fresh.isSuccess && reads > previousReads && sameConnection()) {
        clearInstructions();
        setSelected(null);
        returnRevision.current = undefined;
        setMobileOpen(false);
        setListingBlock(undefined);
      } else if (isAuthFailure(fresh.error) && sameConnection()) {
        setListingBlock({ kind: 'auth' });
      } else if (fresh.isError && !isRetryableCatalogFailure(fresh.error) && sameConnection()) {
        setListingBlock({ kind: 'unavailable' });
      }
    } finally {
      setVerifying(false);
    }
  }, [accountId, accountPaused, catalogBlocked, clearInstructions, client, focusResultsAfterRefreshRef, offline, onInstructionsAccount, onRefreshAccount, refreshCatalog, verifying]);

  const closeInstructions = useCallback(() => {
    clearInstructions();
    setSelected(null);
    returnRevision.current = undefined;
    startListingVisit();
    setMobileOpen(false);
  }, [clearInstructions, startListingVisit]);

  const backToResults = useCallback(() => {
    if (catalogBlocked) {
      void refresh();
      return;
    }
    if (instructionsActive.current) {
      closeInstructions();
      focusNextFrame(searchRef);
      return;
    }
    setMobileOpen(false);
    if (returnSelectionOpen) {
      // Closing the mobile guide starts an account check, which removes the rows.
      pendingRowFocus.current = true;
      setReturnVerified(undefined);
      focusNextFrame(searchRef);
    } else {
      focusNextFrame(rowRef.current?.isConnected ? rowRef : searchRef);
    }
  }, [catalogBlocked, closeInstructions, refresh, returnSelectionOpen]);

  useEffect(() => {
    if (!pendingRowFocus.current || !data || (returnHint && !returnCandidate)) return;
    const frame = window.requestAnimationFrame(() => {
      if (!pendingRowFocus.current) return;
      pendingRowFocus.current = false;
      if (document.activeElement === document.body || document.activeElement === searchRef.current) {
        (rowRef.current?.isConnected ? rowRef.current : searchRef.current)?.focus();
      }
    });
    return () => window.cancelAnimationFrame(frame);
  }, [data, returnCandidate, returnHint]);

  useEffect(() => {
    if (data && focusResultsAfterRefreshRef.current) {
      focusResultsAfterRefreshRef.current = false;
      focusNextFrame(searchRef);
    }
  }, [data, focusResultsAfterRefreshRef]);

  useEffect(() => {
    if (listingFailure && !offline && !refreshing && !instructionsTarget) focusNextFrame(headingRef);
  }, [listingFailure, offline, refreshing, instructionsTarget]);

  const showingSharedListing = sharedEntry !== undefined;
  useEffect(() => {
    if (!retryingListing && !showingSharedListing && !returnHint) return;
    function onFocus() {
      if (!isOnline()) return;
      if (retryingListing) {
        // A new visit checks the exact listing and mounts a fresh inbox, even if
        // the listing response is identical. During an account check it waits for
        // the profile to finish, without starting a read of the blocked catalog.
        startListingVisit();
      } else if (!catalogBlocked) {
        void refreshCatalog({ cancelRefetch: false });
      }
    }
    // The ordinary catalog handles tab visibility itself. Retry visits handle
    // visibility and window focus explicitly so both invalidate older controls.
    const unsubscribe = retryingListing
      ? focusManager.subscribe(focused => { if (focused) onFocus(); })
      : undefined;
    window.addEventListener('focus', onFocus);
    return () => {
      unsubscribe?.();
      window.removeEventListener('focus', onFocus);
    };
  }, [catalogBlocked, retryingListing, showingSharedListing, refreshCatalog, returnHint, startListingVisit]);

  useEffect(() => {
    if ((!data && !blockedInspector && !preservingSearch) || offline || (refreshing && !preservingSearch) || setupEntry) return;

    function onKey(event: KeyboardEvent) {
      if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
      const target = event.target;
      if (target instanceof HTMLElement && target.closest('[role="menu"], [role="dialog"]')) return;
      if (event.key === 'Escape') {
        if (target === searchRef.current) {
          pendingRowFocus.current = false;
          pendingInstructionsFocus.current = undefined;
          pendingInstructionsFailure.current = undefined;
          setSearch('');
        } else if (blockedInspector || (showingMobileDetail && !desktop)) {
          backToResults();
        }
        return;
      }
      if (event.key !== '/' || (target instanceof HTMLElement
        && (target.isContentEditable || target.closest('input, textarea, select')))) return;

      event.preventDefault();
      if (blockedInspector) {
        void refresh();
        return;
      }
      pendingRowFocus.current = false;
      pendingInstructionsFocus.current = undefined;
      pendingInstructionsFailure.current = undefined;
      if (!desktop) {
        if (instructionsActive.current) backToResults();
        else setMobileOpen(false);
      }
      focusNextFrame(searchRef);
    }

    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [data, blockedInspector, offline, refreshing, preservingSearch, setupEntry, showingMobileDetail, desktop, backToResults, refresh]);

  const content = (
    <>
      <CatalogHeader refreshing={refreshing && !offline} onRefresh={() => { void refresh(); }} />
      {instructionsTarget && (instructionsFailed || offline || !refreshing && (query.isError || listingBlock?.kind === 'auth'
        || listingFailure || (data && mobileOpen && !instructionsEntry))) && (
        <InstructionsUnavailable onReady={element => focusInstructionsFailure(instructionsTarget, element)} />
      )}
      {returnMissing && data && <p role="status" className="text-sm text-muted-foreground">{returnText.unavailable}</p>}
      {returnCandidate && (
        <div className="flex flex-wrap items-center gap-3 rounded-xl border border-border bg-card p-4">
          <p className="min-w-0 flex-1 basis-56 text-sm text-muted-foreground">{returnText.reminder}</p>
          <Button type="button" variant="outline" className="h-auto min-h-11 whitespace-normal" onClick={() => { void returnToService(); }}>
            {returnText.returnToService}
          </Button>
          <Button type="button" variant="ghost" size="icon" className="min-h-11 min-w-11" aria-label={returnText.dismiss}
            onClick={() => { pendingRowFocus.current = false; clearReturn(); focusNextFrame(searchRef); }}><X aria-hidden="true" /></Button>
        </div>
      )}
      {offline ? <CatalogOffline /> : !preservingSearch && (refreshing || (!data && !query.error && !catalogBlocked)) ? <CatalogLoading refreshing={query.isFetchedAfterMount} /> : (
        listingBlock?.kind === 'auth' ? <CatalogLoadError listingAuthFailed /> :
        (data || blockedInspector || preservingSearch) ? (
          <div className={blockedInspector ? 'max-w-xl' : COLUMN_LAYOUT}>
            {(data || preservingSearch) && <section aria-label={data ? t.results : undefined} className={cn('min-w-0 space-y-4', showingMobileDetail && 'hidden min-[1024px]:block')}>
              <div className="relative">
                <Search aria-hidden="true" className="pointer-events-none absolute top-1/2 left-3.5 size-4 -translate-y-1/2 text-muted-foreground" />
                <input
                  type="search"
                  ref={searchRef}
                  aria-label={t.search}
                  aria-describedby="catalog-search-help"
                  placeholder={t.searchPlaceholder}
                  value={search}
                  onFocus={() => {
                    pendingInstructionsFocus.current = undefined;
                    pendingInstructionsFailure.current = undefined;
                  }}
                  onPointerDown={() => { pendingRowFocus.current = false; }}
                  onClick={() => { pendingRowFocus.current = false; }}
                  onChange={(event) => {
                    pendingRowFocus.current = false;
                    pendingInstructionsFocus.current = undefined;
                    pendingInstructionsFailure.current = undefined;
                    setSearch(event.target.value);
                  }}
                  autoComplete="off"
                  spellCheck={false}
                  className="h-11 w-full rounded-lg border border-input bg-card pr-12 pl-10 text-base outline-none sm:text-sm focus-visible:ring-2 focus-visible:ring-ring [&::-webkit-search-cancel-button]:appearance-none"
                />
                {search ? (
                  <Button variant="ghost" size="icon" type="button" aria-label={t.clearSearch}
                    className="absolute top-1/2 right-1.5 -translate-y-1/2" onClick={() => {
                      pendingRowFocus.current = false;
                      setSearch('');
                      searchRef.current?.focus();
                    }}>
                    <X aria-hidden="true" />
                  </Button>
                ) : (
                  <kbd aria-hidden="true" className="pointer-events-none absolute top-1/2 right-3 hidden -translate-y-1/2 rounded border border-border px-1.5 font-mono text-xs text-muted-foreground min-[1024px]:inline-block">/</kbd>
                )}
              </div>
              {data ? (
                <>
                  <CatalogResultCount count={matches.length} filtered={terms.length > 0} />
                  {entries.length === 0 || matches.length === 0 ? (
                    <CatalogEmpty filtered={entries.length > 0} />
                  ) : (
                    <>
                      <CatalogGroup label={t.owned} entries={matches.filter(({ kind }) => kind !== 'listing')}
                        selectedKey={selectedEntry?.key} selectedRowRef={rowRef} onSelect={selectEntry} />
                      <CatalogGroup label={t.shared} entries={matches.filter(({ kind }) => kind === 'listing')}
                        selectedKey={selectedEntry?.key} selectedRowRef={rowRef} onSelect={selectEntry} />
                    </>
                  )}
                  {data.shared.status === 'signIn' && <SharedCatalogSignIn />}
                </>
              ) : (
                <>
                  <p role="status" className="text-sm text-muted-foreground">{t.refreshing}</p>
                  <Skeleton aria-hidden="true" className="h-36 w-full rounded-xl" />
                </>
              )}
            </section>}
            {preservingSearch ? <Skeleton aria-hidden="true" className="hidden h-56 min-[1024px]:block" /> : sharedEntry || blockedInspector ? (
              <CatalogSharedInspector mobileOpen={showingMobileDetail || blockedInspector} headingRef={headingRef} onBack={backToResults}
                data={!checkingListing && listing.isSuccess ? listing.data : undefined} reference={sharedEntry?.reference} failure={listingFailure}
                onRetry={retryListing} onRefreshResults={blockedInspector ? backToResults : undefined} onGuideAction={handleGuideAction}
                shortcut={shortcut} onInstructionsReady={focusInstructions} onInstructionsUnavailable={focusInstructionsFailure}
                onShowListingRequests={(request, history) => {
                  if (latestListingVisit.current !== listingVisit || !instructionsActive.current || request !== instructionsTarget) return;
                  if (!history) return clearInstructions();
                  setShortcut({ request, observed: history.row, reviewing: true });
                  if (history.heading.isConnected) focusAndScroll(history.heading);
                }} />
            ) : selectedEntry && selectedEntry.kind !== 'listing' ? (
              <CatalogInspector entry={selectedEntry} mobileOpen={showingMobileDetail}
                headingRef={headingRef} onBack={backToResults}
                onSetup={(button, entry) => {
                  setupTriggerRef.current = button;
                  setSetup({ key: entry.key, loadedAt: query.dataUpdatedAt });
                }} />
            ) : <CatalogInspectorPlaceholder />}
          </div>
        ) : <CatalogLoadError error={query.error} />
      )}
      {setupEntry?.kind === 'setup' && (
        <CatalogSetupDialog entry={setupEntry} onClose={() => setSetup(undefined)} onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (setupTriggerRef.current?.isConnected) setupTriggerRef.current.focus();
        }} />
      )}
    </>
  );

  // A catalog or listing response may discover a changed account before /me.
  // An ordinary 403 on the personal catalog still permits an independent inbox.
  if (listingBlock?.kind === 'auth' || (query.error instanceof ApiError && query.error.status === 401)) return content;
  return (
    <ServiceRequestsSection direction="sent" onContinue={request => { void openInstructions(request); }} continuing={verifying}
      onSentRequests={observeSentRequests}
      onReviewStart={() => {
        // A late listing would refresh the inbox and dismiss the employee's decision dialog.
        if (instructionsTarget && (verifying || listing.isFetching)) closeInstructions();
      }}
      onWithdrawalSubmitted={request => {
        // Retry can replace the listing or unmount the queue before the write returns.
        // The same shortcut still needs a receipt before it can show the history.
        setShortcut(current => current?.request.id === request.id
          ? { request: current.observed ?? current.request, localWithdrawal: true } : current);
      }}
      onWithdrawalSucceeded={request => {
        // The queue has recorded the write. An exact, freshly read withdrawn row
        // must still confirm the transition before the shortcut can be released.
        const expected = shortcut?.observed ?? instructionsTarget;
        if (mountedRef.current && latestListingVisit.current === listingVisit && instructionsActive.current && expected
          && request.id === expected.id && request.version === expected.version
          && request.status === expected.status && request.confirmation === expected.confirmation
          && sameRequestDetails(request, expected)) {
          // The publication may have changed while the decision was in flight.
          startListingVisit();
          void refreshCatalog();
        }
      }}
      onRequestsRefreshed={() => {
        if (instructionsFailed && !catalogBlocked && selected === null) clearInstructions();
        // A fast account check can be batched away. Recheck the selected
        // service explicitly, even when the previous response had no profile.
        if (sharedEntry && latestListingVisit.current === listingVisit) startListingVisit();
      }}>
      {content}
    </ServiceRequestsSection>
  );
}

function CatalogGroup({ label, entries, selectedKey, selectedRowRef, onSelect }: {
  label: string;
  entries: CatalogEntry[];
  selectedKey?: string;
  selectedRowRef: Ref<HTMLButtonElement>;
  onSelect: (entry: CatalogEntry) => void;
}) {
  if (!entries.length) return null;

  return (
    <section aria-label={label} className="min-w-0 space-y-1.5">
      <h3 className="text-xs font-semibold text-muted-foreground">{label}</h3>
      <ul className="divide-y divide-border overflow-hidden rounded-xl border border-border bg-card">
        {entries.map((entry) => (
          <CatalogServiceRow key={entry.key} entry={entry} selected={selectedKey === entry.key}
            buttonRef={selectedKey === entry.key ? selectedRowRef : undefined} onSelect={() => onSelect(entry)} />
        ))}
      </ul>
    </section>
  );
}

function CatalogResultCount({ count, filtered }: { count: number; filtered: boolean }) {
  const locale = useLocale();
  const t = catalogMessages[locale];
  const forms = filtered
    ? { one: t.foundOne, few: t.foundFew, many: t.foundMany, other: t.foundOther }
    : { one: t.totalOne, few: t.totalFew, many: t.totalMany, other: t.totalOther };
  const plural = new Intl.PluralRules(locale).select(count);
  const template = plural === 'one' || plural === 'few' || plural === 'many' ? forms[plural] : forms.other;

  return (
    <p role="status" className="text-xs text-muted-foreground">
      {formatMessage(template, { count: new Intl.NumberFormat(locale).format(count) })}
    </p>
  );
}

function CatalogEmpty({ filtered }: { filtered: boolean }) {
  const t = useMessages(catalogMessages);

  return (
    <div className="space-y-2 rounded-xl border border-dashed border-border bg-muted/25 p-5 text-sm">
      <LibraryBig className="size-5 text-muted-foreground" aria-hidden="true" />
      <p className="font-medium">{filtered ? t.noMatches : t.empty}</p>
      <p className="text-muted-foreground">{filtered ? t.changeSearch : t.emptyDescription}</p>
    </div>
  );
}

function SharedCatalogSignIn() {
  const t = useMessages(catalogMessages);

  return (
    <div className="space-y-3 rounded-xl border border-border bg-card p-4 text-sm">
      <h3 className="font-medium">{t.shared}</h3>
      <p className="text-muted-foreground">{t.sharedSignInHint}</p>
      <Button asChild variant="outline" className="min-h-10">
        <a href={`/signin/korat?returnUrl=${RETURN_URL}`}>{t.continueSso}</a>
      </Button>
    </div>
  );
}
