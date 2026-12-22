import { createContext, useContext, type ReactNode } from 'react';
import { useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import { Link } from '@tanstack/react-router';
import { UserCircle, LogOut } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { useMe, useSignOut } from '@/account/hooks';

type SignOutMutation = ReturnType<typeof useSignOut>;
const SignOutContext = createContext<SignOutMutation | null>(null);

/** Both responsive controls share one pending sign-out, including across a resize. */
export function SignOutProvider({ children }: { children: ReactNode }) {
  const signOut = useSignOut();
  return <SignOutContext.Provider value={signOut}>{children}</SignOutContext.Provider>;
}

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

export function SignOutButton({ compact = false }: { compact?: boolean }) {
  const t = useMessages(shell);
  const signOut = useContext(SignOutContext);
  if (!signOut) throw new Error('SignOutButton must be used inside SignOutProvider');

  return (
    <Button
      type="button"
      variant="ghost"
      size="sm"
      className={compact ? 'takt-sign-out' : undefined}
      aria-label={t.signOut}
      disabled={signOut.isPending}
      onClick={() => signOut.mutate()}
    >
      <LogOut className="size-4" aria-hidden="true" />
      <span className={compact ? undefined : 'hidden min-[1080px]:inline'}>{t.signOut}</span>
    </Button>
  );
}

export function UserMenu() {
  const t = useMessages(shell);
  return (
    <div className="flex items-center gap-1">
      <Button variant="ghost" size="sm" asChild>
        <Link to="/account/profile" aria-label={t.account}>
          <UserCircle className="size-4" aria-hidden="true" />
          <span className="hidden min-[1080px]:inline">{t.account}</span>
        </Link>
      </Button>
      <SignOutButton />
    </div>
  );
}
