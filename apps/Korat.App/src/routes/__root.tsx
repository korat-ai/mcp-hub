import { createRootRoute, Link, Outlet, useRouterState } from '@tanstack/react-router';
import { SearchX } from 'lucide-react';
import { EmptyState } from '@/components/domain/EmptyState';
import { Button } from '@/components/ui/button';
import { useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import { AppShell } from '@/components/layout/AppShell';
import { ErrorBoundary } from '@/components/layout/ErrorBoundary';
import { AuthGate } from '@/components/layout/AuthGate';
import { HubBrand } from '@/components/layout/HubBrand';
import { LanguagePicker } from '@/components/layout/LanguagePicker';
import { ThemeToggle } from '@/components/layout/ThemeToggle';
import { SyncIndicator, SyncDot } from '@/components/layout/SyncIndicator';
import { AuthBanner } from '@/components/layout/AuthBanner';
import { MobileAccountLink, UserMenu } from '@/components/UserMenu';
import '@/styles/signin.css';

export const Route = createRootRoute({
  component: RootLayout,
  notFoundComponent: NotFoundPage,
});

export function NotFoundPage() {
  const t = useMessages(shell);
  return (
    <div className="text-center">
      <EmptyState icon={SearchX} title={t.notFound} hint={t.notFoundHint} />
      <Button variant="outline" asChild><Link to="/">{t.toOverview}</Link></Button>
    </div>
  );
}

/** Public routes have their own masthead. No workspace data is needed to sign in. */
export function RootLayout() {
  // Use committed matches just like Outlet. During a redirect the URL can
  // change before the previous page unmounts.
  const isSignIn = useRouterState({
    select: (s) => s.matches.some(m => m.routeId === '/signin' || m.routeId.startsWith('/signin/')),
  });

  if (isSignIn) {
    return (
      <ErrorBoundary>
        <div className="signin-layout">
          <header className="signin-masthead">
            <div>
              <HubBrand />
              <LanguagePicker />
              <ThemeToggle />
            </div>
          </header>
          <main className="signin-main"><Outlet /></main>
        </div>
      </ErrorBoundary>
    );
  }

  return (
    <ErrorBoundary>
      <AuthGate>
        <AppShell
          headerActions={<><SyncIndicator /><ThemeToggle /><UserMenu /></>}
          mobileHeaderActions={<><SyncDot /><ThemeToggle /><MobileAccountLink /></>}
          banner={<AuthBanner />}
        >
          <Outlet />
        </AppShell>
      </AuthGate>
    </ErrorBoundary>
  );
}
