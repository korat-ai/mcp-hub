import { useCallback, useId, useLayoutEffect, useRef, useState } from 'react';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { useMessages } from '@/i18n';
import { employeeAccessMessages } from '@/i18n/employeeAccess';
import { api, ApiError } from '@/lib/api';
import type { DirectoryMembershipEntry, DirectoryMembershipPage, EmployeeAccessDto, EmployeeAccessScope, EmployeePublicationImpactDto, OrganizationSharingDto } from '@/types/api';
import { normalizeAccountId } from './organizationSharing';
import { EmployeeDirectoryMembership } from './EmployeeDirectoryMembership';

const inputClass = 'w-full min-w-0 rounded-md border border-input bg-background px-3 py-2 text-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring disabled:opacity-50';

type Feedback = 'unavailable' | 'changed' | 'rejected' | 'uncertain' | 'updated' | 'membershipExpired' | 'membershipChanged';
type ActionRun = { controller: AbortController; phase: 'read' | 'preflight' | 'write' };

const directoryPageSize = 32;

function utcInstant(value: unknown): number {
  if (typeof value !== 'string' || !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|\+00:00)$/.test(value)) return NaN;
  const timestamp = Date.parse(value);
  // Date.parse accepts some impossible calendar dates; require a real UTC instant.
  return Number.isFinite(timestamp) && new Date(timestamp).toISOString().slice(0, 19) === value.slice(0, 19)
    ? timestamp : NaN;
}

function validPageEntries(entries: DirectoryMembershipEntry[], count: number, offset: number) {
  return Number.isSafeInteger(count) && count >= 0 && Array.isArray(entries)
    && entries.length === Math.min(directoryPageSize, Math.max(0, count - offset))
    && entries.every(entry => entry && typeof entry.id === 'string' && normalizeAccountId(entry.id) === entry.id
      && entry.id !== '00000000-0000-0000-0000-000000000000'
      && (entry.name === null || (typeof entry.name === 'string' && Boolean(entry.name.trim()))))
    && new Set(entries.map(entry => entry.id)).size === entries.length;
}

function validDirectoryPage(details: EmployeeAccessDto, offset: number) {
  const page = details.directoryMembership;
  if (page === undefined) return offset === 0;
  if (!page || details.directoryState !== 'current' || page.offset !== offset) return false;
  const observedAt = utcInstant(page.observedAt);
  const validUntil = utcInstant(page.validUntil);
  return Number.isFinite(observedAt) && validUntil > observedAt && validUntil > Date.now()
    && validPageEntries(page.departments, page.departmentCount, offset)
    && validPageEntries(page.groups, page.groupCount, offset)
    && (offset === 0 || offset < Math.max(page.departmentCount, page.groupCount));
}

function sameDirectorySnapshot(first: DirectoryMembershipPage, second: DirectoryMembershipPage) {
  return first.observedAt === second.observedAt && first.validUntil === second.validUntil
    && first.departmentCount === second.departmentCount && first.groupCount === second.groupCount;
}

function sameDirectoryFirstPage(first: EmployeeAccessDto, latest: EmployeeAccessDto) {
  const a = first.directoryMembership;
  const b = latest.directoryMembership;
  if (!a || !b) return a === b;
  return sameDirectorySnapshot(a, b)
    && a.departments.every((entry, i) => entry.id === b.departments[i]?.id && entry.name === b.departments[i]?.name)
    && a.groups.every((entry, i) => entry.id === b.groups[i]?.id && entry.name === b.groups[i]?.name);
}

function hasMoreMembership(page: DirectoryMembershipPage, pageCount: number) {
  return pageCount * directoryPageSize < Math.max(page.departmentCount, page.groupCount);
}

// Older servers cannot bind a decision about a current member to an export.
// An absent review is distinct from a verified empty department and group list.
function missingDirectoryReview(details: EmployeeAccessDto) {
  return details.directoryState === 'current' && !details.directoryMembership;
}

function canResume(details: EmployeeAccessDto) {
  return details.directoryState === 'local' || details.directoryState === 'current';
}

function sameScope(details: EmployeeAccessDto, scope: EmployeeAccessScope) {
  return normalizeAccountId(details.accountId) === normalizeAccountId(scope.accountId)
    && normalizeAccountId(details.organizationId) === scope.organizationId
    && normalizeAccountId(details.memberId) === scope.memberId;
}

function validCount(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0;
}

function publicationImpact(value: unknown): EmployeePublicationImpactDto | undefined {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return undefined;
  const { approvedPublications, otherRecipients, pendingReviews } = value as Record<string, unknown>;
  // Each affected approval has one other recipient. Recipients can share several approvals.
  if (!validCount(approvedPublications) || !validCount(otherRecipients) || !validCount(pendingReviews)
    || otherRecipients > approvedPublications || (approvedPublications > 0 && otherRecipients === 0)) return undefined;
  return { approvedPublications, otherRecipients, pendingReviews };
}

