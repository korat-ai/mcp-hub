import { useId, useState } from 'react';
import type { FormEvent } from 'react';
import { Button } from '@/components/ui/button';
import { Badge } from '@/components/ui/badge';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { api } from '@/lib/api';
import { formatTimestamp } from '@/lib/time';
import type { OrganizationSharingDto, SharingBinding, SharingInvitationDto, SharingOperationIdentity, SharingSpaceDto } from '@/types/api';
import { invitationIsExpired, normalizeAccountId } from './organizationSharing';

export interface SharingAction {
  run: (identity: SharingOperationIdentity) => Promise<void>;
  success: string;
  onSuccess?: () => void;
  confirmation?: { title: string; description: string; label: string };
}

type Organizations = OrganizationSharingDto['organizations'];

const inputClass = 'w-full rounded-md border border-input bg-background px-3 py-2 text-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring disabled:opacity-50';

export function InvitationDetails({ invitation, now, sent = false }: {
  invitation: SharingInvitationDto;
  now: number;
  sent?: boolean;
}) {
  const accepted = invitation.status === 'accepted';
  const expired = invitationIsExpired(invitation, now);
  const expiresAt = invitation.expiresAt;

  return (
    <div className="min-w-0 space-y-1">
      <div className="flex flex-wrap items-center gap-2">
        {sent ? <code className="min-w-0 break-all text-xs">{invitation.recipientId}</code> : (
          <p className="break-words font-medium">{invitation.spaceName}</p>
        )}
        <Badge variant={accepted ? 'default' : 'secondary'}>
          {accepted ? (sent ? 'Accepted' : 'Active assignment') : expired ? 'Expired' : 'Pending'}
        </Badge>
      </div>
      {!sent && <p className="break-words text-xs text-muted-foreground">{invitation.organizationName}</p>}
      {!accepted && expiresAt && Number.isFinite(Date.parse(expiresAt)) && (
        <p className="text-xs text-muted-foreground">
          {expired ? 'Expired on' : 'Expires'} <time dateTime={expiresAt}>{formatTimestamp(expiresAt)}</time>
        </p>
      )}
    </div>
  );
}

function EnableSharingForm({ spaceId, organizations, disabled, onAction }: {
  spaceId: string;
  organizations: Organizations;
  disabled: boolean;
  onAction: (action: SharingAction) => void;
}) {
  const controlId = useId();
  const [organization, setOrganization] = useState(organizations.length > 0 ? '' : 'new');
  const [name, setName] = useState('');
  const creating = organization === 'new';
  const selected = organizations.some(({ id }) => id === organization);
  const valid = creating ? Boolean(name.trim()) : selected;

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!valid || disabled) return;

    const choice = creating ? { organizationName: name.trim() } : { organizationId: organization };
    onAction({
      run: (identity) => api.organizationSharing.enable(spaceId, { ...identity, ...choice }),
      success: 'Sharing enabled for this Space.',
    });
  }

  return (
    <form className="space-y-3" onSubmit={submit}>
      {organizations.length > 0 && (
        <div className="max-w-sm space-y-1.5">
          <label className="block font-medium" htmlFor={`${controlId}-org`}>Organization</label>
          <select id={`${controlId}-org`} value={organization} onChange={(e) => setOrganization(e.target.value)}
            className={inputClass} disabled={disabled} required>
            <option value="" disabled>Select an organization</option>
            {organizations.map(({ id, name }) => <option key={id} value={id}>{name}</option>)}
            <option value="new">Create an organization</option>
          </select>
        </div>
      )}
      {creating && (
        <div className="max-w-sm space-y-1.5">
          <label className="block font-medium" htmlFor={`${controlId}-name`}>Organization name</label>
          <input id={`${controlId}-name`} type="text" value={name} onChange={(e) => setName(e.target.value)}
            className={inputClass} disabled={disabled} maxLength={100} required />
        </div>
      )}
      <Button type="submit" disabled={disabled || !valid}>Enable sharing</Button>
    </form>
  );
}

