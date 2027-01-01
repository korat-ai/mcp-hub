import { memo, useId, useState } from 'react';
import type { FormEvent } from 'react';
import { Button } from '@/components/ui/button';
import { Badge } from '@/components/ui/badge';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { useLocale, useMessages } from '@/i18n';
import { sharingMessages } from '@/i18n/sharing';
import type { SharingMessageKey } from '@/i18n/sharing';
import { api } from '@/lib/api';
import { formatTimestamp } from '@/lib/time';
import type { OrganizationSharingDto, SharingBinding, SharingInvitationDto, SharingOperationIdentity, SharingSpaceDto } from '@/types/api';
import { invitationIsExpired, normalizeAccountId, removalScopeForSpace, removalScopeKey } from './organizationSharing';
import type { ConfirmedRemoval } from './organizationSharing';
import { SharingRemovalHistory } from './SharingRemovalHistory';
import { SpaceBindingLabel } from './SpaceBindingLabel';

type SharingRecipient = { accountId: string; profileName?: string };

export interface SharingAction {
  run: (identity: SharingOperationIdentity) => Promise<void>;
  success: SharingMessageKey;
  onSuccess?: () => void;
  removal?: ConfirmedRemoval;
  confirmation?: { name: string; spaceId: string } & (
    | { kind: 'decline'; invitation: SharingInvitationDto }
    | { kind: 'disable' }
    | { kind: 'revoke' | 'withdraw'; recipient: SharingRecipient; invitationId: string }
  );
}

type Organizations = OrganizationSharingDto['organizations'];

const inputClass = 'w-full rounded-md border border-input bg-background px-3 py-2 text-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring disabled:opacity-50';

export function SpaceIdLabel({ spaceId }: { spaceId: string }) {
  const t = useMessages(sharingMessages);
  return <>{t.spaceId}: <bdi dir="ltr"><code>{spaceId}</code></bdi></>;
}

const assignmentCheckLabels = {
  matched: 'assignmentMatched',
  unconfirmed: 'assignmentUnconfirmed',
  reinvite: 'assignmentReinvite',
} as const;

type ValidatedAssignmentCheck = NonNullable<SharingInvitationDto['assignmentCheck']> & { checkedAtMs: number };

function validateAssignmentCheck(check: SharingInvitationDto['assignmentCheck']): ValidatedAssignmentCheck | undefined {
  const state = check?.state;
  const checkedAt = check?.checkedAt;
  if (state !== 'matched' && state !== 'unconfirmed' && state !== 'reinvite') return;
  if (typeof checkedAt !== 'string' || checkedAt.trim() !== checkedAt
    || !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|\+00:00)$/.test(checkedAt)) return;
  // Display seconds, preserving the original precision on the machine-readable element.
  const seconds = checkedAt.slice(0, 19);
  const date = new Date(seconds + 'Z');
  if (Number.isFinite(date.getTime()) && date.toISOString().startsWith(seconds)) {
    return { state, checkedAt, checkedAtMs: date.getTime() };
  }
}

const AssignmentCheckDetails = memo(function AssignmentCheckDetails({ state, checkedAt, checkedAtMs, id }: {
  id: string;
} & Partial<ValidatedAssignmentCheck>) {
  const t = useMessages(sharingMessages);
  const locale = useLocale();

  return (
    <div id={id} className="space-y-1 text-sm wrap-anywhere">
      <p className="font-medium">{state ? t[assignmentCheckLabels[state]] : t.assignmentCheckMissing}</p>
      {state && checkedAtMs !== undefined && (
        <p className="text-xs text-muted-foreground">
          {t.assignmentCheckedAt}{' '}
          <time dateTime={checkedAt}>{new Date(checkedAtMs).toLocaleString(locale, { timeZone: 'UTC' })} UTC</time>
        </p>
      )}
      {state !== 'matched' && (
        <p className="text-muted-foreground">{state === 'reinvite' ? t.assignmentReinviteNext : t.assignmentRefresh}</p>
      )}
    </div>
  );
});

