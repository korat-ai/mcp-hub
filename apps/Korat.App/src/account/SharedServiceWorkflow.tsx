import { useId, useState } from 'react';
import type { FormEvent } from 'react';
import { ChevronDown, Users } from 'lucide-react';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { serviceModeLabel } from './organizationSharing';
import type { SharedServiceAction, SharedServiceAssignment, SharedServiceMember, SharedServiceMode, SharedServiceSpace, SharedServiceWork } from '@/types/api';

export type ServiceCommand = { action: 'assign'; assignment: SharedServiceAssignment }
  | { action: SharedServiceAction; id: string };

export interface ServiceConfirmation {
  command: ServiceCommand;
  title: string;
  description: string;
  label: string;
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
  onConfirm: (value: ServiceConfirmation) => void;
}

const WORK_STATUS = {
  assigned: 'Roles assigned',
  pending: 'Pending review',
  approved: 'Approved',
  rejected: 'Rejected',
  stale: 'Stale',
};

const CONTROL_SELECT = 'h-10 w-full min-w-0 rounded-md border border-input bg-background px-2 text-sm focus-visible:outline-2 focus-visible:outline-ring disabled:opacity-50';
const OWNER = 'owner';

export function AssignServiceRoles({ space, accountId, disabled, onConfirm }: WorkflowControls & { space: SharedServiceSpace }) {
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
              {!sources.length
                ? 'This Space has no eligible services.'
                : 'Invite at least two teammates and wait for them to accept before assigning roles.'}
            </p>
          )}
        </div>
        {canAssign && (
          <Button variant="outline" className="min-h-10" type="button" aria-expanded={open} aria-controls={formId}
            disabled={disabled} onClick={() => setOpen((value) => !value)}>
            {open ? 'Hide role form' : 'Assign roles'} <ChevronDown aria-hidden="true" className={open ? 'rotate-180' : ''} />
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
      title: `Assign roles for ${source.name}?`,
      label: 'Assign roles',
      description: 'The publisher can submit this version for review. The reviewer can approve it for the recipient’s catalog.',
      audience: { spaceName: space.spaceName, accountId: selectedRecipient.accountId, name: selectedRecipient.displayName },
      version: source,
    });
  }

  return (
    <form className="space-y-4" onSubmit={submit}>
      <p className="text-muted-foreground">Choose three different people. The recipient sees the summary once the reviewer approves this version.</p>
      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
        <div className="min-w-0 space-y-1">
          <label className="block font-medium" htmlFor={`${formId}-service`}>Service</label>
          <select id={`${formId}-service`} className={CONTROL_SELECT} disabled={disabled}
            value={source ? selectedSource : ''} onChange={(event) => setSource(event.target.value)} required>
            <option value="">Select a service</option>
            {sources.map((item) => {
              const sameName = sources.some((other) => item !== other && item.name === other.name && item.mode === other.mode);
              const label = `${item.name} · ${serviceModeLabel[item.mode]}`;
              return <option key={sourceKey(item)} value={sourceKey(item)}>{sameName ? `${label} · ${item.sourceRevision}` : label}</option>;
            })}
          </select>
        </div>
        <RoleSelect label="Publisher" members={space.members} value={publisher} onChange={setPublisher} disabled={disabled}
          exclude={[reviewerAccount, recipientAccount]} includeOwner />
        <RoleSelect label="Reviewer" members={space.members} value={reviewer} onChange={setReviewer} disabled={disabled}
          exclude={[publisherAccount, recipientAccount]} />
        <RoleSelect label="Recipient" members={space.members} value={recipient} onChange={setRecipient} disabled={disabled}
          exclude={[publisherAccount, reviewerAccount]} />
      </div>
      {source && <ServiceVersionDetails {...source} />}
      {!distinct && publisherAccount && reviewerAccount && recipientAccount && (
        <p role="alert" className="text-destructive">Choose a different account for each role.</p>
      )}
      <Button type="submit" className="min-h-10" disabled={disabled || !valid}>Assign roles</Button>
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
  const id = useId();
  const member = members.find(({ assignmentId }) => assignmentId === value);
  const selected = (includeOwner && value === OWNER) || Boolean(member);
  const selectedId = member?.displayName?.trim() ? member.accountId : undefined;

  return (
    <div className="min-w-0 space-y-1">
      <label className="block font-medium" htmlFor={id}>{label}</label>
      <select id={id} className={CONTROL_SELECT} value={selected ? value : ''} onChange={(event) => onChange(event.target.value)}
        disabled={disabled} required aria-describedby={selectedId ? `${id}-account` : undefined}>
        <option value="">Select an account</option>
        {includeOwner && <option value={OWNER}>You (Space owner)</option>}
        {members.map(({ assignmentId, accountId, displayName }) => (
          <option key={assignmentId} value={assignmentId} disabled={exclude.includes(accountId)}>
            {displayName?.trim() ? `${displayName.trim()} · ${accountId}` : accountId}
          </option>
        ))}
      </select>
      {selectedId && <p id={`${id}-account`} className="text-xs text-muted-foreground wrap-anywhere">Account ID <code>{selectedId}</code></p>}
    </div>
  );
}

