import { useId, useState } from 'react';
import type { FormEvent } from 'react';
import { ChevronDown, Users } from 'lucide-react';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { formatMessage, useMessages } from '@/i18n';
import { publicationMessages } from '@/i18n/publication';
import type { SharedServiceAction, SharedServiceAssignment, SharedServiceMember, SharedServiceMode, SharedServiceSpace, SharedServicesDto, SharedServiceWork } from '@/types/api';

export type ServiceCommand = { action: 'assign'; assignment: SharedServiceAssignment }
  | { action: SharedServiceAction; id: string };

export interface ServiceConfirmation {
  command: ServiceCommand;
  target: ServiceTarget;
}

interface ServiceVersion {
  mode: SharedServiceMode;
  sourceRevision: string;
  profileRevision?: string | null;
}

type Person = { id: string; name?: string | null };
type ServiceRoles = Record<'publisher' | 'reviewer' | 'recipient', Person>;

export interface ServiceTarget extends ServiceVersion {
  name: string;
  spaceName: string;
  bindingId: string;
  publicationId?: string;
  status?: SharedServiceWork['status'];
  roles: ServiceRoles;
}

function workTarget(item: SharedServiceWork): ServiceTarget {
  return {
    status: item.status, name: item.name, spaceName: item.spaceName, bindingId: item.bindingId, publicationId: item.id,
    mode: item.mode, sourceRevision: item.sourceRevision, profileRevision: item.profileRevision,
    roles: {
      publisher: { id: item.publisherId, name: item.publisherName },
      reviewer: { id: item.reviewerId, name: item.reviewerName },
      recipient: { id: item.recipientId, name: item.recipientName },
    },
  };
}

function assignmentTarget(space: SharedServiceSpace, assignment: SharedServiceAssignment, accountId: string): ServiceTarget | undefined {
  const source = space.sources.find((item) => item.serverId === assignment.serverId &&
    item.sourceRevision === assignment.sourceRevision && (item.profileRevision ?? null) === (assignment.profileRevision ?? null));
  if (!source) return;
  function member(assignmentId: string | null): Person | undefined {
    if (assignmentId === null) return { id: accountId };
    const selected = space.members.find((item) => item.assignmentId === assignmentId);
    return selected && { id: selected.accountId, name: selected.displayName };
  }
  const publisher = member(assignment.publisherAssignmentId);
  const reviewer = member(assignment.reviewerAssignmentId);
  const recipient = member(assignment.recipientAssignmentId);
  if (!publisher || !reviewer || !recipient) return;
  return {
    name: source.name, spaceName: space.spaceName, bindingId: space.bindingId,
    mode: source.mode, sourceRevision: source.sourceRevision, profileRevision: source.profileRevision,
    roles: { publisher, reviewer, recipient },
  };
}

// Re-resolve all display details from the current authorized response before a retry.
// A completed decision can still be retried with the same receipt when it remains visible.
export function retryTarget(data: SharedServicesDto, accountId: string, { command, target }: ServiceConfirmation): ServiceTarget | undefined {
  let current: ServiceTarget | undefined;
  if (command.action === 'assign') {
    const space = data.managed.find((entry) => entry.bindingId === command.assignment.bindingId);
    if (space) current = assignmentTarget(space, command.assignment, accountId);
  } else {
    const item = data.work.find((entry) => entry.id === command.id);
    if (!item) return;
    const allowed = {
      submit: item.publisherId === accountId && (item.canSubmit && item.status === 'assigned' || ['pending', 'approved', 'rejected'].includes(item.status)),
      approve: item.reviewerId === accountId && (item.canDecide && item.status === 'pending' || item.status === 'approved'),
      reject: item.reviewerId === accountId && (item.canDecide && item.status === 'pending' || item.status === 'rejected'),
      withdraw: item.canWithdraw,
    }[command.action];
    if (allowed) current = workTarget(item);
  }
  if (current && current.bindingId === target.bindingId && current.publicationId === target.publicationId &&
    current.mode === target.mode && current.sourceRevision === target.sourceRevision &&
    (current.profileRevision ?? null) === (target.profileRevision ?? null) &&
    current.roles.publisher.id === target.roles.publisher.id && current.roles.reviewer.id === target.roles.reviewer.id &&
    current.roles.recipient.id === target.roles.recipient.id) return current;
}

interface WorkflowControls {
  disabled: boolean;
  accountId: string;
  onConfirm: (value: ServiceConfirmation) => void;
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
  return JSON.stringify([source.serverId, source.mode, source.sourceRevision, source.profileRevision ?? null]);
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

