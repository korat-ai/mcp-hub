import { useId, useLayoutEffect, useRef, useState } from 'react';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { useMessages } from '@/i18n';
import { employeeAccessMessages } from '@/i18n/employeeAccess';
import { api, ApiError } from '@/lib/api';
import type { EmployeeAccessDto, EmployeeAccessScope, OrganizationSharingDto } from '@/types/api';
import { normalizeAccountId } from './organizationSharing';

const inputClass = 'w-full min-w-0 rounded-md border border-input bg-background px-3 py-2 text-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring disabled:opacity-50';

type Feedback = 'unavailable' | 'changed' | 'rejected' | 'uncertain' | 'updated';
type ActionRun = { controller: AbortController; phase: 'read' | 'preflight' | 'write' };

function canResume(details: EmployeeAccessDto) {
  return details.directoryState === 'local' || details.directoryState === 'current';
}

function sameScope(details: EmployeeAccessDto, scope: EmployeeAccessScope) {
  return normalizeAccountId(details.accountId) === normalizeAccountId(scope.accountId)
    && normalizeAccountId(details.organizationId) === scope.organizationId
    && normalizeAccountId(details.memberId) === scope.memberId;
}

async function readAccess(scope: EmployeeAccessScope, signal: AbortSignal) {
  const details = await api.organizationSharing.employeeAccess.read(scope, signal);
  if (!details || typeof details.accountId !== 'string' || typeof details.organizationId !== 'string'
    || typeof details.memberId !== 'string' || !sameScope(details, scope)
    || typeof details.organizationName !== 'string' || !details.organizationName.trim()
    || (details.memberName !== null && typeof details.memberName !== 'string')
    || typeof details.version !== 'string' || !details.version
    || typeof details.paused !== 'boolean'
    || !['local', 'current', 'stale', 'suspended'].includes(details.directoryState)) {
    throw new Error('Invalid employee access response');
  }
  return details;
}

function sameDecision(previous: EmployeeAccessDto, latest: EmployeeAccessDto) {
  return previous.version === latest.version && previous.paused === latest.paused
    && previous.directoryState === latest.directoryState
    && previous.memberName === latest.memberName && previous.organizationName === latest.organizationName;
}

function TargetDetails({ details }: { details: EmployeeAccessDto }) {
  const t = useMessages(employeeAccessMessages);
  return (
    <span className="block min-w-0 space-y-0.5 break-words text-left leading-snug">
      <span className="block font-medium text-foreground"><bdi>{details.organizationName}</bdi></span>
      <span className="block text-xs">{t.organizationId} <code className="break-all" dir="ltr">{details.organizationId}</code></span>
      {details.memberName && <span className="block font-medium text-foreground"><bdi>{details.memberName}</bdi></span>}
      <span className="block text-xs">{t.employeeAccountId} <code className="break-all" dir="ltr">{details.memberId}</code></span>
    </span>
  );
}

function AccessState({ details }: { details: EmployeeAccessDto }) {
  const t = useMessages(employeeAccessMessages);
  return (
    <span className="block min-w-0 space-y-0.5 break-words leading-snug">
      <span className="block font-semibold text-foreground">{details.paused ? t.paused : t.notPaused}</span>
      <span className={canResume(details) ? 'block text-muted-foreground' : 'block font-medium text-amber-700 dark:text-amber-400'}>
        {t[details.directoryState]}
      </span>
    </span>
  );
}

export function EmployeeAccessSection({ overview, visible, refresh, onSignInRequired }: {
  overview: OrganizationSharingDto;
  visible: boolean;
  refresh: () => Promise<unknown>;
  onSignInRequired: (status: 401 | 403) => void;
}) {
  // Key the control by profile even when reused outside the account layout.
  return <EmployeeAccessControl key={overview.accountId} overview={overview} visible={visible} refresh={refresh} onSignInRequired={onSignInRequired} />;
}

