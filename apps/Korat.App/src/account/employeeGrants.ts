import { useEffect, useState } from 'react';
import { api, ApiError } from '@/lib/api';
import type { EmployeeGrant, EmployeeGrantActionList, EmployeeGrantDetails, EmployeeGrantPage } from '@/types/api';
import { normalizeAccountId } from './organizationSharing';

export type GrantReviewTarget =
  | { kind: 'page'; after: string | null }
  | { kind: 'details'; activationId: string; grantId: string };

type Snapshot = {
  checkedAt: string;
  recheckAt: string;
  grants: EmployeeGrant[];
  actionList: EmployeeGrantActionList;
  next: string | null;
  deadline: number;
  monotonicDeadline: number;
};

type SnapshotRead =
  | { status: 'checking' }
  | { status: 'expired' }
  | { status: 'ready'; snapshot: Snapshot }
  | { status: 'failed'; code?: number };

const grantFields = [
  'activationId', 'grantId', 'employeeId', 'clientId', 'clientName', 'organizationId',
  'organizationName', 'spaceId', 'spaceName', 'serverId', 'serviceName',
  'publicationId', 'executionBinding', 'issuedAt', 'expiresAt',
] as const satisfies ReadonlyArray<keyof EmployeeGrant>;

function validGrant(grant: EmployeeGrant): boolean {
  return Boolean(grant)
    && grantFields.every(field => typeof grant[field] === 'string')
    && (grant.employeeName === null || typeof grant.employeeName === 'string')
    && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(grant.activationId)
    && /^[0-9a-f]{32}$/.test(grant.grantId)
    && (grant.mode === 'anonymousHttp' || grant.mode === 'localProfile')
    && Number.isFinite(Date.parse(grant.issuedAt))
    && Date.parse(grant.expiresAt) > Date.parse(grant.issuedAt);
}

const unconfirmedActionList: EmployeeGrantActionList = { status: 'unconfirmed', lastCompletedAt: null };

// Normalize valid UTC timestamps to sortable strings at .NET's 100 ns precision.
// Date.parse alone would discard the fractional digits beyond milliseconds.
function utcTimestamp(value: unknown): string | null {
  if (typeof value !== 'string') return null;
  const match = /^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?(?:Z|\+00:00)$/.exec(value);
  if (!match || match[0] !== value || value.startsWith('0000-')) return null;
  const [, seconds, fraction = ''] = match;
  const milliseconds = Date.parse(`${seconds}Z`);
  if (!Number.isFinite(milliseconds) || new Date(milliseconds).toISOString().slice(0, 19) !== seconds) return null;
  return `${seconds}.${fraction.padEnd(7, '0')}`;
}

function actionListOf(value: unknown, grant: EmployeeGrant, checkedAt: string): EmployeeGrantActionList {
  if (!value || typeof value !== 'object' || !('status' in value) || !('lastCompletedAt' in value)) {
    return unconfirmedActionList;
  }
  const { status, lastCompletedAt } = value;
  if (status !== 'verified' && status !== 'observed' && status !== 'unconfirmed' && status !== 'unsupported') {
    return unconfirmedActionList;
  }
  if ((status === 'unsupported' && grant.mode !== 'localProfile')
    || ((status === 'verified' || status === 'observed') && grant.mode === 'localProfile')) {
    return unconfirmedActionList;
  }
  if (lastCompletedAt !== null) {
    if (typeof lastCompletedAt !== 'string') return unconfirmedActionList;
    const completedAt = utcTimestamp(lastCompletedAt);
    const issuedAt = utcTimestamp(grant.issuedAt);
    const checkTime = utcTimestamp(checkedAt);
    if (!completedAt || !issuedAt || !checkTime || completedAt < issuedAt || completedAt > checkTime
      || grant.mode === 'localProfile') {
      return unconfirmedActionList;
    }
  }
  if (status === 'verified' && lastCompletedAt === null) return unconfirmedActionList;
  // Copy only the known evidence fields. The service permission remains usable
  // when an earlier server or an invalid response supplies no reliable evidence.
  return { status, lastCompletedAt };
}