export function InvitationDetails({ invitation, now, recipient, detailsId, assignmentCheckId, assignmentCheck }: {
  invitation: SharingInvitationDto;
  now: number;
  detailsId?: string;
  recipient?: SharingRecipient & { detailsId: string; spaceName: string };
  assignmentCheckId?: string;
  assignmentCheck?: ValidatedAssignmentCheck;
}) {
  const t = useMessages(sharingMessages);
  const accepted = invitation.status === 'accepted';
  const expired = invitationIsExpired(invitation, now);
  const expiresAt = invitation.expiresAt;

  return (
    <div className="min-w-0 space-y-1">
      <div className="flex flex-wrap items-center gap-2">
        {recipient ? (
          <div id={recipient.detailsId} className="min-w-0 space-y-1 wrap-anywhere">
            {recipient.profileName && (
              <p className="font-medium">
                <span className="sr-only">{t.recipientProfileName}:</span>{' '}<bdi>{recipient.profileName}</bdi>
              </p>
            )}
            <p className="text-xs text-muted-foreground">{t.recipientAccountId}: <code dir="ltr">{recipient.accountId}</code></p>
            <p className="text-xs text-muted-foreground">{t.recipientSpace}: <bdi>{recipient.spaceName}</bdi></p>
          </div>
        ) : (
          <div id={detailsId} className="min-w-0 space-y-1 wrap-anywhere">
            <p className="font-medium"><bdi>{invitation.spaceName}</bdi></p>{' '}
            <p className="text-xs text-muted-foreground"><SpaceIdLabel spaceId={invitation.spaceId} /></p>
          </div>
        )}
        <Badge variant={accepted ? 'default' : 'secondary'}>
          {accepted ? (recipient ? t.accepted : t.activeAssignment) : expired ? t.expired : t.pending}
        </Badge>
      </div>
      {!recipient && <p className="break-words text-xs text-muted-foreground">{invitation.organizationName}</p>}
      {accepted && recipient && assignmentCheckId && (
        <AssignmentCheckDetails id={assignmentCheckId} {...assignmentCheck} />
      )}
      {!accepted && expiresAt && Number.isFinite(Date.parse(expiresAt)) && (
        <p className="text-xs text-muted-foreground">
          {expired ? t.expiredOn : t.expires} <time dateTime={expiresAt}>{formatTimestamp(expiresAt)}</time>
        </p>
      )}
    </div>
  );
}

function OrganizationIdLabel({ organizationId, id }: { organizationId: string; id?: string }) {
  const t = useMessages(sharingMessages);
  return (
    <p id={id} className="wrap-anywhere text-xs text-muted-foreground">
      {t.organizationId}: <bdi dir="ltr"><code>{organizationId}</code></bdi>
    </p>
  );
}

