// Mirror the JSON shape produced by apps/Korat.Cloud/Web/Endpoints.cs.
// If a field is renamed server-side, the build here breaks immediately — that
// is the design.
//
// RECONCILIATION NOTES (vs. plan template):
//
// NodeStatus: /api/space returns raw Offline/Online plus LastSeenAt/serverTime.
//   Consumers derive effective presence with lib/presence.ts.
//
// McpServerStatus mirrors every current domain value.
//
// SessionStatus: domain enum has Opening/Active/Closing/Closed/Failed/Denied.
//   The /api/sessions endpoint projects s.Status directly (enum name as string).
//
// GrantDto and SessionDto mirror the explicit anonymous projections in Endpoints.cs.
//   Those projections intentionally flatten most IDs to strings.
//
// JsonStringEnumConverter is registered globally in Program.cs
//   (builder.Services.ConfigureHttpJsonOptions) so all enum fields are serialized
//   as string names on every HTTP endpoint, not integers.

import type { McpServerAuthMode } from './mcpServers';

/** ASP.NET serializes our readonly record struct ID types as { value: string }. */
export interface IdValue { value: string; }

export type NodeStatus = 'Online' | 'Offline';
export type NodeKind = 'publisher' | 'agent';
export type McpServerStatus = 'Published' | 'Disabled' | 'Unavailable' | 'NeedsReauth';
export type AccessRequestStatus =
  | 'Pending' | 'Approved' | 'Denied' | 'Expired' | 'Canceled';
export type GrantStatus = 'Active' | 'Revoked';
export type SessionStatus = 'Opening' | 'Active' | 'Closing' | 'Closed' | 'Failed' | 'Denied';
/** 025: derived liveness — raw status, or 'Stale' when Active/Opening but a participant node is offline. */
export type SessionEffectiveStatus = SessionStatus | 'Stale';
export type SessionCloseReason =
  | 'Completed'
  | 'Revoked'
  | 'ServerDisabled'
  | 'ServerUnavailable'
  | 'PublisherOffline'
  | 'PayloadLimitExceeded'
  | 'CryptoFailure'
  | 'UserClosed'
  | 'ServiceRestart'
  | 'Error'
  | 'Abandoned';

// ── /api/space ────────────────────────────────────────────────────────────────
// Projected as anonymous object: Id, DisplayName, nodes[], mcpServers[],
// pendingAccessRequests[]. ASP.NET camelCases all properties.
// Strongly-typed Id structs serialize as { "value": "…" } — use IdValue.

export interface NodeDto {
  id: IdValue;
  displayName: string;
  status: NodeStatus;
  /** Node kind as returned by /api/space. Absent on older server versions → treat as 'publisher'. */
  kind?: NodeKind;
  lastSeenAt: string | null;
  /** Creation time used as the fallback age for never-seen cleanup; absent on older clouds. */
  createdAt?: string;
  /**
   * node-visibility-doctor (2026-07-02): host metadata collected from NodeHello, refreshed on
   * every heartbeat. Null when never sent (e.g. a legacy CLI) or not yet reported.
   */
  hostname?: string | null;
  os?: string | null;
  arch?: string | null;
  cliVersion?: string | null;
  /** Owner-editable note (≤500 chars), set via PATCH /api/nodes/{id}. Null when never set. */
  note?: string | null;
}

export interface McpServerDto {
  id: IdValue;
  displayName: string;
  status: McpServerStatus;
  /** Publisher requirement only. Older Hubs may omit this field. */
  encryptedOnly?: boolean | null;
  /**
   * Increment 1 (HTTP MCP direct-to-Space): null for an `http_cloud` server — it has no
   * publisher node at all (PublisherNodeId is "" server-side by design, projected as null).
   * Every consumer MUST null-guard before calling getIdValue()/rendering a node link.
   */
  publisherNodeId: IdValue | null;
  lastSeenAt: string | null;
  /** Whether the publisher daemon currently asserts this server (021). */
  isAsserted: boolean;
  /** Raw publisher node id string (021). Null for `http_cloud` (Increment 1). */
  publisherNodeName: string | null;
  /** ISO-8601 datetime of the publisher node's last heartbeat, or null (021, or http_cloud). */
  publisherNodeLastSeenAt: string | null;
  /** Raw status of the publisher node ("Online" | "Offline"), or null (021, or http_cloud). */
  publisherNodeStatus: string | null;
  /** Increment 1 (HTTP MCP direct-to-Space, Finding 16 M5): "Stdio" | "http_cloud". */
  transport: string;
  /** The settings of an `http_cloud` server. The secret itself never comes back, only its ending. */
  remoteUrl?: string | null;
  authMode?: McpServerAuthMode | null;
  authHeaderName?: string | null;
  hasSecret?: boolean;
  secretHint?: string | null;
}

