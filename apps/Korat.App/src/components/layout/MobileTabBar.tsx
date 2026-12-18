import { formatMessage, useLocale, useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
/**
 * MobileTabBar — fixed bottom tab bar, visible only at <720px.
 *
 * Overview, catalog and the relay management sections.
 * Overview carries an amber count badge when there are pending access requests.
 */
import { LayoutGrid, LibraryBig, Cpu, Server, Shield, Activity } from 'lucide-react';
import { Link, useRouterState } from '@tanstack/react-router';
import { cn } from '@/lib/utils';
import { useSpace } from '@/hooks/useSpace';
import { Badge } from '@/components/ui/badge';
import { accessNavigationCurrent } from './navigationCurrent';

const TAB_ITEMS = [
  { to: '/',         label: 'overview', icon: LayoutGrid },
  { to: '/catalog',  label: 'catalog',  icon: LibraryBig },
  { to: '/servers',  label: 'shortServers',  icon: Server },
  { to: '/grants',   label: 'access',   icon: Shield },
  { to: '/sessions', label: 'activity', icon: Activity },
  { to: '/nodes',    label: 'runtimes', icon: Cpu },
] as const;

function PendingBadge() {
  const t = useMessages(shell);
  const locale = useLocale();
  const { data } = useSpace();
  const count = data?.pendingAccessRequests?.length ?? 0;
  if (count === 0) return null;
  return (
    <Badge
      className="absolute -top-1 -right-1 h-4 min-w-4 px-1 text-[10px] font-bold leading-none"
      aria-label={formatMessage(t.requests, { number: count.toLocaleString(locale) })}
    >
      {count.toLocaleString(locale)}
    </Badge>
  );
}

export function MobileTabBar() {
  const t = useMessages(shell);
  const pathname = useRouterState({ select: (s) => s.location.pathname });

  return (
    <nav
      aria-label={t.mobileNav}
      // Visible only below 720px. Matches the spec breakpoint exactly.
      className="fixed bottom-0 inset-x-0 z-50 min-[720px]:hidden bg-card border-t border-border/40"
    >
      <div className="flex items-stretch h-16 pb-[env(safe-area-inset-bottom)]">
        {TAB_ITEMS.map(({ to, label, icon: Icon }) => {
          const current = to === '/grants'
            ? accessNavigationCurrent(pathname)
            : pathname === to || (to !== '/' && pathname.startsWith(`${to}/`))
              ? 'page'
              : undefined;
          return (
            <Link
              key={to}
              to={to}
              className={cn(
                'relative flex min-w-0 flex-1 flex-col items-center justify-center gap-0.5 text-[9px] min-[380px]:text-[10px] font-medium transition-colors no-underline hover:no-underline',
                current ? 'text-primary' : 'text-muted-foreground hover:text-foreground',
              )}
              aria-current={current}
              activeOptions={to === '/grants' ? { exact: true } : undefined}
            >
              <span className="relative">
                <Icon className="size-5" aria-hidden="true" />
                {to === '/' && <PendingBadge />}
              </span>
              <span className="max-w-full text-center leading-tight wrap-anywhere">{t[label]}</span>
            </Link>
          );
        })}
      </div>
    </nav>
  );
}
