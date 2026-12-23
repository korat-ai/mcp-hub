import { useId, useRef, useState, useSyncExternalStore } from 'react';
import { Activity, Bot, BrainCircuit, ChevronDown, Cpu, LayoutGrid, LibraryBig, MessageCircle, Server, Shield, Users } from 'lucide-react';
import { useRouterState } from '@tanstack/react-router';
import { formatMessage, useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import { useSpace } from '@/hooks/useSpace';
import { SignOutButton } from '@/components/UserMenu';
import { agentPlatformEnabled } from '@/lib/features';
import { accessNavigationCurrent } from './navigationCurrent';
import { NavLink } from './NavLink';

const CORE_NAV_ITEMS = [
  { to: '/', label: 'overview', icon: LayoutGrid },
  { to: '/servers', label: 'shortServers', icon: Server },
  { to: '/catalog', label: 'catalog', icon: LibraryBig },
  { to: '/grants', label: 'access', icon: Shield },
  { to: '/sessions', label: 'activity', icon: Activity },
  { to: '/nodes', label: 'runtimes', icon: Cpu },
] as const;

const AGENT_PLATFORM_NAV_ITEMS = [
  { to: '/inference', label: 'inference', icon: BrainCircuit },
  { to: '/agents', label: 'agents', icon: Bot },
  { to: '/channels', label: 'channels', icon: MessageCircle },
  { to: '/rooms', label: 'rooms', icon: Users },
] as const;

const NAV_ITEMS = agentPlatformEnabled ? [...CORE_NAV_ITEMS, ...AGENT_PLATFORM_NAV_ITEMS] : CORE_NAV_ITEMS;
const PRIMARY_MOBILE_ITEMS = NAV_ITEMS.slice(0, 2);
const EXTRA_MOBILE_ITEMS = NAV_ITEMS.slice(2);
const COMPACT_NAV = '(max-width: 719px)';

function subscribeToCompact(callback: () => void) {
  const query = window.matchMedia?.(COMPACT_NAV);
  query?.addEventListener('change', callback);
  return () => query?.removeEventListener('change', callback);
}

const compactMatches = () => window.matchMedia?.(COMPACT_NAV).matches ?? false;

function matchesPath(pathname: string, route: string) {
  return pathname === route || (route !== '/' && pathname.startsWith(`${route}/`));
}

function resolveActiveSection(path: string) {
  const pathname = path.toLowerCase();
  if (accessNavigationCurrent(pathname)) return '/grants';
  if (matchesPath(pathname, '/approve')) return '/';
  return NAV_ITEMS.find(item => item.to !== '/grants' && matchesPath(pathname, item.to))?.to;
}

/** Shared responsive console navigation. Every available section is a normal link. */
export function ConsoleNavigation({ showPending = true }: { showPending?: boolean }) {
  const t = useMessages(shell);
  const pathname = useRouterState({ select: state => state.location.pathname });
  const { data: space } = useSpace();
  const compact = useSyncExternalStore(subscribeToCompact, compactMatches, () => false);
  const [expanded, setExpanded] = useState(false);
  const moreRef = useRef<HTMLButtonElement>(null);
  const panelId = useId();
  const active = resolveActiveSection(pathname);
  const activeExtra = EXTRA_MOBILE_ITEMS.find(item => item.to === active);
  const pending = showPending ? space?.pendingAccessRequests?.length ?? 0 : 0;

  function closeMenu() {
    if (!expanded) return;
    setExpanded(false);
    if (compact) moreRef.current?.focus();
  }

  function renderLink(item: (typeof NAV_ITEMS)[number]) {
    return (
      <NavLink
        key={item.to}
        to={item.to}
        icon={item.icon}
        label={t[item.label]}
        current={item.to === '/grants' ? accessNavigationCurrent(pathname)
          : item.to === active ? 'page' : undefined}
        badge={item.to === '/' ? pending : undefined}
        onClick={closeMenu}
      />
    );
  }

  return (
    <nav
      aria-label={compact ? t.mobileNav : t.main}
      className={compact ? 'takt-nav takt-nav-compact' : 'takt-nav'}
      onKeyDown={event => {
        if (compact && expanded && event.key === 'Escape') {
          event.preventDefault();
          closeMenu();
        }
      }}
    >
      {compact ? (
        <>
          {PRIMARY_MOBILE_ITEMS.map(renderLink)}
          <button
            type="button"
            ref={moreRef}
            className="takt-nav-link takt-nav-more"
            aria-expanded={expanded}
            aria-controls={panelId}
            aria-label={activeExtra ? formatMessage(t.moreCurrent, { section: t[activeExtra.label] }) : t.more}
            aria-current={activeExtra && !expanded ? 'location' : undefined}
            data-active={activeExtra ? 'true' : undefined}
            onClick={() => setExpanded(value => !value)}
          >
            <span className="takt-nav-more-label">
              {t.more}
              {activeExtra && <small>{t[activeExtra.label]}</small>}
            </span>
            <ChevronDown size={16} aria-hidden="true" />
          </button>
          <div className="takt-nav-extra" id={panelId} hidden={!expanded}>
            {EXTRA_MOBILE_ITEMS.map(renderLink)}
            <SignOutButton compact />
          </div>
        </>
      ) : NAV_ITEMS.map(renderLink)}
    </nav>
  );
}