/** Р27: what a server's launch definition was before it most recently changed. */
export interface DefinitionChangeDto {
  changedAt: string;
  previousCommand?: string | null;
  previousArguments?: string | null;
  currentCommand?: string | null;
  currentArguments?: string | null;
}

/**
 * The server definition a decision on a pending request applies to. `digest` goes back with the
 * approval, so a server that changed in the meantime is refused instead of approved unseen.
 */
export interface ServerDefinitionDto {
  digest: string;
  transport: string;
  /** Where the server is reached; null for a server published by a runtime. */
  remoteUrl: string | null;
}

/** One row of GET /api/access-requests; the rest of the row repeats AccessRequestSummaryDto. */
export interface PendingAccessRequestDto {
  id: IdValue;
  /** The overview uses only its presence. The comparison belongs on the detail page. */
  definitionChange?: DefinitionChangeDto | null;
  /** Currently older_hub_approval; absent on older servers. */
  reapprovalReason?: string | null;
  /** Absent on older servers and when the server no longer exists. */
  definition?: ServerDefinitionDto | null;
}

export interface AccessRequestSummaryDto {
  /** Currently older_hub_approval; unknown reasons also require review. */
  reapprovalReason?: string | null;
  /** The Space overview signals a change without exposing launch arguments. */
  hasDefinitionChange?: boolean;
  id: IdValue;
  consumerId: IdValue;
  /** 028: resolved display name; falls back to short id when unavailable. */
  consumerDisplayName?: string;
  mcpServerId: IdValue;
  /** 028: resolved display name; falls back to short id when unavailable. */
  mcpServerDisplayName?: string;
  /**
   * O2: publisher node display name (mirrors AccessRequestDto.publisherNodeName on the detail
   * endpoint). Falls back to short id when unavailable; absent on older server versions.
   */
  publisherNodeName?: string | null;
  status: AccessRequestStatus;
  requestedAt: string;
  /**
   * Р27: present only when this server's launch definition changed after a previous approval.
   * Its presence is the reason the owner is being asked again — Р26 suspends permissions when a
   * re-publish changes what runs behind an approved name. Rendering it as a plain "changed" note
   * would defeat the purpose: the owner has to see the old and new command side by side, or the
   * safe default becomes a reflexive yes.
   */
  definitionChange?: DefinitionChangeDto | null;
}

export interface SpaceDto {
  id: IdValue;
  /** Same signed-in user as /api/auth/me. Absent on older servers. */
  viewerId?: string;
  displayName: string;
  nodes: NodeDto[];
  mcpServers: McpServerDto[];
  pendingAccessRequests: AccessRequestSummaryDto[];
  /**
   * UTC ISO-8601 timestamp from the server at response time.
   * Used by the frontend to compute clock-skew-safe presence age.
   * Absent on older server versions — treat as undefined; degrade gracefully.
   */
  serverTime?: string;
  /**
   * Seconds after which a node's lastSeenAt is considered stale (presence = Offline).
   * Matches NodePresenceRules.StaleThreshold on the server.
   * Absent on older server versions — default to 90.
   */
  presenceStaleSeconds?: number;
}

// ── /api/access-requests/:id ─────────────────────────────────────────────────
// Projected as anonymous object with explicit lowercase field names.
// This endpoint already unwraps the Id structs to plain strings in
// Web/Endpoints.cs. The API adapter maps agentClientId to consumerId.

