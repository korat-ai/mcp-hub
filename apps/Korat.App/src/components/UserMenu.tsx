import { useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
/**
 * UserMenu — top-nav Account link + sign-out action.
 *
 * Placed in the header's headerActions slot (see __root.tsx). Reuses the
 * existing Button component and useSignOut hook from the account hooks module.
 * No new HTTP calls — sign-out goes entirely through useSignOut.
 */
import { Link } from '@tanstack/react-router';
import { UserCircle, LogOut } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { useMe, useSignOut } from '@/account/hooks';

export function MobileAccountLink() {
  const t = useMessages(shell);
  const me = useMe();
  if (!me.isSuccess) return null;

  return (
    <Button variant="ghost" size="icon" asChild>
      <Link to="/account/profile" aria-label={t.account}>
        <UserCircle className="size-5" aria-hidden="true" />
      </Link>
    </Button>
  );
}

export function UserMenu() {
  const t = useMessages(shell);
  const signOut = useSignOut();

  return (
    <div className="flex items-center gap-1">
      {/* Account link — navigates to the account profile section */}
      <Button variant="ghost" size="sm" asChild>
        <Link to="/account/profile" aria-label={t.account}>
          <UserCircle className="size-4" aria-hidden="true" />
          <span className="hidden min-[1080px]:inline">{t.account}</span>
        </Link>
      </Button>

      {/* Sign-out action — calls POST /api/auth/signout via useSignOut */}
      <Button
        variant="ghost"
        size="sm"
        aria-label={t.signOut}
        disabled={signOut.isPending}
        onClick={() => signOut.mutate()}
      >
        <LogOut className="size-4" aria-hidden="true" />
        <span className="hidden min-[1080px]:inline">{t.signOut}</span>
      </Button>
    </div>
  );
}
