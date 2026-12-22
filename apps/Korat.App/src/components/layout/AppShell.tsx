import type { ReactNode } from 'react';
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
import { resolveSpaceLabel } from './space-label';
import '@/styles/navigation.css';

function SpaceLabel() {
  const t = useMessages(shell);
  const spaceQuery = useSpace();
  const identity = useMe();
  if (!identity.isSuccess || identity.isPaused || !identity.data || spaceQuery.isPaused || spaceQuery.isError) return null;
  // The label comes from the current space. The identity is only a display-name
  // fallback for legacy spaces named "default".
  if (!spaceQuery.data) return null;
  const me = identity.data;
  const label = resolveSpaceLabel(spaceQuery.data.displayName, me.displayName, me.primaryEmail, t.spaceOf);
  return (
    <div className="takt-space" title={label}>
      <Layers size={16} aria-hidden="true" />
      <span>{t.space}</span>
      <strong>{label}</strong>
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
  return (
    <SignOutProvider>
      <div className="takt-shell">
        <a className="takt-skip" href="#main-content">{t.skipContent}</a>
        <header className="takt-shell-header">
          <div className="takt-shell-wrap takt-header-row">
            <div className="takt-header-brand"><HubBrand /></div>
            <SpaceLabel />
            <div className="takt-header-tools">
              <LanguagePicker />
              <div className="takt-header-desktop-actions">{headerActions}</div>
              <div role="group" aria-label={t.mobileHeader} className="takt-header-mobile-actions">{mobileHeaderActions}</div>
            </div>
            <div className="takt-header-version"><VersionInfo /></div>
          </div>
          <div className="takt-shell-wrap">
            <ConsoleNavigation />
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