export interface AccessRequestDto {
  /** Currently older_hub_approval; unknown reasons also require review. */
  reapprovalReason?: string | null;
  /** Returned only for a pending request whose server definition changed. */
  definitionChange?: DefinitionChangeDto | null;
  /** Returned only while the request is pending; absent on older servers. */
  definition?: ServerDefinitionDto | null;
  id: string;
  status: AccessRequestStatus;
  consumerId: string;
  agentNodeId: string;
  agentNodeName: string;
  mcpServerId: string;
  mcpServerName: string;
  /** Increment 1 (HTTP MCP direct-to-Space): null when mcpServerId is an http_cloud server —
   * no publisher node exists at all. Consumers MUST null-guard before rendering a node link. */
  publisherNodeId: string | null;
  publisherNodeName: string | null;
  requestedAt: string;
}

// ── /api/grants ──────────────────────────────────────────────────────────────
// Explicit projection from MapGrantEndpoints. IDs are flat strings and internal
// ownership/audit fields are deliberately omitted. The adapter maps agentClientId to consumerId.

export interface GrantDto {
  id: string;
  consumerId: string;
  mcpServerId: string;
  /** Resolved agent display name (consumerId → node DisplayName). Fall back to short id if absent. */
  agentName?: string;
  /** Resolved MCP server display name (mcpServerId → McpServer.DisplayName). Fall back to short id if absent. */
  serverName?: string;
  status: GrantStatus;
  approvedAt: string;
  revokedAt: string | null;
}

// ── POST /api/access-requests/:id/approve ────────────────────────────────────
// approve endpoint hand-projects grant.Id.Value → string and grant.Status.ToString()
// → GrantStatus name (safe because JsonStringEnumConverter is registered globally).

/** Response shape from POST /api/access-requests/{id}/approve. */
export interface ApproveAccessRequestResponseDto {
  id: string;        // approve endpoint hand-projects grant.Id.Value → string
  status: GrantStatus;  // grant.Status.ToString() → GrantStatus name (now safe with global JsonStringEnumConverter)
}

// ── /api/auth/me ─────────────────────────────────────────────────────────────
// GET + PUT /api/auth/me — account self-service identity response.

export interface ProviderLinkDto {
  provider: string;
  externalId: string;
  linkedAt: string;
}

export interface PendingEmailChangeDto {
  newEmail: string;
  expiresAt: string; // ISO-8601
}

export interface SharingInvitationDto {
  id: string;
  spaceId: string;
  spaceName: string;
  organizationId: string;
  organizationName: string;
  recipientId: string;
  recipientName?: string | null;
  status: 'pending' | 'accepted';
  expiresAt?: string | null;
  assignmentCheck?: {
    state: 'matched' | 'unconfirmed' | 'reinvite';
    checkedAt: string; // UTC ISO-8601, server check time
  } | null;
}

export interface SharingSpaceDto {
  spaceId: string;
  name: string;
  organizationId: string | null;
  bindingId: string | null;
  needsReset?: boolean;
}

export type DirectorySnapshotState = 'current' | 'stale' | 'unconfirmed';

export type DirectoryAttemptOutcome = 'unavailable' | 'notIncluded' | 'notYetActive' | 'expired'
  | 'revoked' | 'noChanges' | 'completed' | 'invalidExport' | 'sourceUnavailable' | 'writeUnconfirmed';

export interface OrganizationDirectoryStatusDto {
  checkedAt: string;
  snapshot?: {
    observedAt: string;
    validUntil: string;
    state: DirectorySnapshotState;
  } | null;
  lastAttempt?: {
    finishedAt: string;
    outcome: DirectoryAttemptOutcome;
  } | null;
}

export interface OrganizationSharingDto {
  accountId: string;
  organizations: Array<{ id: string; name: string; directory?: OrganizationDirectoryStatusDto | null }>;
  ownedSpaces: SharingSpaceDto[];
  sent: SharingInvitationDto[];
  received: SharingInvitationDto[];
}

export interface EmployeeAccessScope {
  accountId: string;
  organizationId: string;
  memberId: string;
}

export interface DirectoryMembershipEntry {
  id: string;
  name: string | null;
}

export interface DirectoryMembershipPage {
  observedAt: string;
  validUntil: string;
  departmentCount: number;
  groupCount: number;
  offset: number;
  departments: DirectoryMembershipEntry[];
  groups: DirectoryMembershipEntry[];
}

export interface EmployeePublicationImpactDto {
  approvedPublications: number;
  otherRecipients: number;
  pendingReviews: number;
}