export function ServiceVersionDetails({ mode, sourceRevision, profileRevision }: ServiceVersion) {
  return (
    <dl className="rounded-md border border-border bg-muted/35 px-3 py-2 text-xs space-y-2">
      <div className="space-y-0.5">
        <dt className="font-medium">Source version</dt>
        <dd className="font-mono text-muted-foreground wrap-anywhere">{sourceRevision}</dd>
      </div>
      {mode === 'localProfile' && profileRevision && (
        <div className="space-y-0.5">
          <dt className="font-medium">Profile version</dt>
          <dd className="font-mono text-muted-foreground wrap-anywhere">{profileRevision}</dd>
        </div>
      )}
    </dl>
  );
}

const WORK_ACTIONS = {
  submit: {
    label: 'Submit for review',
    title: 'Submit',
    description: 'The assigned reviewer will decide whether to list this version in the recipient’s catalog.',
  },
  approve: {
    label: 'Approve',
    title: 'Approve',
    description: 'This adds a summary to the recipient’s catalog. It does not verify the code or authorize tool use.',
  },
  reject: {
    label: 'Reject',
    title: 'Reject',
    description: 'This submission will be closed without adding the service to the recipient’s catalog.',
  },
  withdraw: {
    label: 'Withdraw',
    title: 'Withdraw',
    description: 'This closes the role assignment and removes its catalog entry if one exists.',
  },
};

export function SharedServiceWorkCard({ item, accountId, disabled, onConfirm }: WorkflowControls & { item: SharedServiceWork }) {
  const choices: SharedServiceAction[] = [];
  if (item.canSubmit) choices.push('submit');
  if (item.canDecide) choices.push('approve', 'reject');
  if (item.canWithdraw) choices.push('withdraw');

  const roles = [
    { label: 'Publisher', id: item.publisherId, name: item.publisherName },
    { label: 'Reviewer', id: item.reviewerId, name: item.reviewerName },
    { label: 'Recipient', id: item.recipientId, name: item.recipientName },
  ];

  return (
    <Card className="h-full">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-2">
          <h5 className="min-w-0 font-medium wrap-anywhere">{item.name}</h5>
          <Badge variant={item.status === 'approved' ? 'default' : 'outline'}>{WORK_STATUS[item.status]}</Badge>
        </div>
        <p className="text-muted-foreground wrap-anywhere">{item.spaceName} · {serviceModeLabel[item.mode]}</p>
      </CardHeader>
      <CardContent className="space-y-3">
        <dl className="space-y-1 text-sm">
          {roles.map(({ label, id, name }) => {
            const displayName = name?.trim();
            const self = id === accountId;
            return (
              <div key={label} className="grid grid-cols-[5rem_minmax(0,1fr)] gap-2">
                <dt className="text-muted-foreground">{label}</dt>
                <dd className="min-w-0 wrap-anywhere">
                  {displayName && <span className="block font-medium">{displayName}{self && ' (you)'}</span>}
                  {!displayName && self && <span className="block font-medium">You</span>}
                  <code className="block text-xs text-muted-foreground">{id}</code>
                </dd>
              </div>
            );
          })}
        </dl>
        <ServiceVersionDetails {...item} />
        {item.status === 'stale' && (
          <p className="text-muted-foreground">This review no longer applies to the current service or roles.</p>
        )}
        {choices.length > 0 && (
          <div className="flex flex-wrap gap-2 border-t border-border pt-3">
            {choices.map((action) => (
              <Button key={action} type="button" className="min-h-10" disabled={disabled}
                variant={action === 'submit' || action === 'approve' ? 'default' : 'outline'}
                onClick={() => onConfirm({
                  command: { action, id: item.id },
                  label: WORK_ACTIONS[action].label,
                  title: `${WORK_ACTIONS[action].title} ${item.name}?`,
                  description: WORK_ACTIONS[action].description,
                  audience: { spaceName: item.spaceName, accountId: item.recipientId, name: item.recipientName },
                  version: action === 'approve' || action === 'submit' ? item : undefined,
                })}>
                {WORK_ACTIONS[action].label}
              </Button>
            ))}
          </div>
        )}
      </CardContent>
    </Card>
  );
}
