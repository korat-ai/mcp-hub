/**
 * /account — AccountLayout (tab nav + Outlet) and the child section routes.
 *
 * File-based TanStack Router layout route. Child routes (account.profile.tsx,
 * account.security.tsx, account.cli.tsx) nest inside this layout via the
 * TanStack Router parent/child mechanism (dot-notation filenames).
 *
 * AuthGate is already mounted in __root.tsx; the /account/* subtree is
 * automatically protected because AuthGate wraps the entire Outlet.
 */
import { Fragment, useEffect, type ReactNode } from 'react';
import type { MeDto } from '@/types/api';
import { createFileRoute, Outlet, Link, redirect, useRouterState } from '@tanstack/react-router';
import { AccountReadPaused } from '@/account/AccountReadPaused';
import { useMe } from '@/account/hooks';
import { ProfileSection } from '@/account/ProfileSection';
import { SecuritySection } from '@/account/SecuritySection';
import { CliTokensSection } from '@/account/CliTokensSection';
import { isTemporarySharingReadError, OrganizationSharingContext, useOrganizationSharing } from '@/account/organizationSharing';
import { useMessages } from '@/i18n';
import { accountNavMessages } from '@/i18n/accountNav';
import { sharingMessages } from '@/i18n/sharing';
import { ApiError } from '@/lib/api';
import { toastReceipt } from '@/lib/toast';

const LINK_ERROR_CODES = ['provider_in_use', 'link_session', 'link_unverified'] as const;

/**
 * Surfaces the `?error=link_*` / `provider_in_use` codes the connect-provider flow
 * redirects back with, then strips the param so a refresh doesn't re-fire the toast.
 */
function useLinkErrorToast(): void {
  const t = useMessages(accountNavMessages);
  useEffect(() => {
    const params = new URLSearchParams(window.location.search);
    const error = params.get('error');
    const code = LINK_ERROR_CODES.find((key) => key === error);
    if (code) {
      toastReceipt('bad', t.connectProvider, t[code]);
      params.delete('error');
      const qs = params.toString();
      window.history.replaceState({}, '', window.location.pathname + (qs ? `?${qs}` : ''));
    }
  }, [t]);
}

// ---------------------------------------------------------------------------
// Route definition
// ---------------------------------------------------------------------------

export const Route = createFileRoute('/account')({
  // The layout alone is only a row of tabs.
  beforeLoad: ({ location }) => {
    if (/\/account\/?$/.test(location.pathname)) throw redirect({ to: '/account/profile', replace: true });
  },
  component: AccountLayout,
});

// ---------------------------------------------------------------------------
// Tab navigation items
// ---------------------------------------------------------------------------

const TAB_ITEMS = [
  { to: '/account/profile', key: 'profile' },
  { to: '/account/security', key: 'security' },
  { to: '/account/cli', key: 'cliTokens' },
] as const;

// ---------------------------------------------------------------------------
// AccountLayout component — exported for tests
// ---------------------------------------------------------------------------