function EnableSharingForm({ spaceId, organizations, disabled, onAction }: {
  spaceId: string;
  organizations: Organizations;
  disabled: boolean;
  onAction: (action: SharingAction) => void;
}) {
  const t = useMessages(sharingMessages);
  const controlId = useId();
  const initialChoice = organizations.length > 0 ? '' : 'new';
  const [organization, setOrganization] = useState(initialChoice);
  const [name, setName] = useState('');
  const creating = organization === 'new';
  const selected = organizations.some(({ id }) => id === organization);
  const showIds = organizations.length > 1;
  const descriptionId = showIds && selected ? `${controlId}-org-id` : undefined;
  const valid = creating ? Boolean(name.trim()) : selected;

  // A refreshed list can lose the selected option without remounting this form.
  // Reset explicitly so the browser cannot display a different organization.
  if (!creating && !selected && organization !== initialChoice) {
    setOrganization(initialChoice);
    setName('');
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!valid || disabled) return;

    const choice = creating ? { organizationName: name.trim() } : { organizationId: organization };
    onAction({
      run: (identity) => api.organizationSharing.enable(spaceId, { ...identity, ...choice }),
      success: 'sharingEnabled',
    });
  }

  return (
    <form className="space-y-3" onSubmit={submit}>
      {organizations.length > 0 && (
        <div className="max-w-sm space-y-1.5">
          <label className="block font-medium" htmlFor={`${controlId}-org`}>{t.organization}</label>
          <select id={`${controlId}-org`} value={organization} onChange={(e) => setOrganization(e.target.value)}
            aria-describedby={descriptionId} className={inputClass} disabled={disabled} required>
            <option value="" disabled>{t.selectOrganization}</option>
            {organizations.map(({ id, name }) => (
              <option key={id} value={id}>{showIds ? `${name} · ${id}` : name}</option>
            ))}
            <option value="new">{t.createOrganization}</option>
          </select>
          {descriptionId && <OrganizationIdLabel id={descriptionId} organizationId={organization} />}
        </div>
      )}
      {creating && (
        <div className="max-w-sm space-y-1.5">
          <label className="block font-medium" htmlFor={`${controlId}-name`}>{t.organizationName}</label>
          <input id={`${controlId}-name`} type="text" value={name} onChange={(e) => setName(e.target.value)}
            className={inputClass} disabled={disabled} maxLength={100} required />
        </div>
      )}
      <Button type="submit" disabled={disabled || !valid}>{t.enableSharing}</Button>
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
  const t = useMessages(sharingMessages);
  const controlId = useId();
  const [value, setValue] = useState('');
  const [error, setError] = useState<'invalidRecipient' | 'cannotInviteSelf'>();

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (disabled) return;

    const recipientId = normalizeAccountId(value);
    if (!recipientId || recipientId === '00000000-0000-0000-0000-000000000000') {
      setError('invalidRecipient');
      return;
    }
    if (recipientId === normalizeAccountId(accountId)) {
      setError('cannotInviteSelf');
      return;
    }

    setError(undefined);
    onAction({
      run: (identity) => api.organizationSharing.invite(spaceId, { ...identity, ...binding, recipientId }),
      success: 'invitationSent',
      onSuccess: () => setValue(''),
    });
  }

  return (
    <form className="space-y-1.5" onSubmit={submit}>
      <label className="block font-medium" htmlFor={controlId}>{t.colleagueAccountId}</label>
      <div className="flex flex-wrap items-start gap-2">
        <input id={controlId} type="text" value={value} onChange={(e) => {
          setValue(e.target.value);
          setError(undefined);
        }} className={`${inputClass} max-w-sm font-mono`} disabled={disabled} required
          autoComplete="off" autoCapitalize="none" spellCheck={false}
          aria-invalid={Boolean(error)} aria-describedby={`${controlId}-hint${error ? ` ${controlId}-error` : ''}`} />
        <Button type="submit" disabled={disabled || !value.trim()}>{t.sendInvitation}</Button>
      </div>
      <p id={`${controlId}-hint`} className="text-xs text-muted-foreground">{t.invitationDuration}</p>
      {error && <p id={`${controlId}-error`} role="alert" className="text-xs text-destructive">{t[error]}</p>}
    </form>
  );
}

