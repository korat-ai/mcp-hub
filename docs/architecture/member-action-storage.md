# Saving an owner's action choices

Decision for [#337](https://github.com/korat-ai/mcp-hub/issues/337), scoped to
an isolated PostgreSQL installation. Keep the repository internal. Leave the
[owner card](employee-grant-review.md), public endpoints, capture settings,
discovery and calls unchanged. No serving installation may enable restrictions.

Marina approves reading a release guide for Anna's app. Saving against an old
review must ask Marina to review again. A later change to publishing alone
can leave the reading choice valid for a **fresh** request. A new grant for
Anna or a grant for Boris starts independently.

## One explicit policy per employee grant

Use the exact admitted `(ActivationId, GrantId)` pair, with a foreign key to
[MemberActivations](../../src/Korat.Persistence/MemberActivation.cs).
`MemberActionPolicies` keeps one row per activation with `FormatVersion = 1`,
mode `serviceWide` or `restricted`, a unique nonempty revision and the
decision. Verify both directions of the grant link. Match the original
request, organization, Space, owner, employee, client registration, consumer,
service, activation version, publication, source revision and execution binding
against the server's [current scope](../../apps/Korat.Cloud/Mcp/Space/MemberActionPolicy.cs).
Never look up a replacement by name, consumer or server.

| Stored state | Reader result after current service authorization |
| --- | --- |
| Explicit service-wide, no rules | Continue through the ordinary service checks. No observation required. |
| Restricted, empty selection | No eligible actions. |
| Restricted, valid selection | Require the exact verified service pin including its stamp, fresh evidence and the selected original name and generation. |
| Absent, unreadable, malformed, unsupported or mismatched | Withhold access. A retry may obtain a fresh read. |

Store the bounded set of original names and durable generation UUIDs together.
Match names ordinally, without trimming, case folding or normalization. Reject
the whole set on invalid UTF-8, blank or duplicate names, missing or repeated
generations, over 10,000 rules or over 8 MiB of names. A restricted set uses
4 to 8,588,612 bytes including the count, lengths and generations. Validate
the bound before decoding. A zero count is an explicit empty choice. Only
`serviceWide` has null rules. Keep descriptions, annotations and schemas in
the optional [observation store](member-tool-observations.md). A hint never
grants access.

### Issuance and migration

Backfill the existing employee pairs explicitly as service-wide, including
retired pairs for history. Personal grants have a null `MemberActivationId`
and stay outside this store. Verify coverage in both directions against the
grant and activation tables. Reject inconsistent links. Never repair missing
policies on read. A retired grant stays unusable.

In the first migration, serialize the backfill with issuance and install a
row trigger on `Grants` after insert for non-null `MemberActivationId`.
[Issuance](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Activation.cs)
inserts the activation first. The [forward foreign key](../../src/Korat.Persistence/Migrations/20261214123023_AddMemberActivations.cs)
checks this immediately and the reverse key checks the grant at commit.
Initialize a new service-wide revision in that transaction from the exact
pair and request. Do not use a SQL default or depend on an observation or
an already inserted OAuth authorization. Only this initial state can omit
the service stamp. Every owner edit records the verified stamp, including
a return to service-wide access. Readers always rebuild the live scope.
Rollback of issuance leaves no policy. Reissue never copies an earlier choice.

The [enrollment migration](member-action-enrollment.md) preserves this
initializer for compatible approvals. For a restricted approval the issuer
must instead save an empty restricted policy with the verified stamp in
the activation transaction. An owner may change individual choices on that
grant. Service-wide access requires a new, explicitly compatible approval.

## Save protocol

The internal `ReviewMemberActionsAsync` returns a checked decision and
expectations for `SaveMemberActionsAsync`. The change supplies an operation
ID, the expected scope, policy revision, witness key (including observation
revision and snapshot ID), execution ID, change version, `SnapshotDigest`
and the full new choice. These values narrow the lookup. They cannot grant
permission.

1. Derive authority from the authenticated owner. Follow
   [employee grant review](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.EmployeeGrants.cs)
   to validate the session and SSO login, resolve the grant with
   [ReadVerifiedMemberAsync](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.LiveBinding.cs)
   and require `Owner.Matches(caller)`. A reviewer, publisher or deployment
   operator has no implicit editing rights. Check for an authorized retry
   before requiring a new observation.
2. For a new edit, obtain the [review candidate and live checks](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.EmployeeLists.cs)
   for the covered anonymous HTTP binding. Close the database transaction
   before checking the aggregator and worker twice. Require agreement on the
   exact receiver, session, connection, execution, stream and change version.
   Reject a changed review even if every selected name still exists. A display
   label or page cursor cannot attest to a review.
3. In one short [read committed transaction](https://www.postgresql.org/docs/16/transaction-iso.html#XACT-READ-COMMITTED)
   take the locks below and repeat the checks against the original candidate.
   Use fresh reads after waits. Preserve the isolation guards on existing
   [session reads and openings](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.SessionWrite.cs).
   Share their validation logic without substituting a weaker transaction
   for either path. Do no remote work while holding locks.
4. Compare the SHA-256 digest of all locked current snapshot bytes with
   `SnapshotDigest` from the review. A byte change under the same ID also
   requires a new review. Decode the snapshot once. Verify every requested
   generation against its exact original name. Check the receipt again, then
   [conditionally update](https://learn.microsoft.com/en-us/ef/core/saving/concurrency)
   the exact policy at the expected revision. Require one affected row.
   Mint a new UUID for every accepted edit, even for identical choices or
   a change followed by restoration. A competing editor must review again.
   Never rebase a rejected command onto the winner's revision.
5. Write the receipt and stage one audit event in the
   [same transaction](https://learn.microsoft.com/en-us/ef/core/saving/transactions).
   After the audit wait and all writes, recheck authority, evidence and time
   immediately before commit. Roll back the entire edit on any failure.
   Publish the audit mirror only after commit. A lost acknowledgement leaves
   the outcome uncertain until checked by operation ID.

### Lock order and freshness

Acquire the owner session, user and login as in `ValidatePublicationCallerAsync`.
Follow the [opening](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Opening.cs)
and [exchange order](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ExchangeLocks.cs).

1. Pin registration, Space and sole owner, SSO authority, organization, Space
   binding, assigned invitations, users, logins and membership generations.
   Keep the existing deterministic order within each set. Recheck both
   ownership records and the [bound publication participants](../../src/Korat.Persistence/EfOrganizationSharing.Publications.cs),
   including the owner's administration epoch. `SpaceMembers` has a key on
   Space and user. Locking the current owner alone cannot exclude insertion
   of another owner. Repeat the sole-owner check after waits. Any new path
   for adding owners must serialize with changes to the Space.
2. Pin publication, source and execution identity, request, activation and
   active grant, consent decisions and proofs, then OAuth authorization.
   Take `FOR UPDATE` on the activation at first acquisition.
3. Pin the consumer registration before its receiver. Take `FOR UPDATE` on
   the session receipt **before** locking the active session, in the order
   used by [session closure](../../src/Korat.Persistence/EfMetadataRepository.SessionState.cs).
   A closing session must be able to finish sealing its receipt. Reject
   a sealed receipt. Pin the running execution, read head, stream and
   observation. Require complete execution coverage.
   Read the current policy and receipt for the operation before staging audit.
   Acquire the audit head last. Bound waits and abort on contention or a
   failed check. A bounded retry must start with a fresh context.

An absent head or gap supplies no row to lock. The [foreign keys](../../src/Korat.Persistence/Migrations/20261222033840_AddMemberToolObservations.cs)
reference the activation and session receipt respectively. The stronger
[parent locks](https://www.postgresql.org/docs/16/explicit-locking.html#LOCKING-ROWS)
order new inserts against the save. Use a **subsequent statement** to reject
an outstanding read head or a matching gap committed before the locks. Require
a connected stream and a current observation for the same activation version,
grant, organization, consumer, Space, service, stamp, source and execution.

New edits and restricted reads require a finite [organization review
limit](../../apps/Korat.Cloud/Web/Spaces/MemberToolReviewLimits.cs) and a
dated, unexpired current snapshot. Use the later of application time
and PostgreSQL `clock_timestamp()`. Reject invalid or future times, backwards
clock movement and equality with any deadline. Bound the check by owner proof,
session and absolute expiry, directory, assignment, activation, live check
and capture expiry. A repeated listing does not renew `SnapshotCapturedAt`.
The last precommit check cannot freeze time through commit or keep a remote
worker unchanged. A receipt records a past edit. Every use needs fresh checks.

## Retry and audit

In `MemberActionDecisionReceipts`, keep one append-only receipt keyed by
organization, owner and operation ID. Record the grant pair, previous and new
revision and a deterministic fingerprint of the owner login, expected scope,
witness, execution ID, change version, snapshot digest, expected policy
revision, mode and canonically sorted choices. Each transition requires its
matching receipt. Both revision columns are independently unique. Return the
original revision for an exact replay after verifying the current owner and
active grant, even after a later edit or expiry of the old snapshot. Never
write a second event or restore an old selection. Reject reuse with different
input. If a concurrent insert wins the unique key, report a conflict.
Resolve any retry in a fresh authorized transaction. Withhold
the receipt if current authority is gone.

Stage `organization.member_action_policy_changed` through
[ITransactionalAuditLog.StageAsync](../../apps/Korat.Cloud/Security/Audit/AuditLogger.cs)
with the verified actor, organization, Space, activation, grant, old and new
revision, mode and count. Exclude action names, descriptions, arguments,
results, credentials and denial reasons. Organization scope applies to each
event. All organizations still share one append-only chain and its head can
delay unrelated writers. Keep issuance and review events separate. Cleanup
in [#288](https://github.com/korat-ai/mcp-hub/issues/288) must never cascade
to policies, receipts or the access audit. Removing evidence immediately
withholds restricted access even if the choice survives.

## Reads and release boundary

Resolve current authority and one policy for the whole listing. For a
restricted policy, load evidence once for all names. Keep query count
independent of catalog size. Compile once and evaluate in memory.
Repeat the live and durable checks independently of the saved review. An
unrelated change can preserve a generation. A missing, interrupted, expired
or retired observation withholds restricted access. An old pending selection
also fails on any policy revision change.

Before release, test two independent PostgreSQL contexts against withdrawal,
owner removal, publication replacement, expiry during audit waits, competing
edits, failed commit, lost acknowledgement and restart. Check actual rows,
returned revisions, receipts and audit counts. Compare one and 10,000 actions,
two organizations, two grants on one service, reissue and ordinary upgrades.

[Pilot startup](../../apps/Korat.Cloud/Web/SpaceWebEntry.cs) requires exact
migration history. Keep restrictions disabled through upgrades and mixed
versions. Before rollback stop restricted routes on every host and drain old
sessions. Preserve policies, receipts and audit. Refuse a destructive schema
downgrade after an owner decision. Keep incompatible readers away from those
grants, including after restore. Never convert them to service-wide.

[#9](https://github.com/korat-ai/mcp-hub/issues/9) still needs the editor in
English, Russian and Spanish, stricter classification overrides, filtering,
direct calls, reconnects, retries, response checks and cross-host ordering of
revocation with the [actual send](tool-permissions.md#a-verified-action-waiting-for-http-dispatch).
Each transport and installed client needs separate acceptance. Storage alone
cannot stop a send or recall an operation already delivered.