export interface EmployeeAccessDto extends EmployeeAccessScope {
  organizationName: string;
  memberName: string | null;
  version: string;
  paused: boolean;
  directoryState: 'local' | 'current' | 'stale' | 'suspended';
  directoryMembership?: DirectoryMembershipPage;
  publicationImpact?: EmployeePublicationImpactDto;
}

export interface SharingOperationIdentity {
  operationId: string;
  accountId: string;
}

export interface SharingRemovalScope extends SharingBinding {
  accountId: string;
  spaceId: string;
}

export interface SharingRemovalSummary {
  assignmentId: string;
  recipientName?: string | null;
  closedAt: string;
  status: 'pending' | 'incomplete' | 'completed' | 'no_grants' | 'cancelled';
  issuanceCount: number;
  serviceCount: number;
  completedAt?: string | null;
}

export interface SharingRemovalEntry {
  serviceName?: string | null;
  clientName?: string | null;
  issuedAt: string;
  status: 'pending' | 'incomplete' | 'completed';
  checkedAt?: string | null;
  completedAt?: string | null;
  reason?: 'history' | 'confirmation' | 'timeout' | 'checking' | null;
}

export interface SharingRemovalPage {
  items: SharingRemovalSummary[];
  next?: string | null;
}

export interface SharingRemovalDetailsPage {
  summary: SharingRemovalSummary;
  items: SharingRemovalEntry[];
  next?: string | null;
}

export type SharedServiceMode = 'anonymousHttp' | 'localProfile';

export type ServiceRequestStatus = 'pending' | 'approved' | 'denied' | 'withdrawn' | 'expired';
export type ServiceRequestAction = 'approve' | 'deny' | 'withdraw' | 'revoke';

export interface ServiceRequestDto {
  id: string;
  version: string;
  status: ServiceRequestStatus;
  withdrawalCheck?: string;
  canRevokeApproval?: true;
  confirmation?: 'returnToApp' | 'confirmed' | 'otherConfirmed' | 'unavailable' | null;
  /** The confirmed access outlives the request's own deadline. */
  accessUntilRevoked?: true | null;
  connectionAttemptRecorded?: true | null;
  employeeId: string;
  employeeName: string | null;
  ownerId: string;
  ownerName: string | null;
  clientId: string;
  clientName: string;
  callbackNumber?: number | null;
  organizationName: string;
  spaceName: string;
  publicationId: string;
  revision: string;
  name: string;
  mode: SharedServiceMode;
  approvedAt: string;
  resource: string;
  offlineAccess: boolean;
  submittedAt: string;
  expiresAt: string;
}

export interface ServiceRequestsDto {
  accountId: string;
  registrationChanged?: boolean;
  sent: ServiceRequestDto[];
  received: ServiceRequestDto[];
}

export interface SharedServiceSummary {
  id: string;
  spaceName: string;
  name: string;
  mode: SharedServiceMode;
}

export interface CodexWorkProfile {
  cliVersion: '0.144.5';
  clientId: string;
  callbackPort: number;
  requestId?: string;
  requestVersion?: string;
}

export interface SharedServiceListing extends SharedServiceSummary {
  accountId: string;
  organizationName: string;
  revision: string;
  approvedAt: string;
  requestEndpoint?: string;
  codexWorkProfile?: CodexWorkProfile;
}

export interface CatalogService {
  id: string;
  name: string;
  mode: 'http' | 'local';
  action: 'setup' | 'offline';
}

export interface CatalogDto {
  accountId: string;
  owned: {
    spaceId: string;
    spaceName: string;
    services: CatalogService[];
  };
  shared: {
    status: 'disabled' | 'signIn' | 'ready';
    services: SharedServiceSummary[];
  };
}

export interface SharedServiceWork extends SharedServiceSummary {
  bindingId: string;
  retainedSourceName?: string | null;
  recovery?: SharedServiceRecovery;
  sourceRevision: string;
  profileRevision?: string | null;
  publisherId: string;
  publisherName?: string | null;
  reviewerId: string;
  reviewerName?: string | null;
  recipientId: string;
  recipientName?: string | null;
  spaceOwner?: { accountId: string; displayName: string | null };
  status: 'assigned' | 'pending' | 'approved' | 'rejected' | 'stale';
  canSubmit: boolean;
  canDecide: boolean;
  canWithdraw: boolean;
  reviewChanges?: string[] | null;
}

