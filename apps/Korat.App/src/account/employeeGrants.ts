import { createContext, useEffect, useState } from 'react';
import { api, ApiError } from '@/lib/api';
import { utcTimestamp } from '@/lib/time';
import type {
  EmployeeActionChange, EmployeeActionComparison, EmployeeActionFieldChange, EmployeeActionFieldSummary, EmployeeActionProjection, EmployeeActionRow, EmployeeActionSource,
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
  | ({ kind: 'actions'; query: string | null; changesOnly: boolean; after: string | null; offset: number; expectedProjection?: EmployeeActionProjection; request?: ServiceRequestDto } & GrantReference);

export type SnapshotLifetime = { deadline: number; monotonicDeadline: number };

type Snapshot = SnapshotLifetime & {
  checkedAt: string;
  recheckAt: string;
  grants: EmployeeGrant[];
  actionList: EmployeeGrantActionList;
  comparison: EmployeeActionComparison | null;
  next: string | null;
};

type SnapshotRead =
  | { status: 'checking' }
  | { status: 'expired' }
  | { status: 'ready'; snapshot: Snapshot }
  | { status: 'failed'; code?: number };

const grantFields = [
  'activationId', 'grantId', 'employeeId', 'clientId', 'clientName', 'organizationId',
  'organizationName', 'spaceId', 'spaceName', 'serverId', 'serviceName',
  'publicationId', 'executionBinding', 'issuedAt',
] as const satisfies ReadonlyArray<keyof EmployeeGrant>;

function validGrant(grant: EmployeeGrant): boolean {
  return Boolean(grant)
    && grantFields.every(field => typeof grant[field] === 'string')
    && (grant.employeeName === null || typeof grant.employeeName === 'string')
    && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(grant.activationId)
    && /^[0-9a-f]{32}$/.test(grant.grantId)
    && (grant.mode === 'anonymousHttp' || grant.mode === 'localProfile')
    && Number.isFinite(Date.parse(grant.issuedAt))
    && (grant.expiresAt === null || Date.parse(grant.expiresAt) > Date.parse(grant.issuedAt));
}

function copyGrant(value: EmployeeGrant): EmployeeGrant {
  const {
    activationId, grantId, employeeId, employeeName, clientId, clientName, organizationId,
    organizationName, spaceId, spaceName, serverId, serviceName, publicationId,
    executionBinding, mode, issuedAt, expiresAt,
  } = value;
  return {
    activationId, grantId, employeeId, employeeName, clientId, clientName, organizationId,
    organizationName, spaceId, spaceName, serverId, serviceName, publicationId,
    executionBinding, mode, issuedAt, expiresAt,
  };
}

const unconfirmedActionList: EmployeeGrantActionList = { status: 'unconfirmed', lastCompletedAt: null };

function actionListOf(value: unknown, grant: EmployeeGrant, checkedAt: string): EmployeeGrantActionList {
  if (!value || typeof value !== 'object' || !('status' in value) || !('lastCompletedAt' in value)) {
    return unconfirmedActionList;
  }
  const { status, lastCompletedAt } = value;
  if (status === 'refreshRequired') {
    return grant.mode === 'anonymousHttp' && lastCompletedAt === null
      ? { status, lastCompletedAt } : unconfirmedActionList;
  }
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

// Check the display envelope before keeping any text from a comparison row.
const hiddenDisplayCharacters = /[\p{Cc}\p{Cf}\p{Cs}\p{Co}\p{Cn}\p{Zl}\p{Zp}\u115f\u1160\u2800\u3164\uffa0\ufffd]|\u034f|\u17b4|\u17b5|[\u180b-\u180f]|[\ufe00-\ufe0f]|[\u{e0100}-\u{e01ef}]/u;

function validDisplayText(value: unknown, limit: number): value is string {
  return typeof value === 'string' && value.length <= limit && value.trim() !== ''
    && !hiddenDisplayCharacters.test(value) && !/[^\S ]/u.test(value);
}

function validSource(value: unknown, name: string | null, projection: EmployeeActionProjection): value is EmployeeActionSource {
  const validTitle = (title: unknown) => title === null || (name !== null && validDisplayText(title, 160));
  return record(value)
    && validTitle(value.title)
    && (projection !== 'legacy' ? validTitle(value.annotationTitle) : !('annotationTitle' in value))
    && hintFields.every(field => value[field] === null || typeof value[field] === 'boolean');
}

const fieldNamePattern = /^[\p{L}_][\p{L}\p{Nd}_-]*$/u;

function hasExactKeys(value: Record<string, unknown>, keys: string[]): boolean {
  return Object.keys(value).length === keys.length && keys.every(key => Object.hasOwn(value, key));
}

function validFieldChange(value: unknown): value is EmployeeActionFieldChange {
  if (!record(value) || !hasExactKeys(value, ['name', 'previousRequired', 'currentRequired', 'definitionChanged'])) return false;
  const { name, previousRequired, currentRequired, definitionChanged } = value;
  const requiredFlag = (flag: unknown) => flag === null || typeof flag === 'boolean';
  if (!validDisplayText(name, 32) || !fieldNamePattern.test(name)
    || !requiredFlag(previousRequired) || !requiredFlag(currentRequired) || typeof definitionChanged !== 'boolean') return false;
  if (previousRequired === null || currentRequired === null) {
    return previousRequired !== currentRequired && !definitionChanged;
  }
  return previousRequired !== currentRequired || definitionChanged;
}

function validFieldSummary(value: unknown): value is EmployeeActionFieldSummary {
  if (!record(value)) return false;
  if ('unavailable' in value) return hasExactKeys(value, ['unavailable']) && value.unavailable === true;
  if (!hasExactKeys(value, ['items', 'omittedCount', 'otherChanges'])) return false;
  const { items, omittedCount, otherChanges } = value;
  if (!Array.isArray(items) || items.length > 3 || !items.every(validFieldChange)
    || typeof omittedCount !== 'number' || !Number.isInteger(omittedCount) || omittedCount < 0
    || omittedCount + items.length > 512 || typeof otherChanges !== 'boolean') return false;
  // The service uses ordinal UTF-16 order. Strict order also excludes duplicate names.
  return items.every((item, index) => index === 0 || items[index - 1].name < item.name)
    && (items.length > 0 || omittedCount > 0 || otherChanges);
}

function validFieldPresence(row: Record<string, unknown>, projection: EmployeeActionProjection, hasBaseline: boolean): boolean {
  const eligible = projection === 'fieldChanges' && hasBaseline && row.name !== null && row.status === 'changed';
  const changes = row.changes as EmployeeActionChange[];
  return ([['inputFields', 'inputSchema'], ['outputFields', 'outputSchema']] as const).every(([key, flag]) =>
    eligible && changes.includes(flag) ? Object.hasOwn(row, key) && validFieldSummary(row[key]) : !Object.hasOwn(row, key));
}

function validRow(value: unknown, hasBaseline: boolean, projection: EmployeeActionProjection): value is EmployeeActionRow {
  if (!record(value) || (value.name !== null && !validDisplayText(value.name, 256))
    || !Array.isArray(value.changes) || value.changes.some(change => !actionChanges.has(change))
    || new Set(value.changes).size !== value.changes.length
    || (value.status === 'changed' ? value.changes.length === 0 : value.changes.length !== 0)) return false;
  if (!validFieldPresence(value, projection, hasBaseline)) return false;
  const source = (source: unknown) => validSource(source, value.name as string | null, projection);
  if (!hasBaseline) return value.status === 'noBaseline' && source(value.current) && value.previous === null;
  switch (value.status) {
    case 'added': return source(value.current) && value.previous === null;
    case 'removed': return value.current === null && source(value.previous);
    case 'same':
    case 'sameAfterGap':
    case 'changed': return source(value.current) && source(value.previous);
    default: return false;
  }
}

function copySource(value: EmployeeActionSource | null, projection: EmployeeActionProjection): EmployeeActionSource | null {
  if (value === null) return null;
  const { title, annotationTitle, readOnlyHint, destructiveHint, idempotentHint, openWorldHint } = value;
  return {
    title, readOnlyHint, destructiveHint, idempotentHint, openWorldHint,
    ...(projection !== 'legacy' ? { annotationTitle: annotationTitle ?? null } : {}),
  };
}

function copyFieldSummary(value: EmployeeActionFieldSummary): EmployeeActionFieldSummary {
  if ('unavailable' in value) return { unavailable: true };
  return {
    items: value.items.map(({ name, previousRequired, currentRequired, definitionChanged }) =>
      ({ name, previousRequired, currentRequired, definitionChanged })),
    omittedCount: value.omittedCount, otherChanges: value.otherChanges,
  };
}

function copyRow(value: EmployeeActionRow, projection: EmployeeActionProjection): EmployeeActionRow {
  return {
    name: value.name, status: value.status, changes: [...value.changes],
    current: copySource(value.current, projection),
    previous: copySource(value.previous, projection),
    ...(value.inputFields === undefined ? {} : { inputFields: copyFieldSummary(value.inputFields) }),
    ...(value.outputFields === undefined ? {} : { outputFields: copyFieldSummary(value.outputFields) }),
  };
}

function comparisonProjection(value: Record<string, unknown>): EmployeeActionProjection {
  if (!('projection' in value) && !('hintPolicy' in value) && !('callScope' in value)) return 'legacy';
  if ((value.projection === 'fieldChanges' || value.projection === 'separateTitles')
    && value.hintPolicy === 'asReported' && value.callScope === 'service') {
    return value.projection;
  }
  throw new Error('Invalid action comparison projection');
}

function comparisonOf(
  value: unknown,
  target: Extract<GrantReviewTarget, { kind: 'actions' }>,
  actionList: EmployeeGrantActionList,
): EmployeeActionComparison | null {
  if (value === null) return null;
  if (actionList.status !== 'verified' || !record(value)) throw new Error('Invalid action comparison');
  const projection = comparisonProjection(value);
  if (target.expectedProjection !== undefined && target.expectedProjection !== projection) {
    throw new Error('Action comparison projection changed');
  }
  const actionPageSize = projection !== 'legacy' ? 10 : 20;
  const { offset, totalCount, unfilteredTotalCount, hasBaseline, rows, next } = value;
  if (target.offset % actionPageSize !== 0 || offset !== target.offset || typeof totalCount !== 'number' || !Number.isInteger(totalCount)
    || totalCount < 0 || totalCount > 20_000 || (target.offset > 0 && target.offset >= totalCount)
    || typeof hasBaseline !== 'boolean' || !Array.isArray(rows)
    || rows.length !== Math.min(actionPageSize, totalCount - target.offset)
    || !rows.every(row => validRow(row, hasBaseline, projection))) throw new Error('Invalid action comparison page');
  if (target.changesOnly ? value.changesOnly !== true : 'changesOnly' in value) {
    throw new Error('Invalid action comparison mode');
  }
  if (target.changesOnly && (!hasBaseline ? rows.length !== 0 : rows.some(row =>
    row.status !== 'added' && row.status !== 'changed' && row.status !== 'removed'))) {
    throw new Error('Invalid changes-only comparison');
  }
  const filtered = target.changesOnly || target.query !== null;
  if (filtered && (typeof unfilteredTotalCount !== 'number' || !Number.isInteger(unfilteredTotalCount)
    || unfilteredTotalCount < totalCount || unfilteredTotalCount > 20_000
    || (target.query !== null && rows.some(row => row.name === null)))) {
    throw new Error('Invalid action search count');
  }
  const hasMore = target.offset + rows.length < totalCount;
  if (hasMore ? typeof next !== 'string' || !next || next.length > 1024 || next === target.after : next !== null) {
    throw new Error('Invalid action comparison continuation');
  }
  return {
    offset: target.offset, totalCount, hasBaseline, rows: rows.map(row => copyRow(row, projection)),
    next: hasMore ? next as string : null,
    ...(projection !== 'legacy' ? { projection, hintPolicy: 'asReported' as const, callScope: 'service' as const } : {}),
    ...(filtered ? { unfilteredTotalCount: unfilteredTotalCount as number } : {}),
    ...(target.changesOnly ? { changesOnly: true as const } : {}),
  };
}

function matchesRequest(grant: EmployeeGrant, request: ServiceRequestDto) {
  return grant.employeeId === request.employeeId && grant.clientId === request.clientId
    && grant.publicationId === request.publicationId && grant.mode === request.mode
    && (grant.expiresAt === null || Date.parse(grant.expiresAt) <= Date.parse(request.expiresAt));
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
  const deadline = grants.reduce((time, grant) => grant.expiresAt === null ? time : Math.min(time, Date.parse(grant.expiresAt)), recheckAt);
  const actionList = target.kind !== 'page' && 'grant' in response
    ? actionListOf(response.actionList, response.grant, response.checkedAt)
    : unconfirmedActionList;
  const comparison = target.kind === 'actions'
    ? comparisonOf('comparison' in response ? response.comparison : undefined, target, actionList)
    : null;
  return {
    checkedAt: response.checkedAt, recheckAt: response.recheckAt, grants: grants.map(copyGrant), next, deadline, actionList, comparison,
    // Start the lifetime bound before sending the request. Neither a slow reply
    // nor a wall clock set backwards should extend the server's snapshot horizon.
    monotonicDeadline: startedAt + Math.max(0, deadline - checkedAt),
  };
}

function remainingLifetime(snapshot: SnapshotLifetime) {
  return Math.min(snapshot.deadline - Date.now(), snapshot.monotonicDeadline - performance.now());
}

export function snapshotIsCurrent(snapshot: SnapshotLifetime) {
  return remainingLifetime(snapshot) > 0;
}

export function watchSnapshotLifetime(snapshot: SnapshotLifetime, onExpired: () => void) {
  let timeout: ReturnType<typeof setTimeout> | undefined;
  let cancelled = false;
  function check() {
    if (cancelled) return;
    const remaining = remainingLifetime(snapshot);
    if (remaining <= 0) onExpired();
    else timeout = setTimeout(check, Math.min(Math.ceil(remaining), 2_147_483_647));
  }
  check();
  return () => {
    cancelled = true;
    clearTimeout(timeout);
  };
}

function readEmployeeGrant(accountId: string, target: GrantReviewTarget, signal: AbortSignal) {
  const grants = api.organizationSharing.employeeGrants;
  switch (target.kind) {
    case 'page': return grants.list(accountId, target.after, signal);
    case 'request': return grants.byRequest(accountId, target.request.id, signal);
    case 'details': return grants.details(accountId, target.activationId, target.grantId, signal);
    case 'actions': return target.query === null && !target.changesOnly
      ? grants.actions(accountId, target.activationId, target.grantId, target.after, signal)
      : grants.searchActions(accountId, target.activationId, target.grantId, target.query, target.changesOnly, target.after, signal);
  }
}

/** One ephemeral read per mounted view. No shared cache, polling or previous data. */
export function useEmployeeGrantSnapshot(accountId: string, target: GrantReviewTarget): SnapshotRead {
  const [state, setState] = useState<SnapshotRead>({ status: 'checking' });
  useEffect(() => {
    const abort = new AbortController();
    const { signal } = abort;
    let cancelExpiry: (() => void) | undefined;
    async function read() {
      const startedAt = performance.now();
      try {
        const response = await readEmployeeGrant(accountId, target, signal);
        if (signal.aborted) return;
        const snapshot = snapshotOf(response, accountId, target, startedAt);
        if (snapshotIsCurrent(snapshot)) setState({ status: 'ready', snapshot });
        cancelExpiry = watchSnapshotLifetime(snapshot, () => setState({ status: 'expired' }));
      } catch (error) {
        if (!signal.aborted) setState({ status: 'failed', code: error instanceof ApiError ? error.status : undefined });
      }
    }
    void read();
    return () => {
      abort.abort();
      cancelExpiry?.();
    };
  }, [accountId, target]);
  return state.status === 'ready' && !snapshotIsCurrent(state.snapshot) ? { status: 'expired' } : state;
}
