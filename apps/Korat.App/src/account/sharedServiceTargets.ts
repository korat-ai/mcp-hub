import type { SharedServiceAction, SharedServiceAssignment, SharedServiceMode, SharedServiceSpace, SharedServiceRecovery, SharedServicesDto, SharedServiceWork } from '@/types/api';
import { normalizeAccountId } from './organizationSharing';

export type ServiceCommand = { action: 'assign'; assignment: SharedServiceAssignment; preparedLabel?: string }
  | { action: SharedServiceAction; id: string };

export interface ServiceConfirmation {
  command: ServiceCommand;
  target: ServiceTarget;
  recovery?: RecoverySelection;
}

export interface ServiceVersion {
  mode: SharedServiceMode;
  sourceRevision: string;
  profileRevision?: string | null;
}

type Person = { id: string; name?: string | null };
export type ServiceRoles = Record<'publisher' | 'reviewer' | 'recipient', Person>;

export interface ServiceTarget extends ServiceVersion {
  name: string | undefined;
  spaceName: string;
  bindingId: string;
  publicationId?: string;
  roles: ServiceRoles;
}

function canReview(item: SharedServiceWork, accountId: string) {
  return item.canDecide === true && item.status === 'pending' && item.reviewerId === accountId;
}

export function reviewSpaceOwner(item: SharedServiceWork, accountId: string): Person | undefined {
  if (!canReview(item, accountId) || item.publisherId === accountId || item.recipientId === accountId) return;
  const spaceOwner = item.spaceOwner;
  const ownerId = typeof spaceOwner?.accountId === 'string' ? normalizeAccountId(spaceOwner.accountId) : undefined;
  if (ownerId && ownerId !== accountId) {
    return { id: ownerId, name: typeof spaceOwner?.displayName === 'string' ? spaceOwner.displayName : null };
  }
}

export function decisionSpaceOwner(data: SharedServicesDto, accountId: string, command: ServiceCommand): Person | undefined {
  if (command.action !== 'approve' && command.action !== 'reject') return;
  const item = data.work.find((entry) => entry.id === command.id);
  if (item) return reviewSpaceOwner(item, accountId);
}

export function workTarget(item: SharedServiceWork): ServiceTarget {
  return {
    // A stale row's legacy name is just a placeholder. Only the server can
    // identify the exact definition for the owner after a role ends.
    name: item.status === 'stale' ? item.retainedSourceName?.trim() || undefined : item.name,
    spaceName: item.spaceName, bindingId: item.bindingId, publicationId: item.id,
    mode: item.mode, sourceRevision: item.sourceRevision, profileRevision: item.profileRevision,
    roles: {
      publisher: { id: item.publisherId, name: item.publisherName },
      reviewer: { id: item.reviewerId, name: item.reviewerName },
      recipient: { id: item.recipientId, name: item.recipientName },
    },
  };
}

export function assignmentTarget(space: SharedServiceSpace, assignment: SharedServiceAssignment, accountId: string): ServiceTarget | undefined {
  const source = space.sources.find((item) => item.serverId === assignment.serverId &&
    item.sourceRevision === assignment.sourceRevision && (item.profileRevision ?? null) === (assignment.profileRevision ?? null));
  if (!source) return;
  function member(assignmentId: string | null): Person | undefined {
    if (assignmentId === null) return { id: accountId };
    const selected = space.members.find((item) => item.assignmentId === assignmentId);
    return selected && { id: selected.accountId, name: selected.displayName };
  }
  const publisher = member(assignment.publisherAssignmentId);
  const reviewer = member(assignment.reviewerAssignmentId);
  const recipient = member(assignment.recipientAssignmentId);
  if (!publisher || !reviewer || !recipient) return;
  return {
    name: source.name, spaceName: space.spaceName, bindingId: space.bindingId,
    mode: source.mode, sourceRevision: source.sourceRevision, profileRevision: source.profileRevision,
    roles: { publisher, reviewer, recipient },
  };
}