export function AccountLayout() {
  const t = useMessages(accountNavMessages);
  const sharingText = useMessages(sharingMessages);
  const me = useMe();
  const sharing = useOrganizationSharing(me.isSuccess ? me.data.userId : undefined);
  const pathname = useRouterState({ select: (s) => s.location.pathname });
  const sharingData = sharing.isSuccess && sharing.isFetchedAfterMount ? sharing.data : undefined;
  // A temporary read failure hides the verified overview while its action result stays mounted.
  const retainSharingState = me.isSuccess && sharing.isFetchedAfterMount && isTemporarySharingReadError(sharing.error);
  const sharingError = me.error ?? sharing.error;
  const sharingFetchStatus = me.isPaused || sharing.isPaused ? 'paused'
    : me.isFetching || sharing.isFetching ? 'fetching' : 'idle';
  const refreshSharing = (options = { cancelRefetch: false }) => {
    if (me.isError || me.isPaused) return me.refetch({ cancelRefetch: false });
    return sharing.refetch(options);
  };
  const sharingNeedsSignIn = sharingError instanceof ApiError && sharingError.status === 403;
  const tabs = TAB_ITEMS.map(({ to, key }) => ({ to, label: t[key] }));
  const visibleTabs = sharingData || sharingNeedsSignIn
    ? [...tabs, { to: '/account/sharing', label: sharingText.title } as const]
    : tabs;

  return (
    <div className="space-y-6">
      {/* ── Header ────────────────────────────────────────────────── */}
      <div className="space-y-1">
        <h1 className="text-2xl font-bold tracking-tight">{t.account}</h1>
        {me.isPending && (
          <div className="h-4 w-40 rounded bg-muted animate-pulse" aria-hidden="true" />
        )}
        {me.isError && (
          <p className="text-xs text-destructive" role="alert">
            {t.layoutLoadFailed}
          </p>
        )}
        {me.isSuccess && me.fetchStatus === 'idle' && (
          <p className="text-muted-foreground text-sm">
            {me.data.displayName ?? me.data.primaryEmail}
          </p>
        )}
      </div>

      {/* ── Section tab navigation ────────────────────────────────── */}
      <nav
        aria-label={t.sections}
        className="flex flex-wrap gap-1 border-b border-border/40"
      >
        {visibleTabs.map(({ to, label }) => {
          const isCurrentPage = pathname === to;
          const isActive = isCurrentPage || pathname.startsWith(to + '/')
            || (to === '/account/sharing' && pathname === '/account/services');
          return (
            <Link
              key={to}
              to={to}
              className={[
                'px-2.5 py-2 text-sm font-medium rounded-t transition-colors sm:px-4',
                isActive
                  ? 'border-b-2 border-primary text-foreground'
                  : 'text-muted-foreground hover:text-foreground',
              ].join(' ')}
              aria-current={isCurrentPage ? 'page' : isActive ? 'location' : undefined}
            >
              {label}
            </Link>
          );
        })}
      </nav>

      {/* ── Section content ───────────────────────────────────────── */}
      <OrganizationSharingContext.Provider value={{
        data: sharingData ?? (retainSharingState ? sharing.data : undefined),
        error: sharingError, fetchStatus: sharingFetchStatus, refresh: refreshSharing,
      }}>
        <Outlet />
      </OrganizationSharingContext.Provider>
    </div>
  );
}

// ---------------------------------------------------------------------------
// Exported section component shims — used by child routes AND by tests that
// want to mount a section in isolation with pre-seeded useMe data.
// ---------------------------------------------------------------------------

function VerifiedAccount({ children }: {
  children: (account: MeDto, checkingAccount: boolean) => ReactNode;
}) {
  const t = useMessages(accountNavMessages);
  const me = useMe();
  const loading = <div className="text-sm text-muted-foreground py-4">{t.loading}</div>;

  if (me.isPaused) return <AccountReadPaused onRetry={() => me.refetch({ cancelRefetch: false })} />;
  if (me.isPending) return loading;
  if (me.isError || !me.data) {
    return <div className="text-sm text-destructive py-4" role="alert">{t.detailsLoadFailed}</div>;
  }

  return (
    <Fragment key={me.data.userId}>
      {me.isFetching && loading}
      <div hidden={me.isFetching}>{children(me.data, me.isFetching)}</div>
    </Fragment>
  );
}

export function AccountProfileRoute() {
  useLinkErrorToast();
  return <VerifiedAccount>{(me) => <ProfileSection me={me} />}</VerifiedAccount>;
}

export function AccountSecurityRoute() {
  return (
    <VerifiedAccount>
      {(me, checkingAccount) => <SecuritySection me={me} checkingAccount={checkingAccount} />}
    </VerifiedAccount>
  );
}

export function AccountCliRoute() {
  return (
    <VerifiedAccount>
      {(me, checkingAccount) => !checkingAccount && <CliTokensSection accountId={me.userId} />}
    </VerifiedAccount>
  );
}
