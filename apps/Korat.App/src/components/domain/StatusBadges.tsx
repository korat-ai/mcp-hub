import { useMessages } from '@/i18n';
import { statusMessages } from '@/i18n/status';
// Labels are wire-format strings (server enum names). When i18n lands, swap
// each wrapper to read from a translation map keyed by the union literal.
import { Badge } from '@/components/ui/badge';
import {
  Tooltip,
  TooltipContent,
  TooltipProvider,
  TooltipTrigger,
} from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';
import type {
  NodeStatus,
  NodeKind,
  McpServerStatus,
  GrantStatus,
  SessionEffectiveStatus,
  AccessRequestStatus,
} from '@/types/api';
import type { ServerAvailability } from '@/lib/presence';

export type Tone = 'good' | 'warn' | 'bad' | 'idle';

const TONE_CLASSES: Record<Tone, string> = {
  good: 'bg-primary/15 text-primary border-transparent',
  warn: 'bg-[color-mix(in_srgb,var(--takt-warn)_8%,var(--card))] text-[var(--takt-warn)] border-transparent',
  bad:  'bg-destructive/15 text-destructive border-transparent',
  idle: 'bg-muted text-muted-foreground border-transparent',
};

const DOT_CLASSES: Record<Tone, string> = {
  good: 'bg-[var(--takt-good)]',
  warn: 'bg-[var(--takt-warn)]',
  bad:  'bg-destructive',
  idle: 'bg-muted-foreground/60',
};

interface Props {
  tone: Tone;
  label: string;
  tooltip?: string;
  /** Adds a subtle pulsing ring around the status dot (e.g. inference 'live'). */
  pulse?: boolean;
}

export function StatusBadge({ tone, label, tooltip, pulse }: Props) {
  const badge = (
    <Badge variant="outline" className={cn('gap-1.5 font-mono lowercase', TONE_CLASSES[tone])}>
      <span className="relative inline-flex size-1.5" aria-hidden="true">
        {pulse && (
          <span
            className={cn(
              'absolute inline-flex size-full animate-ping rounded-full opacity-75',
              DOT_CLASSES[tone],
            )}
          />
        )}
        <span className={cn('relative inline-flex size-1.5 rounded-full', DOT_CLASSES[tone])} />
      </span>
      {label}
    </Badge>
  );

  if (!tooltip) return badge;

  return (
    <TooltipProvider>
      <Tooltip>
        <TooltipTrigger asChild>{badge}</TooltipTrigger>
        <TooltipContent side="top">{tooltip}</TooltipContent>
      </Tooltip>
    </TooltipProvider>
  );
}

// NodeStatus: 'Online' | 'Offline' — per api.ts reconciliation note, Stale is NOT present.
const NODE_TONE: Record<NodeStatus, Tone> = {
  Online: 'good',
  Offline: 'idle',
};

// McpServerStatus: 'Published' | 'Disabled' | 'Unavailable' | 'NeedsReauth'
const SERVER_TONE: Record<McpServerStatus, Tone> = {
  Published:   'good',
  Disabled:    'idle',
  Unavailable: 'warn',
  NeedsReauth: 'warn',
};

// GrantStatus: 'Active' | 'Revoked'
const GRANT_TONE: Record<GrantStatus, Tone> = {
  Active:  'good',
  Revoked: 'bad',
};

// SessionEffectiveStatus: SessionStatus + derived 'Stale' (Active/Opening but a participant offline)
const SESSION_TONE: Record<SessionEffectiveStatus, Tone> = {
  Opening: 'warn',
  Active:  'good',
  Closing: 'warn',
  Closed:  'idle',
  Failed:  'bad',
  Denied:  'bad',
  Stale:   'warn',
};

// AccessRequestStatus: 'Pending' | 'Approved' | 'Denied' | 'Expired' | 'Canceled'
const ACCESS_TONE: Record<AccessRequestStatus, Tone> = {
  Pending:  'warn',
  Approved: 'good',
  Denied:   'bad',
  Expired:  'bad',
  Canceled: 'idle',
};

export function NodeStatusBadge({ status }: { status: NodeStatus }) {
  const t = useMessages(statusMessages);
  return <StatusBadge tone={NODE_TONE[status]} label={t[`node${status}`]} tooltip={t[`node${status}Hint`]} />;
}

// NodeKind: 'publisher' | 'agent' (lowercase wire format from server)
const KIND_TONE: Record<NodeKind, Tone> = {
  publisher: 'idle',
  agent:     'warn',
};

export function NodeKindBadge({ kind }: { kind?: NodeKind }) {
  const t = useMessages(statusMessages);
  const resolved = kind ?? 'publisher';
  return <StatusBadge tone={KIND_TONE[resolved]} label={t[resolved]} />;
}

export function McpServerStatusBadge({ status }: { status: McpServerStatus }) {
  const t = useMessages(statusMessages);
  return <StatusBadge tone={SERVER_TONE[status]} label={t[`server${status}`]} tooltip={t[`server${status}Hint`]} />;
}

// ServerAvailability tri-state (spec 021): Available / Unavailable / Disabled.
// Disabled = owner intent (idle), Unavailable = presence-derived (warn), Available = good.
const AVAILABILITY_TONE: Record<ServerAvailability, Tone> = {
  Available:   'good',
  Unavailable: 'warn',
  Disabled:    'idle',
  NeedsReauth: 'warn',
};

// CLI glyph mapping: ✅ available / ⏸ declared, service stopped / 💤 offline / ⛔ disabled / — not published
export function ServerAvailabilityBadge({ availability }: { availability: ServerAvailability }) {
  const t = useMessages(statusMessages);
  return (
    <StatusBadge
      tone={AVAILABILITY_TONE[availability]}
      label={t[`availability${availability}`]}
      tooltip={t[`availability${availability}Hint`]}
    />
  );
}

export function GrantStatusBadge({ status }: { status: GrantStatus }) {
  const t = useMessages(statusMessages);
  return <StatusBadge tone={GRANT_TONE[status]} label={t[`grant${status}`]} tooltip={t[`grant${status}Hint`]} />;
}

export function SessionStatusBadge({ status }: { status: SessionEffectiveStatus }) {
  const t = useMessages(statusMessages);
  return <StatusBadge tone={SESSION_TONE[status]} label={t[`session${status}`]} tooltip={t[`session${status}Hint`]} />;
}

export function AccessRequestStatusBadge({ status }: { status: AccessRequestStatus }) {
  const t = useMessages(statusMessages);
  return <StatusBadge tone={ACCESS_TONE[status]} label={t[`access${status}`]} tooltip={t[`access${status}Hint`]} />;
}