function snapshotOf(
  response: EmployeeGrantPage | EmployeeGrantDetails,
  accountId: string,
  target: GrantReviewTarget,
  startedAt: number,
): Snapshot {
  if (!response || typeof response.accountId !== 'string' || normalizeAccountId(response.accountId) !== accountId) {
    throw new ApiError(409, 'Account changed');
  }
  const checkedAt = typeof response.checkedAt === 'string' ? Date.parse(response.checkedAt) : NaN;
  const recheckAt = typeof response.recheckAt === 'string' ? Date.parse(response.recheckAt) : NaN;
  if (!Number.isFinite(checkedAt) || !Number.isFinite(recheckAt) || recheckAt < checkedAt) {
    throw new Error('Invalid permission check');
  }
  let grants: EmployeeGrant[];
  let next: string | null = null;
  if (target.kind === 'page') {
    if (!('grants' in response) || !Array.isArray(response.grants)
      || (response.next !== null && (typeof response.next !== 'string' || !response.next))) {
      throw new Error('Invalid permission page');
    }
    grants = response.grants;
    next = response.next === target.after ? null : response.next;
  } else {
    if (!('grant' in response) || response.grant?.activationId !== target.activationId || response.grant?.grantId !== target.grantId) {
      throw new Error('Mismatched permission');
    }
    grants = [response.grant];
  }
  if (!grants.every(validGrant) || new Set(grants.map(grant => grant.grantId)).size !== grants.length) {
    throw new Error('Invalid permission records');
  }
  const deadline = grants.reduce((time, grant) => Math.min(time, Date.parse(grant.expiresAt)), recheckAt);
  return {
    checkedAt: response.checkedAt, recheckAt: response.recheckAt, grants, next, deadline,
    actionList: target.kind === 'details' && 'grant' in response
      ? actionListOf(response.actionList, response.grant, response.checkedAt)
      : unconfirmedActionList,
    // Start the lifetime bound before sending the request. Neither a slow reply
    // nor a wall clock set backwards should extend the server's snapshot horizon.
    monotonicDeadline: startedAt + Math.max(0, deadline - checkedAt),
  };
}

function remainingLifetime(snapshot: Snapshot) {
  return Math.min(snapshot.deadline - Date.now(), snapshot.monotonicDeadline - performance.now());
}

export function snapshotIsCurrent(snapshot: Snapshot) {
  return remainingLifetime(snapshot) > 0;
}

/** One ephemeral read per mounted view. No shared cache, polling or previous data. */
export function useEmployeeGrantSnapshot(accountId: string, target: GrantReviewTarget): SnapshotRead {
  const [state, setState] = useState<SnapshotRead>({ status: 'checking' });
  useEffect(() => {
    const abort = new AbortController();
    const { signal } = abort;
    let timeout: ReturnType<typeof setTimeout> | undefined;
    function expireAt(snapshot: Snapshot) {
      const remaining = remainingLifetime(snapshot);
      if (remaining <= 0) setState({ status: 'expired' });
      else timeout = setTimeout(() => expireAt(snapshot), Math.min(Math.ceil(remaining), 2_147_483_647));
    }
    async function read() {
      const startedAt = performance.now();
      try {
        const response = target.kind === 'page'
          ? await api.organizationSharing.employeeGrants.list(accountId, target.after, signal)
          : await api.organizationSharing.employeeGrants.details(accountId, target.activationId, target.grantId, signal);
        if (signal.aborted) return;
        const snapshot = snapshotOf(response, accountId, target, startedAt);
        if (snapshotIsCurrent(snapshot)) setState({ status: 'ready', snapshot });
        expireAt(snapshot);
      } catch (error) {
        if (!signal.aborted) setState({ status: 'failed', code: error instanceof ApiError ? error.status : undefined });
      }
    }
    void read();
    return () => {
      abort.abort();
      clearTimeout(timeout);
    };
  }, [accountId, target]);
  return state.status === 'ready' && !snapshotIsCurrent(state.snapshot) ? { status: 'expired' } : state;
}
