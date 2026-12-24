import { createContext, useEffect, useState } from 'react';
import { api, ApiError } from '@/lib/api';
import type {
  EmployeeActionChange, EmployeeActionComparison, EmployeeActionRow, EmployeeActionSource,
  EmployeeGrant, EmployeeGrantActionList, EmployeeGrantActions, EmployeeGrantByRequest, EmployeeGrantDetails,
  EmployeeGrantPage, ServiceRequestDto,
} from '@/types/api';
import { normalizeAccountId } from './organizationSharing';

export type GrantReference = Pick<EmployeeGrant, 'activationId' | 'grantId'>;
export type RequestGrantTarget = { kind: 'request'; request: ServiceRequestDto; expected?: GrantReference };
export type RequestGrantReview = {
  target: RequestGrantTarget;
  availability: 'ready' | 'checking' | 'unavailable';
  isCurrent: (now: number) => boolean;
  close: () => void;
};

export const RequestGrantReviewContext = createContext<RequestGrantReview | undefined>(undefined);

export type GrantReviewTarget =
  | { kind: 'page'; after: string | null }
  | RequestGrantTarget
  | { kind: 'details'; activationId: string; grantId: string }
  | ({ kind: 'actions'; query: string | null; after: string | null; offset: number; request?: ServiceRequestDto } & GrantReference);

type Snapshot = {
  checkedAt: string;
  recheckAt: string;
  grants: EmployeeGrant[];
  actionList: EmployeeGrantActionList;
  comparison: EmployeeActionComparison | null;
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

const actionChanges: ReadonlySet<EmployeeActionChange> = new Set(['inputSchema', 'outputSchema', 'titles', 'annotations', 'other']);
const hintFields = ['readOnlyHint', 'destructiveHint', 'idempotentHint', 'openWorldHint'] as const;

function record(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function validSource(value: unknown, name: string | null): value is EmployeeActionSource {
  return record(value)
    && (value.title === null || (name !== null && typeof value.title === 'string' && value.title.length <= 160 && value.title.trim() !== ''))
    && hintFields.every(field => value[field] === null || typeof value[field] === 'boolean');
}

function validRow(value: unknown, hasBaseline: boolean): value is EmployeeActionRow {
  if (!record(value) || (value.name !== null && (typeof value.name !== 'string' || value.name.length > 256 || value.name.trim() === ''))
    || !Array.isArray(value.changes) || value.changes.some(change => !actionChanges.has(change))
    || new Set(value.changes).size !== value.changes.length
    || (value.status === 'changed' ? value.changes.length === 0 : value.changes.length !== 0)) return false;
  const name = value.name;
  if (!hasBaseline) return value.status === 'noBaseline' && validSource(value.current, name) && value.previous === null;
  switch (value.status) {
    case 'added': return validSource(value.current, name) && value.previous === null;
    case 'removed': return value.current === null && validSource(value.previous, name);
    case 'same':
    case 'sameAfterGap':
    case 'changed': return validSource(value.current, name) && validSource(value.previous, name);
    default: return false;
  }
}

const actionPageSize = 20;

function comparisonOf(
  value: unknown,
  target: Extract<GrantReviewTarget, { kind: 'actions' }>,
  actionList: EmployeeGrantActionList,
): EmployeeActionComparison | null {
  if (value === null) return null;
  if (actionList.status !== 'verified' || !record(value)) throw new Error('Invalid action comparison');
  const { offset, totalCount, unfilteredTotalCount, hasBaseline, rows, next } = value;
  if (offset !== target.offset || typeof totalCount !== 'number' || !Number.isInteger(totalCount)
    || totalCount < 0 || totalCount > 20_000 || (target.offset > 0 && target.offset >= totalCount)
    || typeof hasBaseline !== 'boolean' || !Array.isArray(rows)
    || rows.length !== Math.min(actionPageSize, totalCount - target.offset)
    || !rows.every(row => validRow(row, hasBaseline))) throw new Error('Invalid action comparison page');
  if (target.query !== null && (typeof unfilteredTotalCount !== 'number' || !Number.isInteger(unfilteredTotalCount)
    || unfilteredTotalCount < totalCount || unfilteredTotalCount > 20_000 || rows.some(row => row.name === null))) {
    throw new Error('Invalid action search count');
  }
  const hasMore = target.offset + rows.length < totalCount;
  if (hasMore ? typeof next !== 'string' || !next || next.length > 1024 || next === target.after : next !== null) {
    throw new Error('Invalid action comparison continuation');
  }
  return {
    offset: target.offset, totalCount, hasBaseline, rows, next: hasMore ? next as string : null,
    ...(target.query !== null ? { unfilteredTotalCount: unfilteredTotalCount as number } : {}),
  };
}

function matchesRequest(grant: EmployeeGrant, request: ServiceRequestDto) {
  return grant.employeeId === request.employeeId && grant.clientId === request.clientId
    && grant.publicationId === request.publicationId && grant.mode === request.mode
    && Date.parse(grant.expiresAt) <= Date.parse(request.expiresAt);
}

function snapshotOf(
  response: EmployeeGrantPage | EmployeeGrantDetails | EmployeeGrantByRequest | EmployeeGrantActions,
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
  } else if (target.kind === 'request') {
    const { request, expected } = target;
    const grant = 'grant' in response ? response.grant : undefined;
    if (!('requestId' in response) || response.requestId !== request.id || !grant || !matchesRequest(grant, request)
      || (expected && (grant.activationId !== expected.activationId || grant.grantId !== expected.grantId))) {
      throw new Error('Mismatched request permission');
    }
    grants = [grant];
  } else {
    if (!('grant' in response) || response.grant?.activationId !== target.activationId || response.grant?.grantId !== target.grantId) {
      throw new Error('Mismatched permission');
    }
    if (target.kind === 'actions' && target.request && !matchesRequest(response.grant, target.request)) {
      throw new Error('Mismatched request permission');
    }
    grants = [response.grant];
  }
  if (!grants.every(validGrant) || new Set(grants.map(grant => grant.grantId)).size !== grants.length) {
    throw new Error('Invalid permission records');
  }
  const deadline = grants.reduce((time, grant) => Math.min(time, Date.parse(grant.expiresAt)), recheckAt);
  const actionList = target.kind !== 'page' && 'grant' in response
    ? actionListOf(response.actionList, response.grant, response.checkedAt)
    : unconfirmedActionList;
  const comparison = target.kind === 'actions'
    ? comparisonOf('comparison' in response ? response.comparison : undefined, target, actionList)
    : null;
  return {
    checkedAt: response.checkedAt, recheckAt: response.recheckAt, grants, next, deadline, actionList, comparison,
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

function readEmployeeGrant(accountId: string, target: GrantReviewTarget, signal: AbortSignal) {
  const grants = api.organizationSharing.employeeGrants;
  switch (target.kind) {
    case 'page': return grants.list(accountId, target.after, signal);
    case 'request': return grants.byRequest(accountId, target.request.id, signal);
    case 'details': return grants.details(accountId, target.activationId, target.grantId, signal);
    case 'actions': return target.query === null
      ? grants.actions(accountId, target.activationId, target.grantId, target.after, signal)
      : grants.searchActions(accountId, target.activationId, target.grantId, target.query, target.after, signal);
  }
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
        const response = await readEmployeeGrant(accountId, target, signal);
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
