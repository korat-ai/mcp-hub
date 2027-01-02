# Reviewed service listings

[Team sharing](organization-sharing.md) lets an owner invite a colleague into a
Space. In **Account → Team sharing → Services** the same owner can nominate one
listing for one colleague. A different employee must approve its inclusion in
that colleague's catalog. The catalog shows the listing and request status.
The [employee consent trial](#employee-consent-trial) records the employee's
choice. The [service request trial](#service-request-trial) adds owner review.
Both trials can run with member connections disabled. A separate
[employee connection pilot](member-pilot.md) lets the employee confirm access
from the registered app after owner approval. The pilot is off by default.

## Trial with three separate accounts

1. Follow the [installation and issuer checks](organization-sharing.md). Use
   an isolated PostgreSQL 16 installation, synthetic accounts and a harmless
   source. Apply the [source revision migration](publication-revisions.md)
   and then `20261214075418_AddOrganizationPublications` while web writers are
   drained. Keep `Organizations:Enabled` off until all nodes, migration versions
   and the verified SSO issuer agree. This is an opt-in evaluation feature.
2. In the owner's Space, invite a reviewer and a recipient. Each accepts in
   their own browser profile. Use the separate identities even for a demo.
   A third invitee can publish instead of the owner. Choose **Assign roles**,
   the eligible service, the publisher, the reviewer and the recipient. Check
   the account IDs through a trusted channel. Display names are optional hints,
   may coincide and do not establish identity.
3. The publisher chooses **Submit for review**. The designated reviewer
   compares the Space, identities and exact version with an independently
   reviewed service record. Check **Space owner** and **Publisher** in both
   the card and the confirmation. The first assigned the work and the second
   submitted it. Their IDs can match. If the names match but the IDs differ,
   these are separate accounts. On older servers, verify the owner separately.
   Neither label establishes which account runs the service.
   Choose **Approve** to list the summary or **Reject**
   to keep it hidden. The screen cannot verify a binary or its capabilities.
4. The recipient opens **Catalog → Shared with you**. Select the service and
   check its organization, Space, approval time and execution mode. Use
   non-sensitive display labels. A listing can remain visible while the source
   is offline. Viewing a listing does not check reachability.
5. The owner, an authorized publisher or the approving reviewer can **Withdraw**.
   Check the recipient account, Space, publication ID and source version in
   both the card and the confirmation. Also compare the profile version for
   a local service. Cancel if the selected record is unclear.
   Select the old row from the recipient's open list and verify it is now
   unavailable. Choose **Back to refreshed results**. Only the unrelated
   results should remain. A page may still show data from a previous read.
   A rejection is final. Withdraw a rejected or stale policy before replacing
   the same service for the same person.

### When an employee rejoins a Space

When a colleague returns, their earlier publication can remain stale.
The current owner can see its original service name when the definition
still matches exactly. The [work list](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Overview.cs)
returns this optional label as `retainedSourceName` only for an unchanged
eligible source already visible to that owner. Other stale rows show a
localized fallback. Compare the saved publication ID before withdrawal.
An old publication keeps its original recipient ID even if that account
has joined again. Withdrawing that row, assigning roles for the new
membership and obtaining a new review are separate actions.

### Prepare a new review

When one participant changes, the Space owner can reuse the verified parts
of a stale assignment. In **Account → Team sharing → Services** open the
stale entry and choose **Prepare new review**. If the action is unavailable,
check membership and the current service. **Withdraw** remains available to
people who can close the old assignment without preparing another one.

1. Check the publication, Space binding, service version, execution mode
   and any local profile. Check the list of missing roles. **Cancel** leaves
   the old entry in place. Keeping a delegated publisher requires three
   distinct teammates. If the owner publishes, two teammates suffice.
2. **Withdraw and prepare** closes the old assignment. After confirmation
   and a fresh read, the form opens at the first missing choice. Select each
   replacement yourself. The original service stays fixed. A participant who rejoined with the same account
   still needs a new selection. Cancelling the form discards these choices
   and leaves the old assignment closed.
3. Confirm **Assign roles** separately. The publisher must submit the new
   assignment and an independent reviewer must approve it. Check that the
   recipient sees the new publication ID. App access needs its own approval.

If the response was lost, check the current list. A retry can only repeat
the original withdrawal while its target is still verifiable. If the
original row is gone and the form did not open, verify the recorded outcome
before assigning roles manually. See the [recovery rules](../architecture/publication-review-policy.md#preparing-a-replacement).

### Choosing between services with the same name

In **Services**, compare the Space binding, execution mode, source version,
local profile version when present and the three accounts. Once the roles are
assigned, use the publication ID to identify the record. Even an unavailable
service can have an older assignment that needs withdrawal. Check the ID and
the version in the confirmation before committing. Cancel if they differ from
the record you intended to change.

On a pending assignment, the designated reviewer may see what changed since
the preceding review. For example, editing an HTTP definition and then
restoring its original contents can change only the source revision. An
unchanged comparison still needs a decision. If comparison is unavailable,
review the complete version independently. The summary covers only the
[four recorded fields](../architecture/publication-review-policy.md#comparing-two-reviews).

If a write is interrupted, wait for the list to refresh. Check the action,
publication and participants on the retry panel. **Retry action** repeats
the same operation, even if the list has been reordered. When the target
can no longer be confirmed, check the current list and the recorded decision
before taking another action. A missing entry alone cannot confirm a withdrawal.
After a decision the reviewer no longer sees the separate owner label,
including when retrying a decision whose response was lost.

For **Approve** and **Reject**, the signed-in tab tracks a pending decision
across in-app navigation. Returning to **Services** does not resubmit it.
Wait for a fresh read after the write. If the response was interrupted, an
explicit retry reuses the original operation ID only after the service,
reviewer, participants and revisions match again. The decision may already
be recorded. **Dismiss retry** clears the reminder and refreshes the list.
It does not cancel or reverse a server decision. Signing out or reloading
the tab clears this in-memory recovery state. In another tab, after a reload
or after signing in again, check the recorded outcome before taking action.

## Employee consent trial

Use an isolated instance, synthetic browser accounts and a registered test
application. Leave the production switch off. Follow the
[migration, shared keys and rollout instructions](../architecture/member-connection.md#rollout-and-rollback)
and keep the listing from step 4 active.

1. From the test application start an authorization code request with PKCE
   for the shared address (`/mcp`) and `korat:mcp`. Confirm the request
   shows the application, resource and requested scopes. If you arrived
   from another site, check shared publications again from this page. Sign
   in through work SSO if prompted.
2. In the recipient's browser compare the organization, Space, review time
   and publication reference. No employee option should be preselected.
   Choose the intended listing and save consent. Expect a receipt in the
   selected language. There is no successful client callback. End the test
   in the client if it is still waiting. Check for exactly one
   `member_consent` audit target and no new OAuth authorization.
3. Start a new request and cancel without choosing a listing. The test
   client should receive `access_denied` with its original state and no
   code. Start once more, withdraw the listing in the owner profile, then
   submit the old form. Expect an unavailable message and no new decision.
4. Disable the trial. Check that a previously opened employee form can no
   longer commit. Verify that connecting an owned Space still works.

Keep form data, cookies, authorization URLs and callback parameters out of
screenshots, logs and issue reports. The
[application checks](../architecture/member-connection.md#operational-logs)
do not cover your proxy or log collectors.

## Service request trial

Use an isolated installation and keep the approved listing from step 4.
Leave `Organizations:MemberPilot:Enabled` off for this exercise.
Apply the [request migration and rollout steps](../architecture/member-connection.md#request-rollout-and-reversal)
before enabling this second switch. Use a pre-registered public test client
with an explicit, exact registered callback. Keep all three sign-ins separate.

1. Start from that client and review the employee form. Compare two services
   with identical names in different organizations. Choose the intended
   service and **Request access to this service**. Expect a receipt and one
   pending row under **Catalog → Your service requests**. Saving consent on
   a dynamically registered client or cancelling sends nothing to the owner.
2. In **Access → Permissions → Service access requests**, check that only
   the named owner sees the row. Compare both people, the app, the service
   revision, publication, execution mode, resource and scopes. When the app
   has several callbacks compare the registration-specific number as well.
   Approve after the original form expires. If the work sign-in has expired,
   renew it and reopen the queue. The deadline to confirm stays fixed at
   24 hours from submission.
3. Refresh as the employee. Expect **Approved** without confirmation guidance.
   Choose **Withdraw request**, confirm, then refresh as the owner. Repeat
   with a new request and choose **Deny** instead. Verify no new client
   credentials, grant, consumer or tool session. Check the
   `organization.member_service_request` audit trail and confirm that the
   existing owner's authorizations are unchanged.
4. If a response was lost, refresh the queue before retrying. A restart with
   the same registration preserves the request. A changed registration
   requires a fresh request from the app, even if the public client ID is
   unchanged. Check removal of a listing and expired requests separately.
   No decision may make a missing service reappear.

Try two requests with the same app and service names. Match the request ID
from the queue to the final dialog and compare the requested scopes. Before
withdrawing an approved request, check whether the app confirmation is for
this request or another one. A recorded confirmation is historical evidence.
Check the current connection separately. If that evidence or a displayed
name changes during the review, reopen the updated request. Cancelling the
dialog sends no decision.

See the [browser API](../architecture/member-connection.md#request-api)
for the expected version and status codes. This queue is separate from
publisher access requests and from publication review.

### Restart the client during review

1. Leave one request pending. After the five-minute form has expired, start
   a fresh attempt in the same registered app with the same callback,
   resource and scopes. Use new state and an S256 challenge. Check **Your
   active requests** for the original deadline and publication reference.
   Compare the time the service was published with the request deadline.
2. Approve that request as the owner. Restart from the app. The approved
   listing cannot be selected again. Request its identically named sibling
   in another organization. Confirm that the two owners see separate rows.
3. Start again. If both publications have active requests there is no send
   button for either. Choose **Cancel this attempt**. Verify that the app
   receives a denial for this attempt and both earlier decisions survive.
4. Withdraw the approved request in the employee catalog. On a new attempt
   only the withdrawn listing can be selected. Change the registered
   callback or request offline access separately and check that neither
   inherits an earlier decision. Verify the absence of new credentials.

Run the focused tests against an isolated database with
`dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~OrganizationPublicationWebTests.RequestReturn|FullyQualifiedName~OrganizationPublicationWebTests.RequestMatches|FullyQualifiedName~MemberConsentPageTests.'`.

## Upgrade before testing this build

Drain writers and back up the database before applying
[20261214123023_AddMemberActivations](../../src/Korat.Persistence/Migrations/20261214123023_AddMemberActivations.cs)
after the request migration. Apply it even when the trials are disabled.
The updated grant repository reads the new column. Verify migration history,
the deferred reverse key between activations and grants, and the filtered
active member index. Allow time to build indexes on existing data.

The migration preserves earlier owner grants, including duplicates. The
new index enforces one active **member** grant per Space, consumer and
server. Resolve ambiguous existing grants before enabling any future
issuance. Older binaries cannot distinguish member grants. Upgrade all
replicas before creating any, including in an isolated trial.

Then apply [20261214141838_AddMemberConsentProofs](../../src/Korat.Persistence/Migrations/20261214141838_AddMemberConsentProofs.cs)
before accepting consent traffic on the new build. Check the foreign key
to the receipt and both digest indexes. Existing receipts have no proof.
Leave them readable and withdrawable and never backfill guessed values.
Keep proof records with their receipts. The downgrade requires an empty
proof table. If any proofs exist, retain the schema and fix forward.

The normal host registers the [confirmation flow](../architecture/member-connection.md#confirm-an-approved-publication-in-the-isolated-host)
only for the configured [employee connection pilot](member-pilot.md).
For the default case, verify that enabling both trial switches leaves the
approval visible without confirmation guidance or employee issuance.

The [token exchange](../architecture/member-connection.md#exchange-a-code-and-renew-access-in-the-isolated-host)
also checks current assignments and company membership at renewal. A former
employee's valid OAuth records can remain visible until cleanup. Restoring an
account does not revive them. Close the previous assignment, withdraw the
stale publication and obtain new approval and confirmation on the replacement.
Test that a second employee can still renew the same service. Never restore
access by editing token rows or replaying the earlier approval.

For rollback, drain traffic and writers first. Only downgrade an empty
activation history with no tagged grants. The migration refuses to erase
even revoked history. If history exists, keep compatible readers, disable
issuance and fix forward. Restoring a snapshot requires reconciling all
subsequent decisions and revocations before serving traffic again.

Keep writers drained if a downgrade refuses to detach a live Space.
Earlier steps in that job may already have removed tables. Restore the
full compatible schema and verify the migration history and the original
assignment before resuming service, even if employee entry is disabled.

## Isolated member delivery check

The shipped application keeps the owner entry point. The test composition
exercises [one approved service](../architecture/member-connection.md#4-enforce-one-service-through-delivery-in-isolation)
with synthetic accounts. Use a disposable test cluster as described in the
team sharing guide.

```sh
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~OrganizationPublicationWebTests.ServiceEntry|FullyQualifiedName~OrganizationPublicationWebTests.ServiceDelivery|FullyQualifiedName~OrganizationPublicationWebTests.ServiceInvalidation|FullyQualifiedName~SpaceMcp.MemberCatalogTests.|FullyQualifiedName~SpaceMcp.SessionAdmissionCharacterizationTests.|FullyQualifiedName~SpaceMcp.SpaceMcpTelemetryTests.|FullyQualifiedName~SpaceMcp.ConsumerDeliveryLegTests.'
```

Check discovery separately from a successful synthetic read. After
withdrawal during a read, expect an empty response and no successful
delivery. A second approval and an independent owner grant must survive.
The clock case checks the exact access deadline with a still-current grant.
Check failure and retry of selective cleanup separately. The test controller
does not schedule work in production or certify remote session closure.
Keep pending invalidations visible. Never mark them complete manually.

## Recovery after selective withdrawal

Apply [the progress migration](../../src/Korat.Persistence/Migrations/20261214190637_AddMemberInvalidationProgress.cs)
after the consent proof migration. Use a single migration job outside an
enclosing transaction. It builds the Sessions index on grant and session ID
concurrently, then verifies it before installing the scheduling tables,
trigger and backfill. The trigger also covers revocations by older writers.
Allow for the trigger DDL lock on MemberActivations and for backfill time.
Rehearse with production-sized data and normal writes before rollout.

If an index build stops, inspect the definition, readiness, validity and
ownership of `IX_Sessions_GrantId_Id` before retrying. The migration rejects
a different or invalid index. Resolve conflicts with the database operator
and leave unrelated objects intact. A compatible completed index can be
reused. Check every pending revoked activation has a progress row in the
organization of its original request.

Owner closure of an accepted assignment now schedules cleanup in the
application transaction, even before a grant retires. This uses the same
tables and requires no further migration. Retire older writers before
relying on this behavior. In any environment that previously enabled
employee issuance, separately check historical closed assignments for
outstanding activations without progress. Reconcile these before enabling
delivery. Neither the revocation backfill nor retrying a recorded owner
action adds those missing items.

On an isolated migrated database, run
`dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~OwnerAssignmentClose|FullyQualifiedName~RegisteredEntry'`.
Verify rollback, replay, concurrent confirmation, clock skew, replacement,
restart without sessions and delayed reads. These checks use synthetic
hosts and cannot certify remote shutdown or a production rollout.

Run the [isolated recovery checks](../architecture/member-connection.md#selective-invalidation)
on disposable PostgreSQL with migrations applied. A schema created without
the migration would omit the trigger. Require zero failed **and zero
skipped** tests in both commands. The storage suite can skip tests if
Docker is unavailable. For a run without Docker, set
`KORAT_TEST_POSTGRES_SOCKET` to the absolute socket directory of a
disposable PostgreSQL 16 cluster that accepts the current OS user, and
`KORAT_TEST_POSTGRES` to a disposable test administration connection
for the application suite. Both roles must be able to create databases.

```sh
dotnet test tests/Korat.Persistence.Tests --filter 'FullyQualifiedName~MemberActivationStorageTests'
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~.ServiceRecovery|FullyQualifiedName~.ServiceFairness|FullyQualifiedName~.ServiceInvalidation|FullyQualifiedName~.ConsumerSessionPageTests.'
```

For downgrade, stop workers, drain writers and plan for a table lock
during index removal. The downgrade removes the derived queue and the
trigger. It keeps revocations and grants. Reapplying backfills outstanding
work from the beginning, so retries must remain safe. Pending work cannot
be retired from an empty registry, a timeout or a locally closed row.
The PostgreSQL host can schedule recovery with
`Organizations:MemberRecoveryEnabled`. Keep it running while pilot cleanup
is outstanding. See [how to stop the pilot](member-pilot.md#stop-or-roll-back).

## Opening attempts

After `20261214190637_AddMemberInvalidationProgress`, apply
[the opening migration](../../src/Korat.Persistence/Migrations/20261214210412_AddMemberOpenIntents.cs)
in the same single migration job. Keep employee issuance, entry and
recovery disabled. Drain older writers before relying on coverage.
Verify the migration history, both foreign keys and the preservation
triggers on `MemberHandleIntents` and `MemberBackendIntents`. Neither
table is backfilled. Preserve the old session and registry checks.

Each new employee handle adds one row. Each attempt to open a backend
adds another row, including retries that use a fresh session ID. Budget
for growth and index space before enabling this path. Protect these IDs
as operational data. Do not print them in logs or export them as metrics.
The [reader](../architecture/member-opening.md) returns up to 64 items
per page. Never replay an open from a reservation or infer shutdown from
an empty result. An unverifiable target must stay pending.

Use the same disposable PostgreSQL setup and zero-skip requirement as
[the recovery checks](#recovery-after-selective-withdrawal). Verify both
commit orders, loss of a reply, absence of session state, replacement of
a publisher and reapproval of the same employee.

```sh
dotnet test tests/Korat.Persistence.Tests --filter 'FullyQualifiedName~MemberActivationStorageTests'
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~.ServiceOpening|FullyQualifiedName~.MemberCatalogTests.|FullyQualifiedName~.SessionAdmissionCharacterizationTests.|FullyQualifiedName~.LiveBindingRejectsAReplacedLocalProfile'
```

For rollback, stop writers and keep the additive schema in place.
Downgrade takes exclusive locks on both tables and refuses to drop them
if either has any rows. Restore application compatibility before resuming
traffic. Never clear recorded attempts to force a downgrade.

## Session decisions

After the opening attempts migration, apply
[AddMemberSessionReceipts](../../src/Korat.Persistence/Migrations/20261214213104_AddMemberSessionReceipts.cs)
with member traffic still disabled. All receivers must understand the
new storage contract. Do not mix old and new writers for employee traffic.
Verify the foreign key and both triggers. The table starts empty. No
legacy record is inferred to have a confirmed open or close.

- A receipt with `Sealed = false` records acceptance by the metadata
  receiver. A sealed ID cannot be opened again. A close can arrive before
  any active session is saved. Neither outcome proves remote shutdown.
- With the same disposable PostgreSQL configuration and zero-skip
  requirement as above, repeat the storage suite and run the
  [receiver scenarios](../architecture/member-opening.md#decide-at-the-metadata-receiver).
  Cover both commit orders, acknowledgement loss, the ordinary owner and
  node routes, and the clock crossing the deadline during commit.
- Drain writers to roll back. Keep the schema in place after use.
  Downgrade locks the receipt table and refuses removal with any rows.
  Never erase receipts to permit downgrade. Rehearse recovery and measure
  additional reads, writes and lock contention before enabling admission.

```sh
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~.ServiceSessionReceiver|FullyQualifiedName~.ServiceSessionOrder|FullyQualifiedName~.SessionRoutingTableTests.|FullyQualifiedName~.SessionTerminatorTests.'
```

## Local publisher stop receipts

After session decisions, apply
[AddMemberPublisherStops](../../src/Korat.Persistence/Migrations/20261215130702_AddMemberPublisherStops.cs)
with member traffic disabled. Verify the foreign key and the two triggers.
The table starts empty. No older session receives a synthetic confirmation.
Keep the table when rolling the application back. The schema downgrade
refuses to discard a single pending or confirmed record.

All serving gateways need the new schema before enabling this path.
An earlier member-capable publisher can still handle inputs, but cannot
return the new receipt. Until the publisher has been upgraded, expect
pending entries. A missing acknowledgement after a lost connection or
failed write also stays pending. Use the [recovery metrics](telemetry.md#member-session-recovery)
and the [publisher stop contract](../architecture/member-publisher-stop.md)
to distinguish local exit from end-to-end closure.

## HTTP worker stop records

Apply [AddMemberHttpExecutions](../../src/Korat.Persistence/Migrations/20261215175826_AddMemberHttpExecutions.cs)
after publisher stops, before starting this build. Check the execution table,
receipt count, foreign key and three triggers on a restored test database.
Existing counts must remain null. The coverage setting alone does not
enable employee entry.

Enable `Organizations:MemberHttpCoverageEnabled` for the pilot only after
every receiving node supports registration. It covers new HTTP admissions.
Workers must honor stored counts when the setting is turned off later.

Before reverting a writer, stop new covered admissions, drain outstanding
transactions and preserve the database. Treat coverage as unknown for
any admission an older writer could reach, including late frames for
sealed IDs. Setting affected counts to null is irreversible. Keep execution
history. The schema downgrade refuses any non-null marker or execution
row. Rehearse [rollback](../architecture/member-http-stop.md#compatibility-and-acceptance)
before serving traffic. An older deployment controller also needs to
recognize this migration and enforce the corresponding rollback rules.

Run the following against disposable PostgreSQL and require zero skips.

```sh
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~.ServiceHttpReceipt|FullyQualifiedName~.ServiceHttpReplay|FullyQualifiedName~.ServiceHttpWorker|FullyQualifiedName~.ServiceHttpMigration|FullyQualifiedName~.ServiceHttpStopSeparates'
```

## Source identity

Only published and currently asserted definitions are candidates. A remote
service needs anonymous HTTPS, no stored credentials or custom header, and no
userinfo, query or fragment. This does not contact the endpoint. Authenticated
remote services require a separate binding to their effective principal.
A stdio source additionally needs a publisher node in the same Space and an
operator-managed, current execution profile. No command is started here.

### Record a local service today

This is the only working order. It needs an operator with database access, so
a team cannot complete it alone. The [proposed replacement](../architecture/member-opening.md#proposed-confirmation-without-an-operator)
is not implemented. A remote service over HTTPS needs none of these steps.

For a controlled local trial, the installation operator first verifies the
actual execution identity, launch definition and machine through the existing
inventory process. Obtain the current binding and exact source revision from
the installation. Provision the following fields in
`OrganizationPublisherProfiles` through an audited administrative transaction.
The web application exposes no route to write this registry.

| Field | Meaning |
| --- | --- |
| BindingId | Current, attached Space binding |
| ServerId, SourceRevision | Exact service and PostgreSQL-issued definition revision |
| NodeId | Verified publisher node of that definition |
| ProfileId | Nonzero, opaque reference to the operator's verified execution profile |
| Revision | Generated by PostgreSQL on every insert and update. Omit on insert |

The primary key is the binding and server pair. Remove the row when attestation
ends. Each replacement, even for the same profile, requires a new assignment
and review. Deleting a node or changing its placement or kind removes its
registrations. Provisioning is a trusted operator assertion. The Hub cannot
detect an unreported change to the executable, OS identity or remote behavior.
Keep stdio out of the catalog when these checks are unavailable.

The [local publisher protocol](../architecture/member-opening.md#check-access-at-a-local-publisher)
is an internal test path. The installation operator must bind the local
server entry to the matching profile and service using `MemberProfileId`
and `MemberServerId`. Each is a nonzero identifier in 32 lowercase hex
digits. The name, profile and server each identify a single local entry.
A publisher that is already connected does not pick up these two fields.
Restart `korat` on that computer, which also ends its other sessions.
Use the exact reviewed command and arguments that survive tokenization and
joining with one space. Quoted arguments and Windows command wrappers are
unsupported. Windows requires a direct executable ending in `.exe`.
Use `member-dispatch-v2` on both sides for the isolated pilot. An older
publisher or a missing binding cannot receive employee input. A five-second
lease is checked even during idle periods. If renewal fails, open a fresh
session after resolving the cause. Never replay the last input. A close
notice or expired lease alone cannot confirm the operating system stopped
the process or its descendants.
This does not enable employee access or install a publisher on any machine.

The migration installs [row triggers](https://www.postgresql.org/docs/16/sql-createtrigger.html)
for account status, SSO link continuity, ownership and publisher node changes.
A lost identity or owner makes affected decisions stale even after restoration.
A manager can withdraw them. Routine updates that retain the same identity
preserve review. Verify that all existing database writer roles can execute
the trigger effects before rollout, including invalidating matching publication
rows and retiring registrations. Restrict creation and replacement of profile
rows to the operator. Back up the data and test these privileges on a clone.
Do not use an unmigrated schema or a database with triggers disabled.

## Endpoint contract

All routes require [current organization SSO](organization-sharing.md).
Writes additionally require an antiforgery token.
Responses use private no-store caching. The root is
`/api/organization-sharing/services`. An authenticated GET resolves the current
account, managed bindings, work items and catalog in one read transaction.
A work item can carry the three accounts and versions. A stale item conceals
the current definition. No raw launch command, profile reference, URL or
credential is part of the API.

Only a pending work item with `canDecide` may include `reviewChanges`. Its
ordered values are `source`, `definition`, `executionMode` and `localProfile`.
An empty array means the compared fields match. Treat an absent field,
null or an unknown category as an unavailable comparison. This field is
read-only and is absent from recipient listings.

The employee list in `GET /api/catalog` includes a four-field summary for
each approved shared listing. Opening one sends a new
`GET /api/organization-sharing/services/{id}/listing` using the same browser
SSO session. Mixing in a bearer credential is rejected. Only the recipient
can see the [review details](../architecture/member-connection.md). Missing,
stale and inaccessible listings return the same 404. Refresh the catalog
before choosing another service. The opaque revision identifies a reviewed
candidate and cannot be used as a connection credential.

All publication management POSTs include the expected `accountId` and a fresh UUID `operationId`.
Identity comes from the signed-in session. Do not change an operation ID to
retry a write with an unknown outcome.

| POST suffix | Additional fields and caller |
| --- | --- |
| `/assign` | Current Space owner and local administrator. Send `bindingId`, `serverId`, `sourceRevision`, explicit `publisherAssignmentId` (null selects the owner), `reviewerAssignmentId` and `recipientAssignmentId`. Include `profileRevision` only for a local source. |
| `/{id}/submit` | Designated publisher |
| `/{id}/approve` or `/{id}/reject` | Designated reviewer, once for the submitted candidate |
| `/{id}/withdraw` | Current manager, authorized publisher or approving reviewer |

Read the immutable listing ID from the refreshed work list. Success and
identical operation replays return 204. Reusing the operation ID for another
intent or sending an obsolete version can return 409. Invalid input returns
400. For 401 or 403 refresh the sign-in. Unavailable resources return 404.
For a timeout or transient 503 retry the original action with the same
operation ID. A successful replay confirms the previous write only. Always
refresh the current view.

Each change commits its receipt, decision state and chained
`organization.publication` audit record in one serializable transaction.
Whole-transaction [retries](https://www.postgresql.org/docs/16/mvcc-serialization-failure-handling.html)
are bounded. A failed audit insert rolls back the operation. The external log
mirror is best effort after commit. A database-triggered invalidation records
the loss of continuity on the listing, without manufacturing a user decision.
Operator changes require separate evidence in the installation's audit system.

## Verification and reversal

Use an isolated PostgreSQL test cluster as described in the team sharing guide.

```sh
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~OrganizationPublicationWebTests'
(cd apps/Korat.App && npm test -- tests/routes/account-services.test.tsx tests/routes/service-requests.test.tsx)
```

If the employee connection pilot ran here, follow its
[stop and rollback procedure](member-pilot.md#stop-or-roll-back) first. Disable
the request and consent trials and drain all in-flight writes.
To stop showing listings, switch off the organization feature on all nodes.
This stops invitations as well. Disabling the feature preserves decisions.
Before a schema downgrade, withdraw all publications or detach the bindings,
archive required history and remove all operator registrations. Drain writers
and snapshot the database. The migration refuses downgrade with an unwithdrawn
listing on an attached Space or a remaining profile. Once removed, the tables,
receipts and trigger guards are lost. Reapplying migrations starts with an
empty catalog. Retained audit entries are evidence only. Restore the matching
backup and revalidate identities before resuming.

Group and department audiences, per-client grants, real IdP lifecycle,
automated profile attestation, delivery-time revocation and multi-node
failure tests remain separate release gates. See the
[publication policy](../architecture/publication-review-policy.md).