    const assignment: SharedServiceAssignment = {
      bindingId: space.bindingId,
      serverId: source.serverId,
      sourceRevision: source.sourceRevision,
      ...(source.mode === 'localProfile' && source.profileRevision && { profileRevision: source.profileRevision }),
      publisherAssignmentId: publisher === OWNER ? null : publisher,
      reviewerAssignmentId: reviewer,
      recipientAssignmentId: recipient,
    };
    const target = assignmentTarget(space, assignment, accountId);
    if (target) onConfirm({ command: { action: 'assign', assignment }, target });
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
              return <option key={sourceKey(item)} value={sourceKey(item)}>{sameName ? `${label} · ${item.sourceRevision}${item.profileRevision ? ` · ${item.profileRevision}` : ''}` : label}</option>;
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
      {source && <ServiceVersionDetails {...source} bindingId={space.bindingId} showMode />}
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

export function ServiceVersionDetails({ mode, sourceRevision, profileRevision, bindingId, publicationId, showMode }: ServiceVersion & {
  bindingId?: string;
  publicationId?: string;
  showMode?: boolean;
}) {
  const t = useMessages(publicationMessages);
  return (
    <dl className="min-w-0 rounded-md border border-border bg-muted/35 px-3 py-2 text-xs space-y-2">
      {publicationId && <Detail label={t.publicationId} value={publicationId} />}
      <Detail label={t.sourceVersion} value={sourceRevision} />
      {mode === 'localProfile' && profileRevision && <Detail label={t.profileVersion} value={profileRevision} />}
      {showMode && <Detail label={t.executionMode} value={t[mode]} />}
      {bindingId && <Detail label={t.bindingId} value={bindingId} />}
    </dl>
  );
}

function Detail({ label, value }: { label: string; value: string }) {
  return (
    <div className="space-y-0.5">
      <dt className="font-medium">{label}</dt>
      <dd className="font-mono text-muted-foreground wrap-anywhere">{value}</dd>
    </div>
  );
}

function ServiceRoleDetails({ roles, accountId }: { roles: ServiceRoles; accountId: string }) {
  const t = useMessages(publicationMessages);
  return (
    <dl className="@container space-y-2 text-sm">
      {(['publisher', 'reviewer', 'recipient'] as const).map((role) => {
        const { id, name } = roles[role];
        const displayName = name?.trim();
        const self = id === accountId;
        return (
          <div key={role} className="grid min-w-0 gap-x-3 gap-y-0.5 @min-[420px]:grid-cols-[max-content_minmax(0,1fr)]">
            <dt className="text-xs font-medium text-muted-foreground">{t[role]}</dt>
            <dd className="min-w-0 wrap-anywhere">
              {displayName && <span className="block font-medium">{self ? formatMessage(t.namedYou, { name: displayName }) : displayName}</span>}
              {!displayName && self && <span className="block font-medium">{t.you}</span>}
              <code className="block text-xs text-muted-foreground">{id}</code>
            </dd>
          </div>
        );
      })}
    </dl>
  );
}

export function ServiceTargetDetails({ target, accountId }: { target: ServiceTarget; accountId: string }) {
  return (
    <div className="min-w-0 space-y-2 wrap-anywhere">
      <p className="text-sm font-medium">{target.spaceName}</p>
      <ServiceVersionDetails {...target} showMode />
      <ServiceRoleDetails roles={target.roles} accountId={accountId} />
    </div>
  );
}

const reviewCategories = [
  ['source', 'changeSource'],
  ['definition', 'changeDefinition'],
  ['executionMode', 'changeMode'],
  ['localProfile', 'changeProfile'],
] as const;

function ReviewChanges({ changes }: { changes: SharedServiceWork['reviewChanges'] }) {
  const t = useMessages(publicationMessages);
  const reliable = Array.isArray(changes) && changes.every((change) => reviewCategories.some(([category]) => category === change));
  return (
    <div className="min-w-0 space-y-1 rounded-md border border-border px-3 py-2 text-sm">
      <h6 className="font-medium">{t.changeHeading}</h6>
      {!reliable ? <p className="text-muted-foreground">{t.comparisonUnavailable}</p> : changes.length === 0 ? (
        <p className="text-muted-foreground">{t.comparisonEmpty}</p>
      ) : (
        <ul className="list-disc pl-4 text-muted-foreground">
          {reviewCategories.filter(([category]) => changes.includes(category)).map(([category, label]) => (
            <li key={category}>{t[label]}</li>
          ))}
        </ul>
      )}
    </div>
  );
}

export function SharedServiceWorkCard({ item, accountId, disabled, onConfirm }: WorkflowControls & { item: SharedServiceWork }) {
  const t = useMessages(publicationMessages);
  const choices: SharedServiceAction[] = [];
  if (item.canSubmit && item.status === 'assigned' && item.publisherId === accountId) choices.push('submit');
  if (item.canDecide && item.status === 'pending' && item.reviewerId === accountId) choices.push('approve', 'reject');
  if (item.canWithdraw) choices.push('withdraw');

  const target = workTarget(item);
  return (
    <Card className="h-full">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-2">
          <h5 className="min-w-0 font-medium wrap-anywhere">{item.status === 'stale' ? t.unavailableService : item.name}</h5>
          <Badge variant={item.status === 'approved' ? 'default' : 'outline'}>{t[item.status]}</Badge>
        </div>
        <p className="text-muted-foreground wrap-anywhere">{item.spaceName} · {t[item.mode]}</p>
      </CardHeader>
      <CardContent className="space-y-3">
        <ServiceVersionDetails {...target} />
        <ServiceRoleDetails roles={target.roles} accountId={accountId} />
        {item.status === 'pending' && item.canDecide && item.reviewerId === accountId && <ReviewChanges changes={item.reviewChanges} />}
        {(item.status === 'stale' || item.status === 'rejected') && (
          <p className="text-muted-foreground">
            {item.status === 'stale' ? t.staleExplanation : t.rejectedExplanation} {item.canWithdraw ? t.replaceGuidance : t.ownerGuidance}
          </p>
        )}
        {choices.length > 0 && (
          <div className="flex flex-wrap gap-2 border-t border-border pt-3">
            {choices.map((action) => (
              <Button key={action} type="button" className="min-h-10" disabled={disabled}
                variant={action === 'submit' || action === 'approve' ? 'default' : 'outline'}
                onClick={() => onConfirm({
                  command: { action, id: item.id },
                  target,
                })}>
                {t[action]}
              </Button>
            ))}
          </div>
        )}
      </CardContent>
    </Card>
  );
}