function EmployeeAccessControl({ overview, visible, refresh, onSignInRequired }: {
  overview: OrganizationSharingDto;
  visible: boolean;
  refresh: () => Promise<unknown>;
  onSignInRequired: (status: 401 | 403) => void;
}) {
  const t = useMessages(employeeAccessMessages);
  const id = useId();
  const organizations = overview.organizations;
  const [organizationId, setOrganizationId] = useState(organizations.length === 1 ? organizations[0].id : '');
  const [memberInput, setMemberInput] = useState('');
  const [details, setDetails] = useState<EmployeeAccessDto>();
  const [confirmation, setConfirmation] = useState<EmployeeAccessDto>();
  const [busy, setBusy] = useState<'checking' | 'updating'>();
  const [feedback, setFeedback] = useState<Feedback>();
  const active = useRef<ActionRun | undefined>(undefined);
  const organization = organizations.find((org) => org.id === organizationId);
  const memberId = normalizeAccountId(memberInput);
  const accountId = normalizeAccountId(overview.accountId);
  const normalizedOrgId = normalizeAccountId(organizationId);
  const scope = accountId && normalizedOrgId && organization && memberId
    ? { accountId, organizationId: normalizedOrgId, memberId }
    : undefined;

  function clearTarget() {
    active.current?.controller.abort();
    active.current = undefined;
    setDetails(undefined);
    setConfirmation(undefined);
    setFeedback(undefined);
    setBusy(undefined);
  }

  const [previousContext, setPreviousContext] = useState({ overview, visible });
  const contextChanged = previousContext.overview !== overview || previousContext.visible !== visible;
  const organizationRemoved = !organization && Boolean(organizationId);
  if (contextChanged || organizationRemoved) {
    // Reset derived view state before rendering the new context. A submitted
    // command keeps its reconciliation state through its own overview refresh.
    if (contextChanged) setPreviousContext({ overview, visible });
    if (organizationRemoved || ((!visible || previousContext.overview !== overview) && busy !== 'updating')) {
      setDetails(undefined);
      setConfirmation(undefined);
      setFeedback(undefined);
      setBusy(undefined);
    }
    if (organizationRemoved) {
      setOrganizationId('');
      setMemberInput('');
    }
  }

  const previousOverview = useRef(overview);
  useLayoutEffect(() => {
    // Abort external work at commit time. A removed organization invalidates
    // even an ongoing reconciliation; other refreshes retain a submitted write.
    if (active.current && (!organization ||
      ((!visible || previousOverview.current !== overview) && active.current.phase !== 'write'))) {
      active.current.controller.abort();
      active.current = undefined;
    }
    previousOverview.current = overview;
  }, [visible, overview, organization]);

  useLayoutEffect(() => () => {
    active.current?.controller.abort();
    active.current = undefined;
  }, []);

  function reportAuthFailure(error: unknown) {
    if (!(error instanceof ApiError) || (error.status !== 401 && error.status !== 403)) return false;
    onSignInRequired(error.status);
    return true;
  }

  async function check() {
    if (!scope || !visible || active.current || scope.memberId === scope.accountId) return;
    clearTarget();
    const run: ActionRun = { controller: new AbortController(), phase: 'read' };
    active.current = run;
    setBusy('checking');
    try {
      const result = await readAccess(scope, run.controller.signal);
      if (active.current === run) setDetails(result);
    } catch (error) {
      if (active.current === run && !reportAuthFailure(error)) setFeedback('unavailable');
    } finally {
      if (active.current === run) {
        active.current = undefined;
        setBusy(undefined);
      }
    }
  }

  async function confirm() {
    if (!visible || !scope || !confirmation || active.current || (confirmation.paused && !canResume(confirmation))) return;
    const run: ActionRun = { controller: new AbortController(), phase: 'preflight' };
    active.current = run;
    const original = confirmation;
    const action = original.paused ? 'resume' : 'pause';
    setConfirmation(undefined);
    setDetails(undefined);
    setFeedback(undefined);
    setBusy('checking');
    try {
      const latest = await readAccess(scope, run.controller.signal);
      if (active.current !== run) return;
      if (!sameDecision(original, latest)) {
        setDetails(latest);
        setFeedback('changed');
        return;
      }

      run.phase = 'write';
      setBusy('updating');
      let result: Feedback = 'updated';
      try {
        await api.organizationSharing.employeeAccess.update(scope, action, {
          accountId: scope.accountId, operationId: crypto.randomUUID(), version: latest.version,
        });
      } catch (error) {
        if (active.current === run && reportAuthFailure(error)) return;
        result = error instanceof ApiError && [400, 404, 409].includes(error.status)
          ? 'rejected' : 'uncertain';
      }

      // A failed response can follow a committed write. Always reconcile through a
      // fresh read and refresh invitations, including when the command was rejected.
      if (active.current !== run) return;
      try {
        await refresh();
      } catch {
        // The independent access lookup may still succeed.
      }
      if (active.current !== run) return;
      try {
        const reconciled = await readAccess(scope, run.controller.signal);
        if (active.current !== run) return;
        setDetails(reconciled);
        setFeedback(result === 'updated' && reconciled.paused !== (action === 'pause') ? 'uncertain' : result);
      } catch (error) {
        if (active.current === run && !reportAuthFailure(error)) setFeedback(result === 'rejected' ? 'rejected' : 'uncertain');
      }
    } catch (error) {
      if (active.current === run && !reportAuthFailure(error)) setFeedback('unavailable');
    } finally {
      if (active.current === run) {
        active.current = undefined;
        setBusy(undefined);
      }
    }
  }

  if (!visible || organizations.length === 0) return null;

  const invitedMembers = new Map<string, string>();
  for (const invite of overview.sent) {
    const candidate = normalizeAccountId(invite.recipientId);
    if (normalizeAccountId(invite.organizationId) === normalizedOrgId && candidate && candidate !== accountId) {
      const name = invite.recipientName || invitedMembers.get(candidate) || '';
      invitedMembers.set(candidate, name);
    }
  }

  const updating = busy === 'updating';
  const actionBlocked = Boolean(details?.paused && !canResume(details));

  return (
    <Card className="min-w-0">
      <CardHeader>
        <h4 className="font-semibold">{t.title}</h4>
        <p className="text-muted-foreground">{t.intro}</p>
      </CardHeader>
      <CardContent className="min-w-0 space-y-3">
        <div className="min-w-0 space-y-1">
          <label htmlFor={`${id}-organization`} className="font-medium">{t.organization}</label>
          <select id={`${id}-organization`} className={inputClass} value={organization?.id ?? ''} disabled={updating}
            onChange={(event) => {
              clearTarget();
              setOrganizationId(event.target.value);
              setMemberInput('');
            }}>
            <option value="" disabled>{t.selectOrganization}</option>
            {organizations.map(({ id, name }) => <option value={id} key={id}>{name} · {id}</option>)}
          </select>
          {organization && <p className="break-words text-xs text-muted-foreground">
            {organization.name} · <code className="break-all" dir="ltr">{organization.id}</code>
          </p>}
        </div>
        {invitedMembers.size > 0 && (
          <div className="min-w-0 space-y-1">
            <label htmlFor={`${id}-invite`} className="font-medium">{t.fromInvitations}</label>
            <select id={`${id}-invite`} className={inputClass} disabled={updating}
              value={memberId && invitedMembers.has(memberId) ? memberId : ''}
              onChange={(event) => {
                clearTarget();
                setMemberInput(event.target.value);
              }}>
              <option value="">{t.selectEmployee}</option>
              {Array.from(invitedMembers, ([id, name]) => <option value={id} key={id}>{name ? `${name} · ${id}` : id}</option>)}
            </select>
          </div>
        )}
        <form className="min-w-0 space-y-2" onSubmit={(event) => { event.preventDefault(); void check(); }}>
          <div className="space-y-1">
            <label className="font-medium" htmlFor={`${id}-member`}>{t.employeeAccountId}</label>
            <input id={`${id}-member`} className={`${inputClass} font-mono`} value={memberInput}
              autoComplete="off" spellCheck={false} disabled={!organization || updating} onChange={(event) => {
                clearTarget();
                setMemberInput(event.target.value);
              }} />
          </div>
          <Button type="submit" variant="outline" className="min-h-10 whitespace-normal" disabled={!scope || Boolean(busy) || scope.memberId === scope.accountId}>{t.check}</Button>
        </form>
        {busy && <p role="status" className="text-muted-foreground">{t[busy]}</p>}
        {feedback && <p role={feedback === 'updated' ? 'status' : 'alert'}
          className={feedback === 'updated' ? 'text-foreground' : 'text-muted-foreground'}>{t[feedback]}</p>}
        {details && (
          <div className="min-w-0 space-y-2 rounded-md border border-border p-3">
            <TargetDetails details={details} />
            <AccessState details={details} />
            {actionBlocked && <p className="text-muted-foreground">{t.resumeBlocked}</p>}
            <Button type="button" size="sm" variant={details.paused ? 'outline' : 'destructive'}
              className="h-auto min-h-10 whitespace-normal" disabled={actionBlocked || Boolean(busy)}
              onClick={() => setConfirmation(details)}>{details.paused ? t.resume : t.pause}</Button>
          </div>
        )}
        {confirmation && (
          <ConfirmDialog open onOpenChange={(open) => { if (!open) setConfirmation(undefined); }}
            title={confirmation.paused ? t.confirmResume : t.confirmPause}
            destructive={!confirmation.paused}
            focusTitleOnOpen
            description={<>
              <span className="block leading-snug">{confirmation.paused ? t.resumeImpact : t.pauseImpact}</span>
              <span className="mt-2 block space-y-1.5 rounded-md border border-border p-2 text-xs">
                <TargetDetails details={confirmation} />
                <AccessState details={confirmation} />
              </span>
            </>}
            confirmLabel={confirmation.paused ? t.resume : t.pause}
            onConfirm={() => void confirm()} />
        )}
      </CardContent>
    </Card>
  );
}
