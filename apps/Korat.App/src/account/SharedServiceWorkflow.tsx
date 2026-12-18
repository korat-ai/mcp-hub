import { useId, useState } from 'react';
import type { FormEvent } from 'react';
import { ChevronDown, Users } from 'lucide-react';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { formatMessage, useMessages } from '@/i18n';
import { publicationMessages } from '@/i18n/publication';
import type { SharedServiceAction, SharedServiceAssignment, SharedServiceMember, SharedServiceMode, SharedServiceSpace, SharedServiceWork } from '@/types/api';

export type ServiceCommand = { action: 'assign'; assignment: SharedServiceAssignment }
  | { action: SharedServiceAction; id: string };

export interface ServiceConfirmation {
  command: ServiceCommand;
  serviceName?: string;
  version?: ServiceVersion;
  audience: { spaceName: string; accountId: string; name?: string | null };
}

interface ServiceVersion {
  mode: SharedServiceMode;
  sourceRevision: string;
  profileRevision?: string | null;
}

interface WorkflowControls {
  disabled: boolean;
  accountId: string;
  onConfirm: (value: ServiceConfirmation, trigger?: HTMLElement) => void;
}

const CONTROL_SELECT = 'h-10 w-full min-w-0 rounded-md border border-input bg-background px-2 text-sm focus-visible:outline-2 focus-visible:outline-ring disabled:opacity-50';
const OWNER = 'owner';

export function AssignServiceRoles({ space, accountId, disabled, onConfirm }: WorkflowControls & { space: SharedServiceSpace }) {
  const t = useMessages(publicationMessages);
  const [open, setOpen] = useState(false);
  const formId = useId();
  const sources = space.sources.filter((source) => source.mode !== 'localProfile' || source.profileRevision);
  const canAssign = space.members.length >= 2 && sources.length > 0;

  return (
    <Card>
      <CardHeader className="flex flex-wrap items-center justify-between gap-3">
        <div className="min-w-0 space-y-1">
          <h5 className="flex items-center gap-2 font-semibold wrap-anywhere">
            <Users aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
            <span className="min-w-0">{space.spaceName}</span>
          </h5>
          {!canAssign && (
            <p className="text-muted-foreground">
              {!sources.length ? t.noEligibleServices : t.needMoreMembers}
            </p>
          )}
        </div>
        {canAssign && (
          <Button variant="outline" className="min-h-10" type="button" aria-expanded={open} aria-controls={formId}
            disabled={disabled} onClick={() => setOpen((value) => !value)}>
            {open ? t.hideRoleForm : t.assignRoles} <ChevronDown aria-hidden="true" className={open ? 'rotate-180' : ''} />
          </Button>
        )}
      </CardHeader>
      {canAssign && (
        <CardContent id={formId} hidden={!open} className="border-t border-border pt-4">
          {open && <AssignmentForm space={space} sources={sources} accountId={accountId} disabled={disabled} onConfirm={onConfirm} />}
        </CardContent>
      )}
    </Card>
  );
}

function sourceKey(source: SharedServiceSpace['sources'][number]) {
  return JSON.stringify([source.serverId, source.sourceRevision, source.profileRevision ?? null]);
}