function InviteForm({ spaceId, accountId, binding, disabled, onAction }: {
  spaceId: string;
  accountId: string;
  binding: SharingBinding;
  disabled: boolean;
  onAction: (action: SharingAction) => void;
}) {
  const controlId = useId();
  const [value, setValue] = useState('');
  const [error, setError] = useState('');

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (disabled) return;

    const recipientId = normalizeAccountId(value);
    if (!recipientId || recipientId === '00000000-0000-0000-0000-000000000000') {
      setError('Enter the account ID your colleague shared with you.');
      return;
    }
    if (recipientId === normalizeAccountId(accountId)) {
      setError('Enter your colleague’s account ID.');
      return;
    }

    setError('');
    onAction({
      run: (identity) => api.organizationSharing.invite(spaceId, { ...identity, ...binding, recipientId }),
      success: 'Invitation sent. Your colleague can accept it under Account → Team sharing.',
      onSuccess: () => setValue(''),
    });
  }

  return (
    <form className="space-y-1.5" onSubmit={submit}>
      <label className="block font-medium" htmlFor={controlId}>Colleague’s account ID</label>
      <div className="flex flex-wrap items-start gap-2">
        <input id={controlId} type="text" value={value} onChange={(e) => {
          setValue(e.target.value);
          setError('');
        }} className={`${inputClass} max-w-sm font-mono`} disabled={disabled} required
          autoComplete="off" autoCapitalize="none" spellCheck={false}
          aria-invalid={Boolean(error)} aria-describedby={`${controlId}-hint${error ? ` ${controlId}-error` : ''}`} />
        <Button type="submit" disabled={disabled || !value.trim()}>Send invitation</Button>
      </div>
      <p id={`${controlId}-hint`} className="text-xs text-muted-foreground">The invitation expires in 7 days.</p>
      {error && <p id={`${controlId}-error`} role="alert" className="text-xs text-destructive">{error}</p>}
    </form>
  );
}

export function SharingSpaceCard({ space, accountId, organizations, invitations, now, disabled, onAction }: {
  space: SharingSpaceDto;
  accountId: string;
  organizations: Organizations;
  invitations: SharingInvitationDto[];
  now: number;
  disabled: boolean;
  onAction: (action: SharingAction) => void;
}) {
  const organization = organizations.find(({ id }) => id === space.organizationId);
  const binding = space.organizationId && space.bindingId
    ? { organizationId: space.organizationId, bindingId: space.bindingId }
    : undefined;
  const canManage = Boolean(organization || space.needsReset);
  const liveAssignments = invitations.some((invitation) => !invitationIsExpired(invitation, now));

  return (
    <Card>
      <CardHeader>
        <h5 className="break-words font-semibold">{space.name}</h5>
        <p className="break-words text-muted-foreground">
          {organization?.name ?? (space.organizationId ? 'Organization sharing' : 'Sharing is off.')}
        </p>
      </CardHeader>
      <CardContent className="space-y-4">
        {!space.organizationId ? (
          <EnableSharingForm spaceId={space.spaceId} organizations={organizations} disabled={disabled} onAction={onAction} />
        ) : space.needsReset ? (
          <div className="space-y-1 rounded-md bg-muted/65 px-3 py-2">
            <p className="font-medium">Sharing suspended</p>
            <p className="text-muted-foreground">
              An account or role change suspended sharing. Clear invitations and assignments, then turn sharing off before enabling it again.
            </p>
          </div>
        ) : organization && binding ? (
          <InviteForm spaceId={space.spaceId} accountId={accountId} binding={binding} disabled={disabled} onAction={onAction} />
        ) : <p className="text-muted-foreground">An organization administrator can manage sharing for this Space.</p>}

        {space.organizationId && (invitations.length === 0 ? (
          <p className="border-t border-border pt-4 text-muted-foreground">No invitations or assignments for this Space.</p>
        ) : (
          <ul className="divide-y divide-border border-t border-border">
            {invitations.map((invitation) => (
              <li key={invitation.id} className="flex flex-wrap items-center justify-between gap-3 py-3 last:pb-0">
                <InvitationDetails invitation={invitation} now={now} sent />
                {canManage && (
                  <Button variant="outline" size="sm" disabled={disabled} onClick={() => onAction({
                    run: (identity) => api.organizationSharing.respond(invitation.id, 'revoke', identity),
                    success: invitation.status === 'accepted'
                      ? 'Space assignment revoked.'
                      : 'Invitation and any resulting Space assignment revoked.',
                    confirmation: invitation.status === 'accepted' ? {
                      title: `Revoke this colleague’s assignment to ${space.name}?`,
                      description: 'This removes the colleague’s assignment to this Space.',
                      label: 'Revoke assignment',
                    } : {
                      title: `Withdraw this invitation to ${space.name}?`,
                      description: 'If the colleague accepts before withdrawal completes, their assignment to this Space will also be revoked.',
                      label: 'Withdraw invitation',
                    },
                  })}>{invitation.status === 'accepted' ? 'Revoke assignment' : 'Withdraw invitation'}</Button>
                )}
              </li>
            ))}
          </ul>
        ))}

        {canManage && binding && (
          <div className="space-y-2 border-t border-border pt-4">
            {liveAssignments && <p className="text-xs text-muted-foreground">Withdraw pending invitations and revoke active assignments to turn off sharing.</p>}
            <Button variant="outline" size="sm" disabled={disabled || liveAssignments} onClick={() => onAction({
              run: (identity) => api.organizationSharing.disable(space.spaceId, { ...identity, ...binding }),
              success: 'Sharing turned off for this Space.',
              confirmation: {
                title: `Turn off sharing for ${space.name}?`,
                description: 'You can enable sharing for this Space again later.',
                label: 'Turn off sharing',
              },
            })}>Turn off sharing</Button>
          </div>
        )}
      </CardContent>
    </Card>
  );
}
