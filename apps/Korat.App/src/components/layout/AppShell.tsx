import type { ReactNode } from 'react';
import { useContext } from 'react';
import { PersonalWorkspacePending } from '@/hooks/personalWorkspace';
import { Layers } from 'lucide-react';
import { useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import { useMe } from '@/account/hooks';
import { useSpace } from '@/hooks/useSpace';
import { SignOutProvider } from '@/components/UserMenu';
import { HubBrand } from './HubBrand';
import { LanguagePicker } from './LanguagePicker';
import { ConsoleNavigation } from './MobileTabBar';
import { VersionInfo } from './VersionInfo';
import '@/styles/navigation.css';

function SpaceLabel() {
  const t = useMessages(shell);
  const spaceQuery = useSpace();
  const identity = useMe();
  const pending = useContext(PersonalWorkspacePending);
  if (pending || !identity.isSuccess || identity.isPaused || !identity.data || !spaceQuery.isSuccess || spaceQuery.isPaused) return null;
  // Keep the stored Space name even if the owner renames their account.
  const label = spaceQuery.data?.displayName;
  if (!label?.trim()) return null;
  return (
    <div className="takt-space" title={label}>
      <Layers size={16} aria-hidden="true" />
      <span>{t.space}</span>
      <bdi className="wrap-anywhere whitespace-pre-wrap">{label}</bdi>
    </div>
  );
}

interface AppShellProps {
  children: ReactNode;
  headerActions?: ReactNode;
  mobileHeaderActions?: ReactNode;
  banner?: ReactNode;
}

export function AppShell({ children, headerActions, mobileHeaderActions, banner }: AppShellProps) {
  const t = useMessages(shell);
  const pending = useContext(PersonalWorkspacePending);
  return (
    <SignOutProvider>
      <div className="takt-shell">
        <a className="takt-skip" href="#main-content">{t.skipContent}</a>
        <header className="takt-shell-header">
          <div className="takt-shell-wrap takt-header-row">
            <div className="takt-header-masthead">
              <div className="takt-header-brand"><HubBrand /></div>
              <div className="takt-header-tools">
                <LanguagePicker />
                <div className="takt-header-desktop-actions">{headerActions}</div>
                <div role="group" aria-label={t.mobileHeader} className="takt-header-mobile-actions">{mobileHeaderActions}</div>
              </div>
            </div>
            <div className="takt-header-context">
              <SpaceLabel />
              <div className="takt-header-version"><VersionInfo /></div>
            </div>
          </div>
          <div className="takt-shell-wrap">
            <ConsoleNavigation showPending={!pending} />
          </div>
        </header>
        {banner}
        <main id="main-content" tabIndex={-1} className="takt-shell-wrap takt-shell-content">
          {children}
        </main>
      </div>
    </SignOutProvider>
  );
}
