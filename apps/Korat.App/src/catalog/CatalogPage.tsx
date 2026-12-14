import { useEffect, useRef, useState } from 'react';
import { LibraryBig, RefreshCw, Search, X } from 'lucide-react';
import { useMe } from '@/account/hooks';
import { normalizeAccountId } from '@/account/organizationSharing';
import { Button } from '@/components/ui/button';
import { Skeleton } from '@/components/ui/skeleton';
import { formatMessage, useLocale, useMessages } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { ApiError } from '@/lib/api';
import { cn } from '@/lib/utils';
import { catalogEntries, useCatalog } from './catalog';
import type { CatalogEntry } from './catalog';
import { CatalogInspector, CatalogInspectorPlaceholder, CatalogServiceRow, CatalogSetupDialog } from './CatalogInspector';

const RETURN_URL = encodeURIComponent('/app/catalog');
const DESKTOP_CATALOG = '(min-width: 1024px)';
const COLUMN_LAYOUT = 'grid items-start gap-5 min-[1024px]:grid-cols-[minmax(0,7fr)_minmax(0,5fr)]';

export function CatalogPage() {
  const me = useMe();
  const accountId = me.isSuccess && typeof me.data?.userId === 'string' ? normalizeAccountId(me.data.userId) : undefined;

  return (
    <section aria-labelledby="catalog-heading" className="min-w-0 space-y-5">
      {accountId ? (
        <CatalogForAccount key={accountId} accountId={accountId} checkingAccount={me.isFetching}
          accountPaused={me.isPaused} onRefreshAccount={() => void me.refetch()} />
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
        <h2 id="catalog-heading" className="text-3xl font-semibold tracking-tight sm:text-4xl">{t.heading}</h2>
        <p className="text-sm text-muted-foreground">{t.intro}</p>
      </div>
      <Button type="button" variant="outline" className="min-h-10" disabled={refreshing} onClick={onRefresh}>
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

function CatalogLoadError({ error }: { error: unknown }) {
  const t = useMessages(catalogMessages);
  const status = error instanceof ApiError ? error.status : undefined;
  return (
    <div className="space-y-3 rounded-xl border border-border bg-card p-4">
      <p role="alert" className="text-sm text-foreground">
        {status === 401 || status === 403
          ? t.authRequired
          : t.loadFailed}
      </p>
      {(status === 401 || status === 403) && (
        <Button asChild variant="outline" className="min-h-10">
          <a href={`/app/signin?returnUrl=${RETURN_URL}`}>{t.signIn}</a>
        </Button>
      )}
    </div>
  );
}

function focusNextFrame(ref: { current: HTMLElement | null }) {
  window.requestAnimationFrame(() => ref.current?.focus());
}

function CatalogForAccount({ accountId, checkingAccount, accountPaused, onRefreshAccount }: {
  accountId: string;
  checkingAccount: boolean;
  accountPaused: boolean;
  onRefreshAccount: () => void;
}) {
  const locale = useLocale();
  const t = catalogMessages[locale];
  const query = useCatalog(accountId);
  const [search, setSearch] = useState('');
  const [selected, setSelected] = useState<string>();
  const [mobileOpen, setMobileOpen] = useState(false);
  const [setup, setSetup] = useState<{ key: string; loadedAt: number }>();
  const searchRef = useRef<HTMLInputElement>(null);
  const headingRef = useRef<HTMLHeadingElement>(null);
  const rowRef = useRef<HTMLButtonElement>(null);
  const setupTriggerRef = useRef<HTMLButtonElement>(null);
  const offline = accountPaused || query.isPaused;
  const refreshing = query.isFetching || checkingAccount;
  const data = !offline && !refreshing && query.isSuccess && query.isFetchedAfterMount ? query.data : undefined;
  const entries = data ? catalogEntries(data) : [];
  const terms = search.normalize().toLocaleLowerCase(locale).trim().split(/\s+/).filter(Boolean);
  const matches = entries.filter(({ name, spaceName }) => {
    const text = `${name} ${spaceName}`.normalize().toLocaleLowerCase(locale);
    return terms.every((term) => text.includes(term));
  });
  const selectedEntry = selected === undefined ? matches[0] : matches.find(({ key }) => key === selected);
  const showingMobileDetail = mobileOpen && selectedEntry?.key === selected;
  const setupEntry = setup?.loadedAt === query.dataUpdatedAt
    ? entries.find((entry) => entry.key === setup.key && entry.kind === 'setup')
    : undefined;

  function selectEntry(entry: CatalogEntry, button: HTMLButtonElement) {
    setSelected(entry.key);
    setMobileOpen(true);
    rowRef.current = button;
    if (!window.matchMedia(DESKTOP_CATALOG).matches) focusNextFrame(headingRef);
  }

  function backToResults() {
    setMobileOpen(false);
    focusNextFrame(rowRef.current?.isConnected ? rowRef : searchRef);
  }

  useEffect(() => {
    if (!data || setupEntry) return;

    function onKey(event: KeyboardEvent) {
      if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
      const target = event.target;
      if (target instanceof HTMLElement && target.closest('[role="menu"], [role="dialog"]')) return;
      if (event.key === 'Escape') {
        if (target === searchRef.current) {
          setSearch('');
        } else if (showingMobileDetail && !window.matchMedia(DESKTOP_CATALOG).matches) {
          setMobileOpen(false);
          focusNextFrame(rowRef.current?.isConnected ? rowRef : searchRef);
        }
        return;
      }
      if (event.key !== '/' || (target instanceof HTMLElement
        && (target.isContentEditable || target.closest('input, textarea, select')))) return;

      event.preventDefault();
      if (!window.matchMedia(DESKTOP_CATALOG).matches) setMobileOpen(false);
      focusNextFrame(searchRef);
    }

    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [data, setupEntry, showingMobileDetail]);

  return (
    <>
      <CatalogHeader refreshing={refreshing && !offline} onRefresh={() => {
        setSetup(undefined);
        if (accountPaused) onRefreshAccount();
        void query.refetch();
      }} />
      {offline ? <CatalogOffline /> : refreshing || (!data && !query.error) ? <CatalogLoading refreshing={query.isFetchedAfterMount} /> : (
        query.error ? <CatalogLoadError error={query.error} /> : data && (
          <div className={COLUMN_LAYOUT}>
            <section aria-label={t.results} className={cn('min-w-0 space-y-4', showingMobileDetail && 'hidden min-[1024px]:block')}>
              <div className="relative">
                <Search aria-hidden="true" className="pointer-events-none absolute top-1/2 left-3.5 size-4 -translate-y-1/2 text-muted-foreground" />
                <input
                  type="search"
                  ref={searchRef}
                  aria-label={t.search}
                  placeholder={t.searchPlaceholder}
                  value={search}
                  onChange={(event) => setSearch(event.target.value)}
                  autoComplete="off"
                  spellCheck={false}
                  className="h-11 w-full rounded-lg border border-input bg-card pr-12 pl-10 text-base outline-none sm:text-sm focus-visible:ring-2 focus-visible:ring-ring [&::-webkit-search-cancel-button]:appearance-none"
                />
                {search ? (
                  <Button variant="ghost" size="icon" type="button" aria-label={t.clearSearch}
                    className="absolute top-1/2 right-1.5 -translate-y-1/2" onClick={() => {
                      setSearch('');
                      searchRef.current?.focus();
                    }}>
                    <X aria-hidden="true" />
                  </Button>
                ) : (
                  <kbd aria-hidden="true" className="pointer-events-none absolute top-1/2 right-3 hidden -translate-y-1/2 rounded border border-border px-1.5 font-mono text-xs text-muted-foreground min-[1024px]:inline-block">/</kbd>
                )}
              </div>
              <CatalogResultCount count={matches.length} filtered={terms.length > 0} />
              {entries.length === 0 || matches.length === 0 ? (
                <CatalogEmpty filtered={entries.length > 0} />
              ) : (
                <>
                  <CatalogGroup label={t.owned} entries={matches.filter(({ kind }) => kind !== 'listing')}
                    selectedKey={selectedEntry?.key} onSelect={selectEntry} />
                  <CatalogGroup label={t.shared} entries={matches.filter(({ kind }) => kind === 'listing')}
                    selectedKey={selectedEntry?.key} onSelect={selectEntry} />
                </>
              )}
              {data.shared.status === 'signIn' && <SharedCatalogSignIn />}
            </section>
            {selectedEntry ? (
              <CatalogInspector entry={selectedEntry} mobileOpen={showingMobileDetail}
                headingRef={headingRef} onBack={backToResults}
                onSetup={(button, entry) => {
                  setupTriggerRef.current = button;
                  setSetup({ key: entry.key, loadedAt: query.dataUpdatedAt });
                }} />
            ) : <CatalogInspectorPlaceholder />}
          </div>
        )
      )}
      {setupEntry?.kind === 'setup' && (
        <CatalogSetupDialog entry={setupEntry} onClose={() => setSetup(undefined)} onCloseAutoFocus={(event) => {
          event.preventDefault();
          if (setupTriggerRef.current?.isConnected) setupTriggerRef.current.focus();
        }} />
      )}
    </>
  );
}

function CatalogGroup({ label, entries, selectedKey, onSelect }: {
  label: string;
  entries: CatalogEntry[];
  selectedKey?: string;
  onSelect: (entry: CatalogEntry, button: HTMLButtonElement) => void;
}) {
  if (!entries.length) return null;

  return (
    <section aria-label={label} className="min-w-0 space-y-1.5">
      <h3 className="text-xs font-semibold text-muted-foreground">{label}</h3>
      <ul className="divide-y divide-border overflow-hidden rounded-xl border border-border bg-card">
        {entries.map((entry) => (
          <CatalogServiceRow key={entry.key} entry={entry} selected={selectedKey === entry.key}
            onSelect={(button) => onSelect(entry, button)} />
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
