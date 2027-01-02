import { describe, expect, it } from 'vitest';
import type { SharedServiceWork, SharedServicesDto } from '@/types/api';
import { approvedServerId, missingRecoveryRoles, recoverWork, recoveryIndex, recoverySpace, resolveRecovery } from '@/account/sharedServiceTargets';

const owner = 'aa000000-1111-4111-a111-111111111111';
const reviewer = 'bb000000-1111-4111-b111-111111111111';
const recipient = 'cc000000-1111-4111-c111-111111111111';

function fixture() {
  const row: SharedServiceWork = {
    id: 'old-publication', bindingId: 'space', spaceName: 'Space', name: 'Unavailable service',
    mode: 'localProfile', sourceRevision: 'source-pin', profileRevision: 'profile-pin',
    publisherId: owner, reviewerId: reviewer, recipientId: recipient, status: 'stale',
    canWithdraw: true, canSubmit: false, canDecide: false,
    recovery: {
      serverId: 'server', ownerAsPublisher: true, publisherAssignmentId: null,
      reviewerAssignmentId: 'reviewer', recipientAssignmentId: 'recipient',
    },
  };
  const data: SharedServicesDto = {
    accountId: owner, work: [row], catalog: [],
    managed: [{
      bindingId: 'space', spaceName: 'Space',
      sources: [{
        name: 'Service', serverId: 'server', sourceRevision: 'source-pin',
        mode: 'localProfile', profileRevision: 'profile-pin',
      }],
      members: [{ accountId: reviewer, assignmentId: 'reviewer' }, { accountId: recipient, assignmentId: 'recipient' }],
    }],
  };
  return { row, data };
}

describe('approved server in the owner overview', () => {
  function approved() {
    const { data, row } = fixture();
    row.status = 'approved';
    delete row.recovery;
    const space = data.managed[0];
    const source = space.sources[0];
    const resolve = () => approvedServerId(data, owner, row, recoveryIndex(data, owner));
    return { data, row, space, source, resolve };
  }

  it('uses the current local profile, never a retained server or a different account', () => {
    const { data, row, source, resolve } = approved();
    expect(resolve()).toBe(source.serverId);
    expect(approvedServerId(data, reviewer, row, recoveryIndex(data, reviewer))).toBeUndefined();
    for (const status of ['pending', 'assigned', 'rejected', 'stale'] as const) {
      row.status = status;
      expect(resolve()).toBeUndefined();
    }
  });

  it.each<[string, (f: ReturnType<typeof approved>) => void]>([
    ['duplicate Space binding', ({ data, space }) => data.managed.push({ ...space, sources: [] })],
    ['duplicate publication', ({ data, row }) => data.work.push({ ...row })],
    ['duplicate source revision', ({ space, source }) => space.sources.push({ ...source, serverId: 'other' })],
    ['duplicate server', ({ space, source }) => space.sources.push({ ...source, sourceRevision: 'other' })],
    ['missing server ID', ({ source }) => { source.serverId = ' '; }],
    ['changed source version', ({ source }) => { source.sourceRevision = 'changed'; }],
    ['changed mode', ({ source }) => { source.mode = 'anonymousHttp'; }],
    ['changed profile', ({ source }) => { source.profileRevision = 'changed'; }],
    ['missing local profile', ({ source, row }) => { source.profileRevision = row.profileRevision = null; }],
  ])('omits the ID for a %s', (_, change) => {
    const state = approved();
    change(state);
    expect(state.resolve()).toBeUndefined();
  });
});

describe('owner recovery identity', () => {
  it('takes the service from the authorized source without relying on a retained label', () => {
    const { row, data } = fixture();
    data.managed[0].sources.unshift({ ...data.managed[0].sources[0], serverId: 'other-server' });
    const recovered = recoverWork(data, owner, row);
    expect(recovered?.selection.serverId).toBe('server');
    expect(recovered?.target.name).toBeUndefined();
    expect(recovered?.canPrepare).toBe(true);
  });

  it('leaves the old owner publisher blank when the server explicitly omits that authority', () => {
    const { row, data } = fixture();
    row.recovery!.ownerAsPublisher = false;
    const recovered = recoverWork(data, owner, row);
    expect(recovered?.selection.ownerAsPublisher).toBe(false);
    expect(recovered?.selection.publisherAssignmentId).toBeNull();
    expect(missingRecoveryRoles(recovered!.selection)).toEqual(['publisher']);
    expect(recovered?.canPrepare).toBe(true);
  });

  it.each([
    { ownerAsPublisher: undefined },
    { ownerAsPublisher: true, publisherAssignmentId: 'owner' },
    { reviewerAssignmentId: undefined },
    { reviewerAssignmentId: ' ' },
    { recipientAssignmentId: 'reviewer' },
  ])('rejects malformed or inconsistent recovery fields %j', (invalid) => {
    const { row, data } = fixture();
    Object.assign(row.recovery!, invalid);
    expect(recoverWork(data, owner, row)).toBeUndefined();
  });

  it('rejects a duplicate canonical account even under a different assignment', () => {
    const { row, data } = fixture();
    data.managed[0].members.push({ accountId: reviewer.replaceAll('-', '').toUpperCase(), assignmentId: 'new-reviewer' });
    expect(recoverWork(data, owner, row)).toBeUndefined();
  });

  it('preserves no role by account alone, including after a reinvitation', () => {
    const { row, data } = fixture();
    row.recovery!.reviewerAssignmentId = null;
    const original = recoverWork(data, owner, row)!.selection;
    data.managed[0].members[0].assignmentId = 'replacement-reviewer';
    expect(missingRecoveryRoles(original)).toEqual(['reviewer']);
    expect(recoverySpace(data, owner, original)?.canPrepare).toBe(true);
    // The old confirmation cannot be used when the server changes the role.
    row.recovery!.reviewerAssignmentId = 'replacement-reviewer';
    expect(resolveRecovery(data, owner, original)).toBeUndefined();
  });

  it('rejects a local profile without a concrete revision, even when both views omit it', () => {
    const { row, data } = fixture();
    delete row.profileRevision;
    delete data.managed[0].sources[0].profileRevision;
    expect(recoverWork(data, owner, row)).toBeUndefined();
  });
});
