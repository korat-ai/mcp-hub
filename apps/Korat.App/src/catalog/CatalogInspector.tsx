import type { Ref } from 'react';
import { Link } from '@tanstack/react-router';
import { ArrowLeft, ArrowRight, Box, Globe2, LaptopMinimal } from 'lucide-react';
import { AgentConnectSteps } from '@/components/domain/AgentConnectSteps';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { spaceMcpEndpoint } from '@/lib/spaceMcpEndpoint';
import { cn } from '@/lib/utils';
import type { CatalogEntry } from './catalog';

const MODE = {
  http: { label: 'Remote HTTP', icon: Globe2 },
  local: { label: 'Local runtime', icon: LaptopMinimal },
};

const STATUS = {
  setup: 'Space setup',
  offline: 'Publisher offline',
  listing: 'Listing only',
};

type SetupEntry = Extract<CatalogEntry, { kind: 'setup' }>;

export function CatalogServiceRow({ entry, selected, onSelect }: {
  entry: CatalogEntry;
  selected: boolean;
  onSelect: (button: HTMLButtonElement) => void;
}) {
  const { icon: Icon } = MODE[entry.mode];

  return (
    <li className="min-w-0">
      <button
        type="button"
        aria-pressed={selected}
        className={cn(
          'flex min-h-16 w-full cursor-pointer items-center gap-3 border-l-2 px-3 py-2.5 text-left outline-none transition-colors focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-ring sm:px-4',
          selected ? 'border-primary bg-primary/10' : 'border-transparent hover:bg-muted/70',
        )}
        onClick={(event) => onSelect(event.currentTarget)}
      >
        <span className="flex size-9 shrink-0 items-center justify-center rounded-lg border border-border bg-card text-muted-foreground">
          <Icon className="size-4" aria-hidden="true" />
        </span>
        <span className="min-w-0 flex-1 space-y-0.5">
          <span className="block text-sm font-semibold leading-snug wrap-anywhere">{entry.name}</span>
          <span className="block text-xs text-muted-foreground wrap-anywhere">{entry.spaceName} · {STATUS[entry.kind]}</span>
        </span>
        <ArrowRight className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
      </button>
    </li>
  );
}

export function CatalogInspector({ entry, mobileOpen, headingRef, onBack, onSetup }: {
  entry: CatalogEntry;
  mobileOpen: boolean;
  headingRef: Ref<HTMLHeadingElement>;
  onBack: () => void;
  onSetup: (button: HTMLButtonElement, entry: SetupEntry) => void;
}) {
  const { label: mode, icon: Icon } = MODE[entry.mode];

  return (
    <section aria-label="Service details" className={cn('min-w-0 min-[1024px]:block', mobileOpen ? 'block' : 'hidden')}>
      <Button type="button" variant="ghost" className="-ml-2 mb-3 min-h-11 min-[1024px]:hidden" onClick={onBack}>
        <ArrowLeft aria-hidden="true" /> Back to results
      </Button>
      <div className="overflow-hidden rounded-xl border border-border bg-card shadow-sm">
        <div className={cn(
          'flex min-h-20 items-center justify-between gap-4 border-b border-border px-4 sm:px-5',
          entry.kind === 'setup' ? 'bg-primary/12' : 'bg-muted/65',
        )}>
          <span className="flex size-10 shrink-0 items-center justify-center rounded-lg border border-border bg-card">
            <Icon className="size-5" aria-hidden="true" />
          </span>
          <span className="text-xs font-medium text-foreground">{mode}</span>
        </div>
        <div className="min-w-0 space-y-4 p-4 sm:p-5">
          <div className="space-y-2">
            <Badge variant="outline" className={entry.kind === 'setup' ? 'border-primary/35 bg-primary/10' : 'bg-muted/40'}>
              {STATUS[entry.kind]}
            </Badge>
            <h3 ref={headingRef} tabIndex={-1} className="text-xl font-semibold tracking-tight outline-none wrap-anywhere">
              {entry.name}
            </h3>
          </div>
          <dl className="grid grid-cols-[minmax(4rem,1fr)_2fr] gap-x-4 border-y border-border py-2.5 text-sm">
            <dt className="text-muted-foreground">Space</dt>
            <dd className="min-w-0 font-medium wrap-anywhere">{entry.spaceName}</dd>
          </dl>
          {entry.kind === 'setup' && (
            <div className="space-y-3">
              <p className="text-sm text-muted-foreground">
                Connect your MCP client to the Space you own. Choose a service and request permission separately in your client.
              </p>
              <Button type="button" className="min-h-11 h-auto whitespace-normal bg-foreground px-3 py-2 text-background hover:bg-foreground/85"
                onClick={(event) => onSetup(event.currentTarget, entry)}>
                Space connection instructions <ArrowRight aria-hidden="true" />
              </Button>
            </div>
          )}
          {entry.kind === 'offline' && (
            <div className="space-y-3">
              <p className="text-sm text-muted-foreground">
                The local publisher is offline. Bring its runtime online before trying to use this service.
              </p>
              <Button asChild variant="outline" className="min-h-11">
                <Link to="/servers/$serverId" params={{ serverId: entry.serverId }}>View server details <ArrowRight aria-hidden="true" /></Link>
              </Button>
            </div>
          )}
          {entry.kind === 'listing' && (
            <p className="text-sm text-muted-foreground">
              The Space owner shared this service summary with you. Using its tools requires separate access.
            </p>
          )}
        </div>
      </div>
    </section>
  );
}

export function CatalogInspectorPlaceholder() {
  return (
    <aside className="hidden min-[1024px]:flex min-h-48 flex-col justify-center gap-2 rounded-xl border border-dashed border-border bg-muted/25 p-5">
      <Box className="size-5 text-muted-foreground" aria-hidden="true" />
      <p className="font-medium">No service selected</p>
      <p className="text-sm text-muted-foreground">Service details appear here when you select a result.</p>
    </aside>
  );
}

export function CatalogSetupDialog({ entry, onClose, onCloseAutoFocus }: {
  entry: SetupEntry;
  onClose: () => void;
  onCloseAutoFocus: (event: Event) => void;
}) {
  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
      <DialogContent className="max-h-[calc(100dvh-2rem)] overflow-y-auto sm:max-w-lg" onCloseAutoFocus={onCloseAutoFocus}>
        <DialogHeader className="pr-8">
          <DialogTitle className="leading-snug">Connect an MCP client to your Space</DialogTitle>
          <DialogDescription className="wrap-anywhere">
            Owner setup for {entry.spaceName}. These steps connect your client to the Space. Service selection and permission are separate.
          </DialogDescription>
        </DialogHeader>
        <AgentConnectSteps
          endpoint={spaceMcpEndpoint(window.location.origin, entry.spaceId)}
          spaceId={entry.spaceId}
          empty={false}
        />
      </DialogContent>
    </Dialog>
  );
}