export function SharingSpaceCard({ space, accountId, organizations, invitations, now, disabled, onAction,
  openHistory, historyRevision, confirmedRemoval, resultRequest, onHistoryChange }: {
  space: SharingSpaceDto;
  accountId: string;
  organizations: Organizations;
  invitations: SharingInvitationDto[];
  now: number;
  disabled: boolean;
  onAction: (action: SharingAction, trigger?: HTMLElement) => void;
  openHistory: string | null;
  historyRevision: number;
  confirmedRemoval?: ConfirmedRemoval;
  resultRequest?: number;
  onHistoryChange: (key: string | null) => void;
}) {
  const t = useMessages(sharingMessages);
  const controlId = useId();
  const spaceNameId = `${controlId}-space-name`;
  const spaceIdentityId = `${controlId}-space-id`;
  const disableActionId = `${controlId}-disable`;
  const organization = organizations.find(({ id }) => id === space.organizationId);
  const binding = space.organizationId && space.bindingId
    ? { organizationId: space.organizationId, bindingId: space.bindingId }
    : undefined;
  const canManage = Boolean(organization || space.needsReset);
  const liveAssignments = invitations.some((invitation) => !invitationIsExpired(invitation, now));
  const removalScope = removalScopeForSpace(accountId, organizations, space);
  const historyKey = removalScope ? JSON.stringify(removalScopeKey(removalScope)) : null;
  const confirmedAssignmentId = confirmedRemoval?.scopeKey === historyKey ? confirmedRemoval.assignmentId : undefined;

  return (
    <Card>
      <CardHeader>
        <h5 id={spaceNameId} className="wrap-anywhere font-semibold"><bdi>{space.name}</bdi></h5>
        <p id={spaceIdentityId} className="wrap-anywhere text-xs text-muted-foreground">
          <SpaceIdLabel spaceId={space.spaceId} />
        </p>
        {organization && binding && !space.needsReset && <SpaceBindingLabel bindingId={binding.bindingId} />}
        <p className="wrap-anywhere text-muted-foreground">
          {organization ? <bdi>{organization.name}</bdi> : (space.organizationId ? t.organizationSharing : t.sharingOff)}
        </p>
        {organizations.length > 1 && organization && binding && !space.needsReset && (
          <OrganizationIdLabel organizationId={organization.id} />
        )}
      </CardHeader>
      <CardContent className="space-y-4">
        {!space.organizationId ? (
          <EnableSharingForm spaceId={space.spaceId} organizations={organizations} disabled={disabled} onAction={onAction} />
        ) : space.needsReset ? (
          <div className="space-y-1 rounded-md bg-muted/65 px-3 py-2">
            <p className="font-medium">{t.sharingSuspended}</p>
            <p className="text-muted-foreground">
              {t.sharingSuspendedDescription}
            </p>
          </div>
        ) : organization && binding ? (
          <InviteForm spaceId={space.spaceId} accountId={accountId} binding={binding} disabled={disabled} onAction={onAction} />
        ) : <p className="text-muted-foreground">{t.adminCanManage}</p>}

        {space.organizationId && (invitations.length === 0 ? (
          <p className="border-t border-border pt-4 text-muted-foreground">{t.noSpaceInvitations}</p>
        ) : (
          <ul className="divide-y divide-border border-t border-border">
            {invitations.map((invitation) => {
              const accepted = invitation.status === 'accepted';
              const canViewDetails = accepted && binding && organization && !space.needsReset
                && invitation.spaceId === space.spaceId && invitation.organizationId === space.organizationId;
              const assignmentCheck = canViewDetails ? validateAssignmentCheck(invitation.assignmentCheck) : undefined;
              const canViewName = canViewDetails && (invitation.assignmentCheck == null || assignmentCheck?.state === 'matched');
              const recipient: SharingRecipient = {
                accountId: invitation.recipientId,
                profileName: canViewName && typeof invitation.recipientName === 'string'
                  ? invitation.recipientName.trim() || undefined
                  : undefined,
              };
              const actionId = `${controlId}-${invitation.id}-action`;
              const detailsId = `${controlId}-${invitation.id}-recipient`;
              const assignmentCheckId = canViewDetails ? `${controlId}-${invitation.id}-assignment-check` : undefined;
              return (
                <li key={invitation.id} className="flex flex-wrap items-center justify-between gap-3 py-3 last:pb-0">
                  <InvitationDetails invitation={invitation} now={now} assignmentCheckId={assignmentCheckId}
                    assignmentCheck={assignmentCheck} recipient={{ ...recipient, detailsId, spaceName: space.name }} />
                  {canManage && (
                    <Button variant="outline" size="sm" disabled={disabled}
                      aria-labelledby={`${actionId} ${detailsId} ${spaceIdentityId}`}
                      aria-describedby={assignmentCheckId}
                      onClick={(event) => onAction({
                        run: (identity) => api.organizationSharing.respond(invitation.id, 'revoke', identity),
                        success: accepted ? 'assignmentRevoked' : 'invitationRevoked',
                        removal: historyKey && invitation.organizationId === space.organizationId
                          ? { scopeKey: historyKey, assignmentId: invitation.id } : undefined,
                        confirmation: {
                          kind: accepted ? 'revoke' : 'withdraw', name: space.name, spaceId: space.spaceId,
                          recipient, invitationId: invitation.id,
                        },
                      }, event.currentTarget)}>
                      <span id={actionId}>{accepted ? t.revokeAssignment : t.withdrawInvitation}</span>
                    </Button>
                  )}
                </li>
              );
            })}
          </ul>
        ))}

        {removalScope && (
          <SharingRemovalHistory scope={removalScope} open={openHistory === historyKey} revision={historyRevision}
            confirmedAssignmentId={confirmedAssignmentId} resultRequest={confirmedAssignmentId ? resultRequest : undefined}
            onOpenChange={(open) => onHistoryChange(open ? historyKey : null)} />
        )}

        {canManage && binding && (
          <div className="space-y-2 border-t border-border pt-4">
            {liveAssignments && <p className="text-xs text-muted-foreground">{t.mustClearAssignments}</p>}
            <Button variant="outline" size="sm" disabled={disabled || liveAssignments}
              aria-labelledby={`${disableActionId} ${spaceNameId} ${spaceIdentityId}`}
              onClick={(event) => onAction({
                run: (identity) => api.organizationSharing.disable(space.spaceId, { ...identity, ...binding }),
                success: 'sharingDisabled',
                confirmation: { kind: 'disable', name: space.name, spaceId: space.spaceId },
              }, event.currentTarget)}>
              <span id={disableActionId}>{t.disableSharing}</span>
            </Button>
          </div>
        )}
      </CardContent>
    </Card>
  );
}