export interface SharedServiceRecovery {
  serverId: string;
  ownerAsPublisher: boolean;
  publisherAssignmentId: string | null;
  reviewerAssignmentId: string | null;
  recipientAssignmentId: string | null;
}

export interface SharedServiceMember {
  assignmentId: string;
  accountId: string;
  displayName?: string | null;
}

export interface SharedServiceSpace {
  bindingId: string;
  spaceName: string;
  members: SharedServiceMember[];
  sources: Array<{
    serverId: string;
    sourceRevision: string;
    profileRevision?: string | null;
    name: string;
    mode: SharedServiceMode;
  }>;
}

export interface SharedServicesDto {
  accountId: string;
  managed: SharedServiceSpace[];
  work: SharedServiceWork[];
  catalog: SharedServiceSummary[];
}

export interface SharedServiceAssignment {
  bindingId: string;
  serverId: string;
  sourceRevision: string;
  profileRevision?: string;
  publisherAssignmentId: string | null;
  reviewerAssignmentId: string;
  recipientAssignmentId: string;
}

export type SharedServiceAction = 'submit' | 'approve' | 'reject' | 'withdraw';

export interface SharingBinding {
  organizationId: string;
  bindingId: string;
}

export type SharingOrganizationChoice = { organizationId: string } | { organizationName: string };

/** Current, server-confirmed service permission of an employee application. */
export interface EmployeeGrant {
  activationId: string;
  grantId: string;
  employeeId: string;
  employeeName: string | null;
  clientId: string;
  clientName: string;
  organizationId: string;
  organizationName: string;
  spaceId: string;
  spaceName: string;
  serverId: string;
  serviceName: string;
  publicationId: string;
  executionBinding: string;
  mode: 'anonymousHttp' | 'localProfile';
  issuedAt: string;
  /** Null when the access lasts until it is revoked. */
  expiresAt: string | null;
}

interface EmployeeGrantSnapshot {
  accountId: string;
  checkedAt: string;
  recheckAt: string;
}

export interface EmployeeGrantPage extends EmployeeGrantSnapshot {
  grants: EmployeeGrant[];
  next: string | null;
}

/** Evidence available at the time of an exact owner permission check. */
export interface EmployeeGrantActionList {
  status: 'verified' | 'observed' | 'unconfirmed' | 'unsupported' | 'refreshRequired';
  lastCompletedAt: string | null;
}

export interface EmployeeGrantDetails extends EmployeeGrantSnapshot {
  grant: EmployeeGrant;
  actionList?: EmployeeGrantActionList;
}

export interface EmployeeGrantByRequest extends EmployeeGrantDetails {
  requestId: string;
}

export type EmployeeActionStatus = 'noBaseline' | 'added' | 'removed' | 'same' | 'sameAfterGap' | 'changed';
export type EmployeeActionChange = 'inputSchema' | 'outputSchema' | 'titles' | 'annotations' | 'other';

export type EmployeeActionProjection = 'legacy' | 'separateTitles' | 'fieldChanges';

export interface EmployeeActionSource {
  title: string | null;
  /** Present only with the extended projections. */
  annotationTitle?: string | null;
  readOnlyHint: boolean | null;
  destructiveHint: boolean | null;
  idempotentHint: boolean | null;
  openWorldHint: boolean | null;
}

export interface EmployeeActionFieldChange {
  name: string;
  previousRequired: boolean | null;
  currentRequired: boolean | null;
  definitionChanged: boolean;
}

export type EmployeeActionFieldSummary =
  | { unavailable: true }
  | { items: EmployeeActionFieldChange[]; omittedCount: number; otherChanges: boolean };

export interface EmployeeActionRow {
  name: string | null;
  status: EmployeeActionStatus;
  changes: EmployeeActionChange[];
  current: EmployeeActionSource | null;
  previous: EmployeeActionSource | null;
  inputFields?: EmployeeActionFieldSummary;
  outputFields?: EmployeeActionFieldSummary;
}

export interface EmployeeActionComparison {
  /** All three fields are present together only in the extended projection. */
  projection?: 'separateTitles' | 'fieldChanges';
  hintPolicy?: 'asReported';
  callScope?: 'service';
  offset: number;
  totalCount: number;
  unfilteredTotalCount?: number;
  changesOnly?: true;
  hasBaseline: boolean;
  rows: EmployeeActionRow[];
  next: string | null;
}