function samePublicationImpact(a: EmployeePublicationImpactDto | undefined, b: EmployeePublicationImpactDto | undefined) {
  return a?.approvedPublications === b?.approvedPublications
    && a?.otherRecipients === b?.otherRecipients && a?.pendingReviews === b?.pendingReviews;
}

async function readAccess(scope: EmployeeAccessScope, signal: AbortSignal, offset = 0) {
  const details = offset === 0 ? await api.organizationSharing.employeeAccess.read(scope, signal)
    : await api.organizationSharing.employeeAccess.read(scope, signal, offset);
  if (!details || typeof details.accountId !== 'string' || typeof details.organizationId !== 'string'
    || typeof details.memberId !== 'string' || !sameScope(details, scope)
    || typeof details.organizationName !== 'string' || !details.organizationName.trim()
    || (details.memberName !== null && typeof details.memberName !== 'string')
    || typeof details.version !== 'string' || !details.version
    || typeof details.paused !== 'boolean'
    || !['local', 'current', 'stale', 'suspended'].includes(details.directoryState)
    || !validDirectoryPage(details, offset)) {
    throw new Error('Invalid employee access response');
  }
  return { ...details, publicationImpact: publicationImpact(details.publicationImpact) };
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

function PublicationImpact({ estimate, changed }: { estimate: EmployeePublicationImpactDto | undefined; changed: boolean }) {
  const t = useMessages(employeeAccessMessages);
  return (
    <span role="region" aria-label={t.impactEstimate} className="block min-w-0 space-y-1.5 rounded-md border border-border p-2.5 text-left text-xs leading-snug">
      <span className="block font-semibold text-foreground">{t.impactEstimate}</span>
      {estimate ? <>
        {([
          [t.impactApproved, estimate.approvedPublications],
          [t.impactRecipients, estimate.otherRecipients],
          [t.impactPending, estimate.pendingReviews],
        ] as const).map(([label, count]) => (
          <span key={label} className="flex min-w-0 items-baseline justify-between gap-2">
            <span className="min-w-0 wrap-anywhere">{label}</span>{' '}
            <span className="shrink-0 font-semibold tabular-nums text-foreground">{count}</span>
          </span>
        ))}
        <span className="block text-muted-foreground">{t.impactCaveat}</span>
      </> : <span className="block text-muted-foreground">{t.impactUnavailable}</span>}
      {changed && <span className="block font-medium text-amber-700 dark:text-amber-400">{t.impactChangedWarning}</span>}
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
  const [impactChangedDetails, setImpactChangedDetails] = useState<EmployeeAccessDto>();
  const [directoryPages, setDirectoryPages] = useState<DirectoryMembershipPage[]>([]);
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

  const clearTarget = useCallback(() => {
    active.current?.controller.abort();
    active.current = undefined;
    setDetails(undefined);
    setImpactChangedDetails(undefined);
    setDirectoryPages([]);
    setConfirmation(undefined);
    setFeedback(undefined);
    setBusy(undefined);
  }, []);

  const [previousContext, setPreviousContext] = useState({ overview, visible });
  const contextChanged = previousContext.overview !== overview || previousContext.visible !== visible;
  const organizationRemoved = !organization && Boolean(organizationId);
  if (contextChanged || organizationRemoved) {
    // Reset derived view state before rendering the new context. A submitted
    // command keeps its reconciliation state through its own overview refresh.
    if (contextChanged) setPreviousContext({ overview, visible });
    if (organizationRemoved || ((!visible || previousContext.overview !== overview) && busy !== 'updating')) {
      setDetails(undefined);
      setImpactChangedDetails(undefined);
      setDirectoryPages([]);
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

  const expireMembership = useCallback(() => {
    clearTarget();
    setFeedback('membershipExpired');
  }, [clearTarget]);

  const validUntil = details?.directoryMembership?.validUntil;
  useLayoutEffect(() => {
    if (!validUntil) return;
    let timeout: ReturnType<typeof setTimeout>;
    const deadline = Date.parse(validUntil);
    function checkExpiry() {
      clearTimeout(timeout);
      const remaining = deadline - Date.now();
      if (remaining <= 0) expireMembership();
      else timeout = setTimeout(checkExpiry, Math.min(remaining, 2_147_483_647));
    }
    checkExpiry();
    document.addEventListener('visibilitychange', checkExpiry);
    window.addEventListener('focus', checkExpiry);
    window.addEventListener('pageshow', checkExpiry);
    return () => {
      clearTimeout(timeout);
      document.removeEventListener('visibilitychange', checkExpiry);
      window.removeEventListener('focus', checkExpiry);
      window.removeEventListener('pageshow', checkExpiry);
    };
  }, [validUntil, expireMembership]);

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

  async function loadMoreDirectory() {
    const first = details?.directoryMembership;
    if (!scope || !visible || active.current || confirmation || !details || !first
      || !hasMoreMembership(first, directoryPages.length + 1)) return;
    if (Date.parse(first.validUntil) <= Date.now()) {
      expireMembership();
      return;
    }
    const run: ActionRun = { controller: new AbortController(), phase: 'read' };
    active.current = run;
    setBusy('checking');
    setFeedback(undefined);
    try {
      const latest = await readAccess(scope, run.controller.signal, (directoryPages.length + 1) * directoryPageSize);
      if (active.current !== run) return;
      const next = latest.directoryMembership!; // Later pages are required by readAccess.
      const knownPages = [first, ...directoryPages];
      const overlaps = knownPages.some(page =>
        page.departments.some(entry => next.departments.some(candidate => candidate.id === entry.id))
        || page.groups.some(entry => next.groups.some(candidate => candidate.id === entry.id)));
      if (!sameDecision(details, latest) || !sameDirectorySnapshot(first, next) || overlaps) {
        clearTarget();
        setFeedback('membershipChanged');
        return;
      }
      setDirectoryPages(pages => [...pages, next]);
    } catch (error) {
      if (active.current === run) {
        clearTarget();
        if (!reportAuthFailure(error)) setFeedback('unavailable');
      }
    } finally {
      if (active.current === run) {
        active.current = undefined;
        setBusy(undefined);
      }
    }
  }

  async function confirm() {
    if (!visible || !scope || !confirmation || active.current || missingDirectoryReview(confirmation)
      || (confirmation.paused && !canResume(confirmation))) return;
    if (confirmation.directoryMembership && Date.parse(confirmation.directoryMembership.validUntil) <= Date.now()) {
      expireMembership();
      return;
    }
    const run: ActionRun = { controller: new AbortController(), phase: 'preflight' };
    active.current = run;
    const original = confirmation;
    const action = original.paused ? 'resume' : 'pause';
    // A second explicit confirmation acknowledges a changing estimate only for the reviewed card.
    const allowImpactChange = !original.paused && impactChangedDetails === original;
    setConfirmation(undefined);
    setDetails(undefined);
    setImpactChangedDetails(undefined);
    setDirectoryPages([]);
    setFeedback(undefined);
    setBusy('checking');
    try {
      const latest = await readAccess(scope, run.controller.signal);
      if (active.current !== run) return;
      // A later page can change while the visible first page and both
      // timestamps stay the same. Require a fresh check of the new export.
      if (!sameDirectoryFirstPage(original, latest) || (original.directoryMembership
        && (original.version !== latest.version || Date.parse(original.directoryMembership.validUntil) <= Date.now()))) {
        setFeedback('membershipChanged');
        return;
      }
      if (!sameDecision(original, latest)) {
        setDetails(latest);
        setFeedback('changed');
        return;
      }
      if (!original.paused && !allowImpactChange && !samePublicationImpact(original.publicationImpact, latest.publicationImpact)) {
        setDetails(latest);
        setImpactChangedDetails(latest);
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
  const resumeBlocked = Boolean(details?.paused && !canResume(details));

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
            <EmployeeDirectoryMembership details={details} pages={directoryPages}
              loadMore={() => void loadMoreDirectory()}
              more={Boolean(details.directoryMembership && hasMoreMembership(details.directoryMembership, directoryPages.length + 1))}
              disabled={Boolean(busy) || Boolean(confirmation)} />
            {!details.paused && <PublicationImpact estimate={details.publicationImpact} changed={impactChangedDetails === details} />}
            {resumeBlocked && <p className="text-muted-foreground">{t.resumeBlocked}</p>}
            <Button type="button" size="sm" variant={details.paused ? 'outline' : 'destructive'}
              className="h-auto min-h-10 whitespace-normal" disabled={resumeBlocked || missingDirectoryReview(details) || Boolean(busy)}
              onClick={() => {
                if (details.directoryMembership && Date.parse(details.directoryMembership.validUntil) <= Date.now()) expireMembership();
                else setConfirmation(details);
              }}>{details.paused ? t.resume : t.pause}</Button>
          </div>
        )}
        {confirmation && (
          <ConfirmDialog open onOpenChange={(open) => {
            if (!open) {
              setImpactChangedDetails(undefined);
              if (confirmation.directoryMembership) clearTarget();
              else setConfirmation(undefined);
            }
          }}
            title={confirmation.paused ? t.confirmResume : t.confirmPause}
            destructive={!confirmation.paused}
            focusTitleOnOpen
            description={<>
              <span className="block leading-snug">{confirmation.paused ? t.resumeImpact : t.pauseImpact}</span>
              <span className="mt-2 block space-y-1.5 rounded-md border border-border p-2 text-xs">
                <TargetDetails details={confirmation} />
                <AccessState details={confirmation} />
              </span>
              {!confirmation.paused && <span className="mt-2 block"><PublicationImpact estimate={confirmation.publicationImpact} changed={impactChangedDetails === confirmation} /></span>}
            </>}
            confirmLabel={confirmation.paused ? t.resume : t.pause}
            onConfirm={() => void confirm()} />
        )}
      </CardContent>
    </Card>
  );
}
