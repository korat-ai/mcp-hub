import { formatMessage, useLocale, useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import { Link } from '@tanstack/react-router';
import type { LucideIcon } from 'lucide-react';

interface NavLinkProps {
  to: string;
  label: string;
  icon: LucideIcon;
  active: boolean;
  badge?: number;
  onClick?: () => void;
}

export function NavLink({ to, label, icon: Icon, active, badge, onClick }: NavLinkProps) {
  const t = useMessages(shell);
  const locale = useLocale();
  return (
    <Link
      to={to}
      activeOptions={{ exact: to === '/' }}
      className="takt-nav-link"
      data-active={active ? 'true' : undefined}
      aria-current={active ? 'page' : undefined}
      onClick={onClick}
    >
      <Icon className="takt-nav-icon" size={16} aria-hidden="true" />
      <span>{label}</span>
      {typeof badge === 'number' && badge > 0 && (
        <span
          className="takt-nav-count"
          aria-label={formatMessage(t.requests, { number: badge.toLocaleString(locale) })}
          title={formatMessage(t.requests, { number: badge.toLocaleString(locale) })}
        >
          {badge > 99 ? '99+' : badge.toLocaleString(locale)}
        </span>
      )}
    </Link>
  );
}
