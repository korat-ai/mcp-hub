import { describe, expect, it } from 'vitest';
import type { SharedServiceWork, SharedServicesDto } from '@/types/api';
import { missingRecoveryRoles, recoverWork, recoverySpace, resolveRecovery } from '@/account/sharedServiceTargets';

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
