import type { ReactNode } from 'react';
import { useEffect } from 'react';
import { useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import { accessMessages } from '@/i18n/access';
import { Button } from '@/components/ui/button';
import { useQuery } from '@tanstack/react-query';
import { useNavigate, useRouter, useRouterState } from '@tanstack/react-router';
import { ApiError } from '@/lib/api';
import { spaceQueryOptions } from '@/lib/queries/space';

const PRIVATE_RETURN_PARAMS = new Set([
  'token', 'code', 'invite', 'state', 'access_token', 'refresh_token', 'id_token',
  'client_secret', 'code_verifier', 'returnurl',
]);

function signInReturnUrl(pathname: string, searchStr: string): string {
  if (!pathname.startsWith('/app/')) return '/app/';

  const search = new URLSearchParams(searchStr);
  for (const name of new Set(search.keys())) {
    if (PRIVATE_RETURN_PARAMS.has(name.toLowerCase())) search.delete(name);
  }
  const query = search.toString();
  return query ? `${pathname}?${query}` : pathname;
}

/**
 * Owns the canonical /api/space polling query and redirects to /signin on 401.
 * Other shell components (AuthBanner, SyncIndicator) read from this cache
 * passively.
 *
 * Note: useSpace() reads the same query key via shared spaceQueryOptions()
 * — tanstack-query de-duplicates concurrent observers.
 */
export function AuthGate({ children }: { children: ReactNode }) {
  const { data, error, isLoading, isPaused, refetch } = useQuery(spaceQueryOptions());
  const access = useMessages(accessMessages);
  const text = useMessages(shell);
  const navigate = useNavigate();
  const router = useRouter();
  const location = useRouterState({ select: (s) => s.location });

  const is401 = error instanceof ApiError && error.status === 401;
  const atSignIn =
    location.pathname === '/signin' || location.pathname.startsWith('/signin/');

  useEffect(() => {
    if (is401 && !atSignIn) {
      // History retains the browser path with the basepath. Router state strips
      // it for route matching, and sign-in returns only to the public app path.
      void navigate({
        to: '/signin',
        search: { returnUrl: signInReturnUrl(router.history.location.pathname, location.searchStr) },
        replace: true,
      });
    }
  }, [is401, atSignIn, navigate, router, location.pathname, location.searchStr]);

  // Avoid mounting the workspace and starting all of its queries during the
  // initial identity check. Paused/offline queries still show the retry UI.
  if (isLoading || is401) {
    return <main className="signin-main" role="status">{text.loading}</main>;
  }
  // With no prior data, mounting another space observer would restart a
  // failed read and unmount the workspace again. Keep retry in this view.
  if (error && data === undefined && !isPaused) {
    return (
      <main className="signin-main">
        <div className="signin-result space-y-5" role="alert">
          <h1>{access.loadSpace}</h1>
          <Button type="button" onClick={() => void refetch()}>{access.retry}</Button>
        </div>
      </main>
    );
  }
  return <>{children}</>;
}