function AssignmentForm({ space, sources, accountId, disabled, onConfirm }: WorkflowControls & {
  space: SharedServiceSpace;
  sources: SharedServiceSpace['sources'];
}) {
  const t = useMessages(publicationMessages);
  const formId = useId();
  const [selectedSource, setSource] = useState('');
  const [publisher, setPublisher] = useState('');
  const [reviewer, setReviewer] = useState('');
  const [recipient, setRecipient] = useState('');
  const source = sources.find((entry) => sourceKey(entry) === selectedSource);
  const publisherAccount = publisher === OWNER ? accountId : space.members.find(({ assignmentId }) => assignmentId === publisher)?.accountId;
  const reviewerAccount = space.members.find(({ assignmentId }) => assignmentId === reviewer)?.accountId;
  const selectedRecipient = space.members.find(({ assignmentId }) => assignmentId === recipient);
  const recipientAccount = selectedRecipient?.accountId;
  const distinct = new Set([publisherAccount, reviewerAccount, recipientAccount]).size === 3;
  const valid = Boolean(source && publisherAccount && reviewerAccount && recipientAccount && distinct);

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!source || !selectedRecipient || !valid || disabled) return;

    onConfirm({
      command: {
        action: 'assign',
        assignment: {
          bindingId: space.bindingId,
          serverId: source.serverId,
          sourceRevision: source.sourceRevision,
          ...(source.mode === 'localProfile' && source.profileRevision && { profileRevision: source.profileRevision }),
          publisherAssignmentId: publisher === OWNER ? null : publisher,
          reviewerAssignmentId: reviewer,
          recipientAssignmentId: recipient,
        },
      },
      serviceName: source.name,
      audience: { spaceName: space.spaceName, accountId: selectedRecipient.accountId, name: selectedRecipient.displayName },
      version: source,
    });
  }

  return (
    <form className="space-y-4" onSubmit={submit}>
      <p className="text-muted-foreground">{t.distinctPeople}</p>
      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
        <div className="min-w-0 space-y-1">
          <label className="block font-medium" htmlFor={`${formId}-service`}>{t.service}</label>
          <select id={`${formId}-service`} className={CONTROL_SELECT} disabled={disabled}
            value={source ? selectedSource : ''} onChange={(event) => setSource(event.target.value)} required>
            <option value="">{t.selectService}</option>
            {sources.map((item) => {
              const sameName = sources.some((other) => item !== other && item.name === other.name && item.mode === other.mode);
              const label = `${item.name} · ${t[item.mode]}`;
              return <option key={sourceKey(item)} value={sourceKey(item)}>{sameName ? `${label} · ${item.sourceRevision}` : label}</option>;
            })}
          </select>
        </div>
        <RoleSelect label={t.publisher} members={space.members} value={publisher} onChange={setPublisher} disabled={disabled}
          exclude={[reviewerAccount, recipientAccount]} includeOwner />
        <RoleSelect label={t.reviewer} members={space.members} value={reviewer} onChange={setReviewer} disabled={disabled}
          exclude={[publisherAccount, recipientAccount]} />
        <RoleSelect label={t.recipient} members={space.members} value={recipient} onChange={setRecipient} disabled={disabled}
          exclude={[publisherAccount, reviewerAccount]} />
      </div>
      {source && <ServiceVersionDetails {...source} />}
      {!distinct && publisherAccount && reviewerAccount && recipientAccount && (
        <p role="alert" className="text-destructive">{t.distinctAccounts}</p>
      )}
      <Button type="submit" className="min-h-10" disabled={disabled || !valid}>{t.assignRoles}</Button>
    </form>
  );
}

function RoleSelect({ label, members, value, onChange, disabled, exclude, includeOwner }: {
  label: string;
  members: SharedServiceMember[];
  value: string;
  onChange: (next: string) => void;
  disabled: boolean;
  exclude: Array<string | undefined>;
  includeOwner?: boolean;
}) {
  const t = useMessages(publicationMessages);
  const id = useId();
  const member = members.find(({ assignmentId }) => assignmentId === value);
  const selected = (includeOwner && value === OWNER) || Boolean(member);
  const selectedId = member?.displayName?.trim() ? member.accountId : undefined;

  return (
    <div className="min-w-0 space-y-1">
      <label className="block font-medium" htmlFor={id}>{label}</label>
      <select id={id} className={CONTROL_SELECT} value={selected ? value : ''} onChange={(event) => onChange(event.target.value)}
        disabled={disabled} required aria-describedby={selectedId ? `${id}-account` : undefined}>
        <option value="">{t.selectAccount}</option>
        {includeOwner && <option value={OWNER}>{t.youOwner}</option>}
        {members.map(({ assignmentId, accountId, displayName }) => (
          <option key={assignmentId} value={assignmentId} disabled={exclude.includes(accountId)}>
            {displayName?.trim() ? `${displayName.trim()} · ${accountId}` : accountId}
          </option>
        ))}
      </select>
      {selectedId && <p id={`${id}-account`} className="text-xs text-muted-foreground wrap-anywhere">{t.accountId} <code>{selectedId}</code></p>}
    </div>
  );
}