// Re-resolve the target from the current response. Only a retry can address
// a completed command that remains visible for receipt recovery.
export function resolveTarget(data: SharedServicesDto, accountId: string, {
  command, target,
}: { command: ServiceCommand; target: Omit<ServiceTarget, 'name' | 'spaceName'> }, allowReceipt = false): ServiceTarget | undefined {
  let current: ServiceTarget | undefined;
  if (command.action === 'assign') {
    const space = data.managed.find((entry) => entry.bindingId === command.assignment.bindingId);
    if (space) current = assignmentTarget(space, command.assignment, accountId);
    if (current && command.preparedLabel) current.name = command.preparedLabel;
  } else {
    const item = data.work.find((entry) => entry.id === command.id);
    if (!item) return;
    const allowed = {
      submit: item.publisherId === accountId && (item.canSubmit && item.status === 'assigned' ||
        allowReceipt && ['pending', 'approved', 'rejected'].includes(item.status)),
      approve: canReview(item, accountId) || allowReceipt && item.reviewerId === accountId && item.status === 'approved',
      reject: canReview(item, accountId) || allowReceipt && item.reviewerId === accountId && item.status === 'rejected',
      withdraw: item.canWithdraw,
    }[command.action];
    if (allowed) current = workTarget(item);
  }
  if (current && current.bindingId === target.bindingId && current.publicationId === target.publicationId &&
    current.mode === target.mode && current.sourceRevision === target.sourceRevision &&
    (current.profileRevision ?? null) === (target.profileRevision ?? null) &&
    current.roles.publisher.id === target.roles.publisher.id && current.roles.reviewer.id === target.roles.reviewer.id &&
    current.roles.recipient.id === target.roles.recipient.id) return current;
}

export type RecoverySelection = SharedServiceRecovery & ServiceVersion & {
  accountId: string;
  retainedName?: string;
  bindingId: string;
  publicationId: string;
  roles: Record<keyof ServiceRoles, string>;
};

function pin(value: unknown): value is string {
  return typeof value === 'string' && value.trim().length > 0;
}

function validRecovery(value: unknown): value is SharedServiceRecovery {
  if (!value || typeof value !== 'object') return false;
  const candidate = value as Partial<SharedServiceRecovery>;
  return pin(candidate.serverId) && typeof candidate.ownerAsPublisher === 'boolean' &&
    [candidate.publisherAssignmentId, candidate.reviewerAssignmentId, candidate.recipientAssignmentId]
      .every(id => id === null || pin(id)) &&
    (!candidate.ownerAsPublisher || candidate.publisherAssignmentId === null);
}

function keyCounts<T>(items: T[], key: (item: T) => string | undefined) {
  const counts = new Map<string, number>();
  for (const item of items) {
    const id = key(item);
    if (id) counts.set(id, (counts.get(id) ?? 0) + 1);
  }
  return counts;
}

// A repeated assignment ID or account cannot identify a unique participant.
export function eligibleServiceMembers(space: SharedServiceSpace, accountId: string) {
  const memberAccount = (member: SharedServiceSpace['members'][number]) =>
    typeof member.accountId === 'string' ? normalizeAccountId(member.accountId) : undefined;
  const byAccount = keyCounts(space.members, memberAccount);
  const byAssignment = keyCounts(space.members, member => member.assignmentId);
  return space.members.filter(member => {
    const id = memberAccount(member);
    return id && id !== accountId && pin(member.assignmentId) && member.assignmentId !== 'owner' &&
      byAccount.get(id) === 1 && byAssignment.get(member.assignmentId) === 1;
  });
}

export function recoveryIndex(data: SharedServicesDto, accountId: string) {
  const bindingCounts = keyCounts(data.managed, space => space.bindingId);
  const workCounts = keyCounts(data.work, item => item.id);
  const bindings = new Map(data.managed.flatMap(space => {
    if (bindingCounts.get(space.bindingId) !== 1 || !Array.isArray(space.sources) || !Array.isArray(space.members)) return [];
    const members = eligibleServiceMembers(space, accountId);
    const sourceCounts = keyCounts(space.sources, source => source.serverId);
    const revisionCounts = keyCounts(space.sources, source => source.sourceRevision);
    return [[space.bindingId, {
      space,
      sourceById: new Map(space.sources.filter(source => sourceCounts.get(source.serverId) === 1).map(source => [source.serverId, source])),
      sourceByRevision: new Map(space.sources.filter(source =>
        revisionCounts.get(source.sourceRevision) === 1 && sourceCounts.get(source.serverId) === 1
      ).map(source => [source.sourceRevision, source])),
      memberByAssignment: new Map(members.map(member => [member.assignmentId, member])),
    }]] as const;
  }));
  return { bindings, workCounts };
}

// Only the current owner's managed overview can identify an approved source.
export function approvedServerId(data: SharedServicesDto, accountId: string, item: SharedServiceWork, index: ReturnType<typeof recoveryIndex>) {
  if (typeof data.accountId !== 'string' || normalizeAccountId(data.accountId) !== accountId ||
    item.status !== 'approved' || !pin(item.id) || !pin(item.bindingId) || !pin(item.sourceRevision) ||
    !['anonymousHttp', 'localProfile'].includes(item.mode) || index.workCounts.get(item.id) !== 1) return;
  const source = index.bindings.get(item.bindingId)?.sourceByRevision.get(item.sourceRevision);
  if (!source || !pin(source.serverId) || source.mode !== item.mode ||
    (source.profileRevision ?? null) !== (item.profileRevision ?? null) ||
    (item.mode === 'localProfile' && !pin(item.profileRevision))) return;
  return source.serverId;
}

