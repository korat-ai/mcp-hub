import { useMessages } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import type { ReactNode } from 'react';
import { Link, useRouterState } from '@tanstack/react-router';
import { cn } from '@/lib/utils';
import { normalizeAccessPath } from '@/components/layout/navigationCurrent';
import '@/styles/access.css';

const ITEMS = [
  { to: '/grants', label: 'permissions' },
  { to: '/connected-apps', label: 'apps' },
] as const;

/** Shared navigation for the owner-facing access-control area. */
export function AccessSection({ children }: { children: ReactNode }) {
  const t = useMessages(accessMessages);
  const pathname = useRouterState({ select: (state) => normalizeAccessPath(state.location.pathname) });

  return (
    <div className="takt-access flex min-w-0 flex-col gap-4">
      <h1>{t.access}</h1>
      <nav aria-label={t.access} className="flex flex-wrap gap-1 border-b border-border/60">
        {ITEMS.map((item) => {
          const active = pathname === item.to;
          return (
            <Link
              key={item.to}
              to={item.to}
              activeOptions={{ exact: true }}
              aria-current={active ? 'page' : undefined}
              className={cn(
                'inline-flex items-center min-h-11 px-3 py-2 text-sm font-medium no-underline hover:no-underline border-b-2 -mb-px transition-colors',
                active
                  ? 'border-[var(--takt-focus)] bg-[var(--takt-soft)] text-foreground'
                  : 'border-transparent text-muted-foreground hover:text-foreground',
              )}
            >
              {t[item.label]}
            </Link>
          );
        })}
      </nav>
      {children}
    </div>
  );
}