export function ServiceVersionDetails({ mode, sourceRevision, profileRevision, publicationId }: ServiceVersion & { publicationId?: string }) {
  const t = useMessages(publicationMessages);
  return (
    <dl className="rounded-md border border-border bg-muted/35 px-3 py-2 text-xs space-y-2">
      <div className="space-y-0.5">
        <dt className="font-medium">{t.sourceVersion}</dt>
        <dd className="font-mono text-muted-foreground wrap-anywhere">{sourceRevision}</dd>
      </div>
      {mode === 'localProfile' && profileRevision && (
        <div className="space-y-0.5">
          <dt className="font-medium">{t.profileVersion}</dt>
          <dd className="font-mono text-muted-foreground wrap-anywhere">{profileRevision}</dd>
        </div>
      )}
      {publicationId && (
        <div className="space-y-0.5">
          <dt className="font-medium">{t.publicationId}</dt>
          <dd className="font-mono text-muted-foreground wrap-anywhere">{publicationId}</dd>
        </div>
      )}
    </dl>
  );
}

export function SharedServiceWorkCard({ item, accountId, disabled, onConfirm }: WorkflowControls & { item: SharedServiceWork }) {
  const t = useMessages(publicationMessages);
  // A stale row's name is a legacy placeholder. Only the server can still
  // identify the exact definition for the owner after a role ends.
  const serviceName = item.status === 'stale' ? item.retainedSourceName?.trim() || undefined : item.name;
  const displayName = serviceName ?? t.unavailableService;
  const choices: SharedServiceAction[] = [];
  if (item.canSubmit) choices.push('submit');
  if (item.canDecide) choices.push('approve', 'reject');
  if (item.canWithdraw) choices.push('withdraw');

  const roles = [
    { role: 'publisher', id: item.publisherId, name: item.publisherName },
    { role: 'reviewer', id: item.reviewerId, name: item.reviewerName },
    { role: 'recipient', id: item.recipientId, name: item.recipientName },
  ] as const;

  return (
    <Card className="h-full">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-2">
          <h5 className="min-w-0 font-medium wrap-anywhere">{displayName}</h5>
          <Badge variant={item.status === 'approved' ? 'default' : 'outline'}>{t[item.status]}</Badge>
        </div>
        <dl className="flex flex-wrap gap-x-2 text-muted-foreground wrap-anywhere">
          <dt>{t.space}</dt>
          <dd className="min-w-0">{item.spaceName} · {t[item.mode]}</dd>
        </dl>
      </CardHeader>
      <CardContent className="space-y-3">
        <dl className="space-y-1 text-sm">
          {roles.map(({ role, id, name }) => {
            const displayName = name?.trim();
            const self = id === accountId;
            return (
              <div key={role} className="grid gap-x-2 min-[420px]:grid-cols-[minmax(0,1fr)_minmax(0,2fr)]">
                <dt className="text-muted-foreground wrap-anywhere">{t[role]}</dt>
                <dd className="min-w-0 wrap-anywhere">
                  {displayName && <span className="block font-medium">{self ? formatMessage(t.namedYou, { name: displayName }) : displayName}</span>}
                  {!displayName && self && <span className="block font-medium">{t.you}</span>}
                  <code className="block text-xs text-muted-foreground">{id}</code>
                </dd>
              </div>
            );
          })}
        </dl>
        <ServiceVersionDetails {...item} publicationId={item.id} />
        {item.status === 'stale' && (
          <p className="text-muted-foreground">{t.staleExplanation}</p>
        )}
        {choices.length > 0 && (
          <div className="flex flex-wrap gap-2 border-t border-border pt-3">
            {choices.map((action) => (
              <Button key={action} type="button" className="min-h-10" disabled={disabled}
                variant={action === 'submit' || action === 'approve' ? 'default' : 'outline'}
                aria-label={action === 'withdraw' ? formatMessage(t.withdrawTarget, { name: displayName, id: item.id }) : undefined}
                onClick={(event) => onConfirm({
                  command: { action, id: item.id },
                  serviceName,
                  audience: { spaceName: item.spaceName, accountId: item.recipientId, name: item.recipientName },
                  version: action === 'reject' ? undefined : item,
                }, event.currentTarget)}>
                {t[action]}
              </Button>
            ))}
          </div>
        )}
      </CardContent>
    </Card>
  );
}
