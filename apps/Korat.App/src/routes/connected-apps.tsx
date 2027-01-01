import { useCallback, useId, useMemo, useRef, useState, useSyncExternalStore } from 'react';
import { onlineManager, useQueryClient } from '@tanstack/react-query';
import { createFileRoute } from '@tanstack/react-router';
import { Plug, Search, X } from 'lucide-react';
import { formatMessage, useMessages } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { Button } from '@/components/ui/button';
import { Skeleton } from '@/components/ui/skeleton';
import { EmptyState } from '@/components/domain/EmptyState';
import { ErrorState } from '@/components/domain/ErrorState';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { AccessSection } from '@/components/domain/AccessNav';
import { useOAuthConsents } from '@/hooks/useOAuthConsents';
import { useRevokeOAuthConsent } from '@/hooks/useRevokeOAuthConsent';
import { queryKeys } from '@/lib/queryKeys';
import { formatTimestamp } from '@/lib/time';
import type { OAuthConsentDto } from '@/types/api';

export const Route = createFileRoute('/connected-apps')({
  component: ConnectedAppsPage,
});

/** Exported for test harness — allows mounting in a minimal router. */
export { ConnectedAppsPage };

type Messages = typeof accessMessages.en;
const isOnline = () => onlineManager.isOnline();
const consentListKey = queryKeys.oauthConsents.list();

type ConsentRow = OAuthConsentDto & { reference?: string | null };

function hasSelection(rows: ConsentRow[], target: ConsentRow) {
  return target.reference !== null && rows.some(c =>
    c.id === target.id &&
    c.reference === target.reference &&
    c.clientId === target.clientId &&
    c.clientDisplayName === target.clientDisplayName &&
    c.spaceId === target.spaceId &&
    c.spaceName === target.spaceName &&
    c.createdAt === target.createdAt,
  );
}

function consentDisplay(consent: OAuthConsentDto, t: Messages) {
  const app = consent.clientDisplayName?.trim() ? consent.clientDisplayName : consent.clientId || null;
  const space = consent.spaceName?.trim() ? consent.spaceName : consent.spaceId || null;
  return {
    app: app ?? t.unnamedApp,
    appId: consent.clientId === app ? null : consent.clientId,
    space: space ?? t.unnamedSpace,
    spaceId: consent.spaceId === space ? null : consent.spaceId,
  };
}

function visibleText(text: string | null) {
  // Copied labels can contain optional breaks and invisible word separators.
  // Compare their display text without changing the original consent or its identifiers.
  return (text ?? '').replace(/[\u00ad\u200b\u2060\ufeff]/g, '').normalize()
    .replace(/[\t\n\r ]+/g, ' ').trim();
}

function searchText(text: string | null) {
  // Drop copied direction controls before normalizing accents, only for search.
  // Joiners can change a word or emoji, so keep them.
  const label = visibleText((text ?? '').replace(/\p{Bidi_Control}/gu, ''));
  // Handle both forms of Greek sigma and both capitalizations of German sharp S.
  return label.toLowerCase().toUpperCase().normalize();
}

// Only add a short reference when the visible app, Space and time are identical.
// A null reference means even that suffix is ambiguous. Writes always use the full ID.
function consentRows(consents: OAuthConsentDto[], t: Messages): ConsentRow[] {
  const groups = new Map<string, Map<string, number>>();
  const entries = consents.map(consent => {
    const { app, appId, space, spaceId } = consentDisplay(consent, t);
    const summary = JSON.stringify([app, appId, space, spaceId, formatTimestamp(consent.createdAt)].map(visibleText));
    const group = groups.get(summary) ?? new Map<string, number>();
    groups.set(summary, group);
    const suffix = consent.id.length > 8 ? consent.id.slice(-8) : '';
    group.set(suffix, (group.get(suffix) ?? 0) + 1);
    return { consent, group, suffix };
  });
  return entries.map(({ consent, group, suffix }) => {
    if (group.get(suffix) !== 1) return { ...consent, reference: null };
    if (group.size === 1) return consent;
    return { ...consent, reference: suffix ? '…' + suffix : null };
  });
}

