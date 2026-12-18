# Membership, publication and access lifecycle

Proposed contracts for [the organization design](README.md). A Space remains
private until its owner explicitly upgrades it. All identifiers below are
opaque, server-resolved IDs. Names, email domains, URL slugs and caller-supplied
organization headers carry no authority.

## Ownership and storage

Use [Orleans grain identities](https://learn.microsoft.com/en-us/dotnet/orleans/grains/grain-identity)
for routing. Check the target's durable scope inside each operation. Existing
[Space, node, server and session contracts](../../src/Korat.GrainInterfaces/IGrains.cs)
retain their keys. Add versioned methods and records so older silos can
continue serving personal Spaces during deployment.

| Proposed responsibility | Durable identity and constraints |
| --- | --- |
| Organization grain | Organization ID. Owns SSO configuration references, role policy and department tree revisions. Serialize moves and reject cycles, missing parents and foreign IDs. |
| Directory connector and membership grains | Connector per organization and source. Membership per organization and user. Store source object ID, status, revision and membership generation. Constrain external IDs to their source. |
| Group and Space policy | Groups belong to one organization. Record direct inclusion and explicitly selected department subtrees separately. A Space binding references one organization. Assign a user or group to a Space role with a distinct assignment ID. |
| Publication review | One candidate per Space, service and revision. Persist submitter, reviewer, execution binding, target audience, decision and policy version. Keep the active revision pointer on the service. |
| Consumer and grant | Link a consumer to a verified principal, application and Space. Keep the existing grant ID. Add a scoped record tying it to the membership generation, eligible assignment paths, consent generation and approved revision. |
| Session and invalidation | Store the grant ID and relevant versions for each admitted backend. Persist revocation work keyed by operation ID and recipient. Keep the live session registry as an accelerator. |

Use composite foreign keys or equivalent transactional constraints to prevent
cross-organization joins. Index membership by subject, assignments by principal
and Space, and live sessions by consumer and grant. Enforce at most one active
grant per Space, consumer and server after checking existing data for
duplicates. Quarantine ambiguous bindings for review.

An eligible path records the assignment ID and the generations of the
membership edges that established it. Rejoining the same group creates a
new edge generation. Revalidate the path even if no cleanup worker ran
between removal and rejoin. Never recreate a revoked edge by reusing its
old identifier.

A grain coordinates a change. PostgreSQL commits the scoped mutation, version
increment, unique operation ID, audit intent and invalidation work together.
A retry with the same ID and same intent returns the recorded result. Reject
reuse for a different intent. Dispatch after commit and deduplicate recipients.
The current [audit contract](../../apps/Korat.Cloud/Security/Audit/IAuditLog.cs)
writes separately. Reliable projection of the new intents to that log needs
its own retry and reconciliation tests.

## People and directory changes

The [SCIM export import contract](directory-import.md) describes the first
implemented boundary, including the evidence a connector must provide and
how to handle an interrupted read.

An organization administrator configures an approved identity provider and
a directory connector. Verify the issuer and subject and bind them to an
internal account through an explicit linking flow. Require an organization
sign-in meeting its current SSO policy before granting organization access.
A personal session alone cannot satisfy that condition.

Use a source adapter for directory changes, initially [SCIM users and groups](https://www.rfc-editor.org/rfc/rfc7644.html).
Map department parentage only from an explicitly configured source. Treat
groups as flat in the first version. Include descendants only on assignments
that opt in. Preview the affected Spaces before a department move.

- Track source-owned attributes separately from local assignments. Deduplicate
  by connector, immutable object ID and revision. Resolve ambiguous ordering
  by reading the authoritative object again.
- Stage paged reconciliations and commit removals only from a complete,
  validated snapshot. Never infer deletion from a timeout or missing page.
  Apply explicit suspensions immediately. Local suspension takes precedence
  over positive directory updates until explicitly released.
- Configure a maximum freshness interval per connector. After expiry, deny
  access that depends on that source until reconciliation succeeds. Surface
  stale status and preserve independent local administration.
- Suspend or remove only the affected organization's membership. A rejoin
  creates a fresh generation. Transfer services under independent review or
  suspend them. Require a second active administrator before removing the
  last one through ordinary management. An external suspension still takes
  effect if it leaves no administrator. Use audited deployment recovery to
  appoint a replacement, without granting data access.

## Permissions and publication

| Role | Permitted action |
| --- | --- |
| Organization administrator | Manage directory and governance policy, assign scoped roles and recover administration. |
| Publisher | Submit and withdraw a revision in an assigned Space. |
| Reviewer | Accept or reject someone else's revision within the assigned review scope. |
| Space owner or delegated access manager | Invite a member and decide a consumer's request within the approved audience. |
| Member | Browse eligible services, authorize their client, request access and invoke granted operations. |
| Auditor | Inspect authorized metadata for a defined scope and retention period. |

Roles can coexist. Check separation of duties against the actual subject at
decision time. No administrative role grants a service call on its own.

An employee submits a candidate from an authenticated publisher or a validated
HTTP endpoint. Show reviewers the target Space, source, owner, capabilities,
intended audience, execution identity mode and a sanitized change summary.
Store secrets separately. Keep the review state independent of node presence
and the [server lifecycle](../../src/Korat.Domain/States.cs).

1. Move a draft to pending with an immutable revision. Bind it to the current
   definition digest, publisher, upstream principal binding, audience and
   policy version. The existing digest covers launch or endpoint configuration.
   It cannot attest to a binary or distinguish people behind a rotated secret.
2. Recheck the reviewer, submitter and revision in the decision transaction.
   Reject a stale decision. A rejection leaves the candidate unavailable.
   Only a current approval can activate a revision.
3. If the running definition changes, suspend access to that service until
   review and fresh grants. An independently staged candidate may leave the
   previous, unchanged revision serving. Changing the upstream principal also
   requires review. Rotation for the same verified binding retains its identity.
4. Reconcile initial publish, complete sync, HTTP edits and reconnect against
   the same policy. Preserve owner disable, soft retirement and deletion
   tombstones. A successful registration only confirms the service ID.

## End-user flow

The policy evaluator returns one of three service states. Hidden services
produce no catalog metadata. Requestable services expose a safe summary and
a request action. Granted services expose only the operations permitted by
the current policy. An offline service can still be visible to an eligible
member without accepting calls.

The proposed collection `GET /api/spaces/{spaceId}/catalog` returns only
eligible services, a safe display label, availability and the caller's access
state. Resolve the caller from authenticated context. Return the same missing
response for unknown and out-of-scope objects. List requestable services only
to their allowed audience. Filter before paging, counting or building
request-access stubs.

1. Accept a single-use, expiring invitation for the intended account and
   Space, or resolve an explicit group assignment. Check active membership,
   directory freshness and role on the selected Space.
2. At consent, offer eligible Spaces. Preserve the existing exact resource
   audience for `/mcp` and `/mcp/{space}`, the signed Space claim, OAuth scope,
   PKCE and refresh safeguards. Validate again on code redemption, refresh and
   each request. Follow the [OAuth security guidance](https://www.rfc-editor.org/rfc/rfc9700.html).
3. For a human, derive the existing OAuth consumer from client ID, **calling
   user** and Space. This preserves the owner's ID and separates two users of
   the same client registration. Keep the owner as a separate property.
   Require fresh consent after consent revocation and reject stale grants
   even if the deterministic consumer ID is reused.
4. A manager approves one request for that consumer and service. Bind the
   grant to the approved revision and current eligibility paths. Concurrent
   attempts must converge on one decision. Adding a new group later cannot
   resurrect an old grant.
5. Check the current policy before discovery, every backend open, dispatch,
   retry and delivery. Include tools, prompts, resources, templates, reads,
   subscriptions, SSE and queued notifications. Match the active membership,
   assignment, approval, audience, consent, consumer, grant and definition.
   Apply any stricter per-tool policy separately. If a transport cannot
   enforce a required rule, keep it unavailable for that service.

## Revocation and races

| Change | Scope of the effect |
| --- | --- |
| Revoke a grant | Close only its backend sessions. Remove cached routes and subscriptions for that service. Keep unrelated services usable. |
| Remove one assignment | Recompute the originally approved paths. Retain the grant only if an independent approved path remains live. |
| Revoke a client consent | Deny that subject, application and Space binding. Revoke related authorizations and tokens and terminate its MCP sessions. |
| Suspend a member | Deny every binding of that membership generation across affected Spaces, including refresh and existing streams. Preserve other organizations and personal access. |
| Withdraw a publication | Block that revision for all consumers and drain its sessions. |

The commit establishes the new decision. Recheck durable versions when
opening a session and before releasing results after an await. A policy read
that starts after revocation commits must deny the affected path even if an
invalidation has yet to arrive. Fence session registration with a final
version check. Record pending termination until affected gateways acknowledge
or their leases expire. Reconcile after a silo restart, since the current
[consumer registry](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpConsumerSessionsGrain.cs)
holds an in-memory snapshot. Stop delivery on uncertain policy or a lost
lease. Already delivered bytes and upstream effects cannot be recalled.

## Upgrade and rollback

1. Add scoped tables and indexes. Leave existing owner rows and role values
   readable by old replicas. Validate a unique default and matching owner
   membership per provisioned user. Stop on inconsistencies.
2. Deploy readers and gates to every replica first. Compare owner decisions
   against existing behavior without granting new access. Fence older
   gateways from shared data before enabling any upgrade.
3. Show the owner an inventory of affected services, grants, upstream
   identities and clients. On confirmation bind **the same Space ID** to
   one organization. Preserve its slug, encryption key references, owner
   and matching owner grants. Retain owner-only visibility until each
   service is independently approved for sharing. Require review or block
   any incompatible binding. Never copy the owner's credentials to members.
4. If upgrading the default, preserve its owner mapping. Apply the new
   policy to legacy REST, runtime enrollment, grant management and OAuth
   paths too. An ownership transfer must preserve one personal default per
   account and move old clients through explicit reauthorization.
5. To roll back, stop new sharing, revoke shared bindings, drain sessions
   and verify denial before detaching. Restore a personal Space only after
   verifying owner rights and removing organization-only service access.
   Preserve audit and revocation history. Keep a policy-aware build in
   place while any shared data remains. Never reopen access by merely
   disabling a feature flag or restoring a stale database snapshot.
