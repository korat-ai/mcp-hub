import type { SharedServiceAction, SharedServiceAssignment, SharedServiceMode, SharedServiceSpace, SharedServicesDto, SharedServiceWork } from '@/types/api';
import { normalizeAccountId } from './organizationSharing';

export type ServiceCommand = { action: 'assign'; assignment: SharedServiceAssignment }
  | { action: SharedServiceAction; id: string };

export interface ServiceConfirmation {
  command: ServiceCommand;
  target: ServiceTarget;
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