function ConsentDetails({ consent, t, dateId, compact = false }: {
  consent: ConsentRow;
  t: Messages;
  dateId?: string;
  compact?: boolean;
}) {
  const { app, appId, space, spaceId } = consentDisplay(consent, t);
  return (
    <span className={compact
      ? 'grid min-w-0 gap-2 rounded-sm bg-muted/50 p-3'
      : 'grid min-w-0 gap-3 lg:grid-cols-[minmax(0,1fr)_minmax(0,1fr)_minmax(0,0.8fr)]'}
    >
      <span className="grid min-w-0 content-start gap-0.5">
        <span className="eyebrow text-muted-foreground">{t.client}</span>
        <bdi className="font-medium text-foreground wrap-anywhere">{app}</bdi>
        {appId && <bdi className="font-mono text-xs text-muted-foreground wrap-anywhere">{appId}</bdi>}
      </span>
      <span className="grid min-w-0 content-start gap-0.5">
        <span className="eyebrow text-muted-foreground">{t.space}</span>
        <bdi className="font-medium text-foreground wrap-anywhere">{space}</bdi>
        {spaceId && <bdi className="font-mono text-xs text-muted-foreground wrap-anywhere">{spaceId}</bdi>}
      </span>
      <span id={dateId} className="grid min-w-0 content-start gap-0.5">
        <span className="eyebrow text-muted-foreground">{t.consentCreated}</span>
        <time dateTime={consent.createdAt || undefined} className="text-foreground wrap-anywhere">
          {formatTimestamp(consent.createdAt)}
        </time>
        {consent.reference && <>
          <span className="eyebrow mt-1 text-muted-foreground">{t.consentReference}</span>
          <bdi className="font-mono text-xs wrap-anywhere">{consent.reference}</bdi>
        </>}
      </span>
    </span>
  );
}

