import { useMessages } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { AlertTriangle } from 'lucide-react';
import type { DefinitionChangeDto } from '@/types/api';

interface Props {
  change: DefinitionChangeDto;
}

/**
 * Р27: the diff an owner must see before re-approving a server whose launch definition changed.
 *
 * A permission in Korat is bound to a server's definition, not just its id (Р26). When a
 * re-publish changes the command behind an approved name, permissions are suspended and the
 * consumer's next attempt raises a fresh access request. That request looks exactly like a
 * first-time one — same consumer, same server name — which is precisely the problem: the
 * dangerous case and the routine case are visually identical.
 *
 * So this component does not say "the definition changed". It shows what it was and what it is
 * now, because the decision the owner is making is a comparison, and a notice without the
 * comparison trains people to click through the one screen that was supposed to stop them.
 */
export function DefinitionChangeNotice({ change }: Props) {
  const t = useMessages(accessMessages);
  // Command and arguments are separate fields. Joining or trimming them can
  // make two different launches look identical, even with harmless spaces.
  function definition(label: string, command?: string | null, args?: string | null) {
    const field = (name: string, value?: string | null) => (
      <div className="grid min-w-0 grid-cols-[6.5rem_minmax(0,1fr)] items-baseline gap-2">
        <dt className="text-muted-foreground">{name}</dt>
        <dd>
          {value == null ? '—' : (
            <code dir="ltr" className="whitespace-pre-wrap break-all border-x border-current/25 px-1">
              {value === '' ? '""' : value}
            </code>
          )}
        </dd>
      </div>
    );
    return (
      <div role="group" aria-label={label} className="mt-2 space-y-1">
        <div className="font-semibold">{label}</div>
        <dl className="space-y-1">
          {field(t.command, command)}
          {field(t.arguments, args)}
        </dl>
      </div>
    );
  }

  return (
    <div
      className="rounded-md border border-destructive/40 bg-destructive/5 px-3 py-2 text-xs"
      data-testid="definition-change-notice"
    >
      <div className="flex items-center gap-1.5 font-semibold text-destructive">
        <AlertTriangle className="size-3.5 shrink-0" aria-hidden="true" />
        {t.changed}
      </div>
      {definition(t.was, change.previousCommand, change.previousArguments)}
      {definition(t.now, change.currentCommand, change.currentArguments)}
      <p className="mt-1.5 text-muted-foreground">
        {t.changeHint}
      </p>
    </div>
  );
}