export interface EmployeeGrantActions extends EmployeeGrantDetails {
  comparison: EmployeeActionComparison | null;
}

export interface MeDto {
  employeeGrantReviewEnabled?: boolean;
  userId: string;
  displayName: string | null;
  primaryEmail: string;
  /**
   * OAuth providers linked to this account.
   * Optional for compatibility with earlier responses that omitted providers.
   */
  providers?: ProviderLinkDto[];
  /** Non-null when there is an outstanding unconfirmed email-change request. */
  pendingEmailChange: PendingEmailChangeDto | null;
}

// ── /api/cli/tokens ──────────────────────────────────────────────────────────
// GET /api/cli/tokens — list of issued CLI tokens for the authenticated user.

export interface CliTokenDto {
  id: string;
  name: string;
  createdAt: string;
  lastUsedAt: string | null;
  expiresAt: string | null;
}

// ── /api/sessions ─────────────────────────────────────────────────────────────
// Projected as anonymous object. s.Id is a SessionId struct → { "value": "…" }.
// The API adapter maps agentClientId to consumerId. s.Status is a SessionStatus enum → string name.
// s.CloseReason is a SessionCloseReason? enum → string name or null (not integer).

export interface SessionDto {
  id: IdValue;
  /** End-to-end mode reported for this session, independent of the server requirement. */
  encrypted?: boolean | null;
  /** Raw agent-client id (Agent-DX: id-based cross-nav to /grants?agent=). */
  consumerId: string;
  /** Resolved agent display name. Fall back to short session id if absent. */
  agentName?: string;
  /** Raw MCP server id (Agent-DX: id-based cross-nav to /grants?server=). */
  mcpServerId: string;
  /** Resolved MCP server display name. Fall back to short session id if absent. */
  serverName?: string;
  /**
   * Raw publisher-node id (Agent-DX: id-based cross-nav to /servers?node=). Increment 1 (HTTP
   * MCP direct-to-Space): null for a session against an http_cloud server — no publisher node
   * exists at all. Consumers MUST null-guard before calling getIdValue()/rendering a node link.
   */
  publisherNodeId: string | null;
  /** Resolved publisher-node display name. Fall back to short node id if absent. Null for
   * http_cloud (Increment 1). */
  publisherNodeName?: string | null;
  status: SessionStatus;
  /** 025: derived liveness from participant-node presence; render this, not raw `status`. */
  effectiveStatus: SessionEffectiveStatus;
  startedAt: string;
  endedAt: string | null;
  bytesClientToServer: number;
  bytesServerToClient: number;
  closeReason: SessionCloseReason | null;
}

// ── PATCH /api/nodes/{id} ────────────────────────────────────────────────────
// node-visibility-doctor (2026-07-02): owner-editable Note. Mirrors
// NodeEndpoints.MapNodeEndpoints's PatchNodeRequest body / anonymous response projection
// (apps/Korat.Cloud/Web/Endpoints.cs).

export interface PatchNodeRequest {
  /** null clears the note. */
  note: string | null;
}

export interface PatchedNodeDto {
  id: IdValue;
  displayName: string;
  note: string | null;
  updatedAt: string;
}

// ── /api/oauth/consents ─────────────────────────────────────────────────────────
// Space-MCP inc-2a, Task 8: owner console — OAuth consents (OpenIddict permanent
// authorizations carrying the korat:space property) for the signed-in owner. The endpoint
// hand-projects an anonymous object (see OAuthConsentEndpoints.cs) — plain strings, no
// IdValue-wrapped id structs.

export interface OAuthConsentDto {
  id: string;
  clientId: string | null;
  /** Both the display name and clientId can be missing for a removed application. */
  clientDisplayName: string | null;
  spaceId: string;
  /** Resolved Space display name. Falls back to spaceId. */
  spaceName: string;
  createdAt: string | null;
}

// ── /api/version ──────────────────────────────────────────────────────────────
// Build/runtime metadata for the console version footer (authenticated-only).
export interface VersionDto {
  commit: string;
  environment: string;
  region: string | null;
  machineId: string | null;
  imageRef: string | null;
  serverTimeUtc: string;
}