function ConnectedAppsPage() {
  const t = useMessages(accessMessages);
  const consents = useOAuthConsents();
  const queryClient = useQueryClient();
  const revoke = useRevokeOAuthConsent();
  const [target, setTarget] = useState<ConsentRow | null>(null);
  const [search, setSearch] = useState('');
  const searchInput = useRef<HTMLInputElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const reconnectHelp = useRef<HTMLElement>(null);
  const datePrefix = useId();
  const subscribeOnline = useCallback((notify: () => void) => onlineManager.subscribe((online) => {
    if (!online) setTarget(null);
    notify();
  }), []);
  const online = useSyncExternalStore(subscribeOnline, isOnline);
  const offline = !online || consents.isPaused;
  const rows = useMemo(() => consentRows(consents.data ?? [], t), [consents.data, t]);

  // Search changes only the visible rows. Review depends on the original consent and its reference.
  if (target && (offline || consents.isError || !hasSelection(rows, target))) {
    setTarget(null);
  }

  if (offline || consents.isError) {
    return (
      <AccessSection>
        <ErrorState message={offline ? t.offline : t.loadApps} onRetry={() => void consents.refetch()} />
      </AccessSection>
    );
  }

  if (consents.isPending) {
    return (
      <AccessSection>
        <div role="status" aria-busy="true" aria-label={t.apps}>
          <Skeleton className="h-28 w-full rounded-sm" />
        </div>
      </AccessSection>
    );
  }

  if (rows.length === 0) {
    return (
      <AccessSection>
        <EmptyState icon={Plug} title={t.noApps} hint={t.noAppsHint} />
      </AccessSection>
    );
  }

  const terms = searchText(search).split(/\s+/).filter(Boolean);
  const matchedRows = terms.length === 0 ? rows : rows.filter(consent => {
    const { app, appId, space, spaceId } = consentDisplay(consent, t);
    const fields = [app, appId, space, spaceId].map(searchText);
    return terms.every(term => fields.some(field => field.includes(term)));
  });

  function confirmRevoke() {
    if (!target || revoke.isPending) return;
    const current = queryClient.getQueryState<OAuthConsentDto[]>(consentListKey);
    if (!isOnline() || current?.status !== 'success' || !hasSelection(consentRows(current.data ?? [], t), target)) {
      setTarget(null);
      return;
    }
    if (current.fetchStatus !== 'idle') return;

    setTarget(null);
    revoke.mutate({ consentId: target.id, clientName: consentDisplay(target, t).app });
  }

  return (
    <AccessSection>
      <section className="min-w-0 rounded-sm border border-border bg-muted/40 px-4 py-3 text-sm wrap-anywhere">
        <p className="text-muted-foreground">{t.savedConsents}</p>
        <details className="mt-1">
          <summary ref={reconnectHelp} className="cursor-pointer py-1 font-semibold text-foreground">{t.reconnectTitle}</summary>
          <p className="mt-1 text-foreground">{t.reconnectHint}</p>
          <p className="mt-1 text-muted-foreground">{t.consentDateHint}</p>
        </details>
      </section>

      <div className="min-w-0 space-y-2">
        <div className="relative">
          <Search aria-hidden="true" className="pointer-events-none absolute top-1/2 left-3.5 size-4 -translate-y-1/2 text-muted-foreground" />
          <input
            type="search"
            ref={searchInput}
            aria-label={t.searchApps}
            placeholder={t.appSearchPlaceholder}
            value={search}
            onChange={(event) => setSearch(event.target.value)}
            autoComplete="off"
            spellCheck={false}
            className="h-11 w-full rounded-sm border border-input bg-card pr-12 pl-10 text-base outline-none placeholder:text-sm placeholder-shown:pr-3 focus-visible:ring-2 focus-visible:ring-ring sm:text-sm [&::-webkit-search-cancel-button]:appearance-none"
          />
          {search && (
            <Button
              variant="ghost"
              size="icon"
              type="button"
              aria-label={t.clearAppSearch}
              className="absolute top-1/2 right-0 min-h-11 min-w-11 -translate-y-1/2"
              onClick={() => {
                setSearch('');
                searchInput.current?.focus();
              }}
            >
              <X aria-hidden="true" />
            </Button>
          )}
        </div>
        <p role="status" className="text-sm text-muted-foreground">
          {formatMessage(t.appSearchResults, { count: matchedRows.length, total: rows.length })}
        </p>
      </div>

      {matchedRows.length === 0 ? (
        <EmptyState icon={Search} title={t.noAppMatches} hint={t.noAppMatchesHint} />
      ) : (
        <ul role="list" aria-label={t.apps} className="min-w-0 divide-y divide-border rounded-sm border border-border bg-card text-sm">
          {matchedRows.map((consent, index) => {
            const { app, appId, space, spaceId } = consentDisplay(consent, t);
            const dateId = datePrefix + '-' + index;
            const ambiguous = consent.reference === null;
            const revoking = revoke.isPending && revoke.variables?.consentId === consent.id;
            return (
              <li key={consent.id} className="grid min-w-0 items-start gap-3 px-4 py-3 sm:grid-cols-[minmax(0,1fr)_auto]">
                <ConsentDetails consent={consent} t={t} dateId={dateId} />
                <div className="grid min-w-0 gap-1 sm:justify-items-end">
                  <Button
                    variant="outline"
                    size="sm"
                    className="min-h-11 h-auto w-full whitespace-normal border-destructive/25 text-destructive hover:text-destructive sm:w-auto"
                    aria-label={formatMessage(t.revokeAppAction, {
                      app: appId ? `${app} (${appId})` : app,
                      space: spaceId ? `${space} (${spaceId})` : space,
                    })}
                    aria-describedby={dateId}
                    disabled={revoke.isPending || ambiguous}
                    onClick={(event) => {
                      trigger.current = event.currentTarget;
                      setTarget({ ...consent });
                      void consents.refetch({ cancelRefetch: false });
                    }}
                  >
                    {revoking ? '…' : t.revoke}
                  </Button>
                  {ambiguous && <p className="max-w-40 text-xs text-muted-foreground">{t.ambiguousConsent}</p>}
                </div>
              </li>
            );
          })}
        </ul>
      )}

      <ConfirmDialog
        open={target !== null}
        onOpenChange={(open) => { if (!open) setTarget(null); }}
        title={t.revokeApp}
        description={target && (
          <span className="grid min-w-0 gap-3">
            <ConsentDetails consent={target} t={t} compact />
            <span>{t.revokeAppHint}</span>
          </span>
        )}
        confirmLabel={t.revokeAccess}
        destructive
        focusTitleOnOpen
        isPending={consents.isFetching || revoke.isPending}
        onCloseAutoFocus={(event) => {
          const button = trigger.current;
          const next = button?.isConnected && !button.disabled ? button : reconnectHelp.current;
          if (next?.isConnected) {
            event.preventDefault();
            next.focus();
          }
        }}
        onConfirm={confirmRevoke}
      />
    </AccessSection>
  );
}