export function recoverySpace(data: SharedServicesDto, accountId: string, selection: RecoverySelection,
  index = recoveryIndex(data, accountId)) {
  if (typeof data.accountId !== 'string' || normalizeAccountId(data.accountId) !== accountId || selection.accountId !== accountId) return;
  const binding = index.bindings.get(selection.bindingId);
  if (!binding) return;
  const source = binding.sourceById.get(selection.serverId);
  if (!source || !pin(source.name) || !pin(source.sourceRevision) || source.sourceRevision !== selection.sourceRevision ||
    source.mode !== selection.mode || (source.profileRevision ?? null) !== (selection.profileRevision ?? null) ||
    (source.mode === 'localProfile' && !pin(source.profileRevision))) return;

  const { space, memberByAssignment } = binding;
  if (selection.ownerAsPublisher && selection.roles.publisher !== accountId) return;
  for (const role of ['publisher', 'reviewer', 'recipient'] as const) {
    const assignment = selection[`${role}AssignmentId`];
    if (assignment === null) continue;
    const member = memberByAssignment.get(assignment);
    if (!member || normalizeAccountId(member.accountId) !== selection.roles[role]) return;
  }
  // A retained delegated publisher cannot fill either of the other roles.
  // With no retained publisher the owner remains an explicit choice.
  return { space, source, canPrepare: memberByAssignment.size >= (selection.publisherAssignmentId ? 3 : 2) };
}

// The server chooses the *original* assignment IDs, including explicit nulls.
// We cross-check the authorized overview and never infer an assignment from an account or display name.
export function recoverWork(data: SharedServicesDto, accountId: string, item: SharedServiceWork, index = recoveryIndex(data, accountId)) {
  if (item.status !== 'stale' || item.canWithdraw !== true || !validRecovery(item.recovery) ||
    !pin(item.id) || !pin(item.bindingId) || !pin(item.sourceRevision) ||
    !['anonymousHttp', 'localProfile'].includes(item.mode) ||
    index.workCounts.get(item.id) !== 1) return;
  const publisher = typeof item.publisherId === 'string' && normalizeAccountId(item.publisherId);
  const reviewer = typeof item.reviewerId === 'string' && normalizeAccountId(item.reviewerId);
  const recipient = typeof item.recipientId === 'string' && normalizeAccountId(item.recipientId);
  if (!publisher || !reviewer || !recipient || new Set([publisher, reviewer, recipient]).size !== 3) return;
  const target = workTarget(item);
  const selection: RecoverySelection = {
    retainedName: target.name,
    serverId: item.recovery.serverId, ownerAsPublisher: item.recovery.ownerAsPublisher,
    publisherAssignmentId: item.recovery.publisherAssignmentId,
    reviewerAssignmentId: item.recovery.reviewerAssignmentId,
    recipientAssignmentId: item.recovery.recipientAssignmentId,
    accountId, publicationId: item.id, bindingId: item.bindingId,
    mode: item.mode, sourceRevision: item.sourceRevision, profileRevision: item.profileRevision ?? null,
    roles: { publisher, reviewer, recipient },
  };
  const match = recoverySpace(data, accountId, selection, index);
  if (!match) return;
  return { ...match, selection, target };
}

export function resolveRecovery(data: SharedServicesDto, accountId: string, selection: RecoverySelection) {
  const item = data.work.find(entry => entry.id === selection.publicationId);
  const current = item && recoverWork(data, accountId, item);
  if (current && current.canPrepare &&
    current.selection.serverId === selection.serverId &&
    current.selection.bindingId === selection.bindingId &&
    current.selection.accountId === selection.accountId &&
    current.selection.mode === selection.mode &&
    current.selection.sourceRevision === selection.sourceRevision &&
    current.selection.profileRevision === selection.profileRevision &&
    current.selection.ownerAsPublisher === selection.ownerAsPublisher &&
    current.selection.publisherAssignmentId === selection.publisherAssignmentId &&
    current.selection.reviewerAssignmentId === selection.reviewerAssignmentId &&
    current.selection.recipientAssignmentId === selection.recipientAssignmentId &&
    current.selection.roles.publisher === selection.roles.publisher &&
    current.selection.roles.reviewer === selection.roles.reviewer &&
    current.selection.roles.recipient === selection.roles.recipient) return current;
}

export function missingRecoveryRoles(selection: RecoverySelection) {
  return (['publisher', 'reviewer', 'recipient'] as const).filter(role =>
    !(role === 'publisher' && selection.ownerAsPublisher) && selection[`${role}AssignmentId`] === null);
}
