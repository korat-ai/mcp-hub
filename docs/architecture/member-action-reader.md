# Reading an employee's allowed actions

[Decision for #339](https://github.com/korat-ai/mcp-hub/issues/339#issuecomment-8084322726).
Keep the reader internal, beside the [owner store](member-action-storage.md).
Exercise it with synthetic employees and isolated PostgreSQL data.
[#340](https://github.com/korat-ai/mcp-hub/issues/340) binds this reader to
[the installed catalog](installed-action-catalog.md) through an internal
aggregator adapter. [#344](employee-action-entry.md) connects the reader
to employee listings and both call entry points with restricted delivery
withheld.

Marina allows Anna's app to read a release guide and Boris's app to publish
it. Anna can ask to read by name without first listing tools. For the same
current evidence, that request and the list must agree. Asking to publish
looks the same to Anna as asking for a name the service never offered.

## Start from the admission

1. The trusted caller builds [MemberActionAdmission](../../apps/Korat.Cloud/Web/Spaces/MemberActionReader.cs) using the
   [employee pin and consumer](../../apps/Korat.Cloud/Mcp/Space/MemberServicePolicy.cs)
   from the authorized request, the [admitted grant and backend session](../../apps/Korat.Cloud/Gateways/Admission/SessionAdmission.cs)
   and the actual handle, receiver and connection. Preserve this identity
   across waits. The serving adapter captures both enrollment views and
   the exact durable approval selects the applicable view. The caller must
   still validate the employee's current request and access expiry. The pin alone
   cannot authenticate it. The app can request an action by its resolved
   original name. It cannot supply authority, a snapshot, a worker or a decision.
2. Rebuild the binding with [ReadVerifiedMemberAsync](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.LiveBinding.cs).
   Verify the original employee and app registration, OAuth authorization,
   consents, membership and assignment, current owner authority, organization,
   Space, publication, service definition, source revision and execution
   binding. Match the pin, consumer, activation and version and exact grant.
   Reject a replacement even for the same app and service. Verify the
   [open session](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.SessionWrite.cs)
   against its reservation. An employee read needs no owner login session,
   creates no owner review event and never writes a decision.
3. Read one [policy](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionStore.cs)
   by activation and grant. Validate its entire scope, format, revision,
   mode, stamp and rule encoding. A missing, unreadable, unsupported or
   inconsistent row withholds access. Never repair it during a read.

| Explicit state | Reader decision |
| --- | --- |
| `serviceWide` with no rules and `Compatible` enrollment | Defer to the existing service catalog, authority and call checks. No tool observation is required. |
| `serviceWide` with `Restricted` enrollment | Withhold access, including for an initial compatibility row. |
| `restricted` with zero selections | Withhold every action. |
| `restricted` with selections | Require the exact live evidence below. An unsupported transport or a failed check withholds access. |

## First listing and live evidence

Allow the service-authorized [backend discovery](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.cs)
to finish privately. On a cold open, `ReadToolListingAsync` and `PublishTools`
precede registration in `_backendsBySlug`. The [local witness](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.MemberTools.cs)
requires that registration and an installed catalog. Checking it inside
discovery would prevent the first list from ever becoming eligible. The
internal adapter checks the admitted backend after installation. A missing
witness ends a restricted read. Never wait for discovery to finish from
inside its own check.

For restricted access, use two short PostgreSQL repeatable-read transactions
with [fresh contexts](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionReadSnapshot.cs)
around bounded live checks. Neither transaction writes
data. The [consumer index](../../apps/Korat.Cloud/Mcp/Space/MemberConsumerIndex.cs)
uses `FOR SHARE`, so leave SQL read-only mode off. Release the context,
connection and locks before contacting another grain.

1. **First snapshot.** Resolve the admission and policy above. Require a
   [current observation](member-tool-observations.md) for the same anonymous
   HTTP service and execution binding. Reject an outstanding read head,
   missing completion, disconnected stream or matching gap. Require the
   exact session and connection, unsealed receipt, open consumer registration,
   running receiver, complete execution history and exactly one running HTTP
   execution. An observation for a sibling session on this grant cannot
   select the backend. Record the observer, observation revision, snapshot
   ID, stream and execution ID.
2. **Live checks.** The trusted caller binds `MemberActionLive` to this
   backend. Check local activity, inspect the installed witness and read
   the [HTTP worker stamp](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.ToolWorkers.cs).
   Repeat in the same order. Require agreement on activation version,
   execution ID, stream and change version. Match the local witness's
   `SnapshotDigest` to the captured bytes. The [owner check](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.EmployeeLists.cs)
   calls the aggregator remotely. Reusing it here would send the aggregator
   a request for its own witness. Both worker calls share one two-second
   budget. A timeout or mismatch withholds access. Caller cancellation
   propagates even if the local catalog disappears during the same check.
3. **Second snapshot.** Repeat the authority, policy and evidence reads.
   Reject a changed scope, decision revision, execution, observation or
   capture deadline. Require a finite [organization review limit](../../apps/Korat.Cloud/Web/Spaces/MemberToolReviewLimits.cs)
   and a valid `SnapshotCapturedAt`. Use the later of application and
   database time. Check the directory, assignment, activation and capture
   deadlines through the last wait. Equality is expired. A repeated list
   cannot extend the age of the captured definitions. After commit check
   local activity again and, for restricted reads, confirm the same local
   witness before returning a decision.

The [observation completion](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ToolObservations.cs)
supplies the local digest from the accepted snapshot bytes. It travels
with the installed witness through the [#340 adapter](installed-action-catalog.md).
An unchanged generation set can retain the previous snapshot bytes even
when a listing changes JSON property order. Hashing a reserialized listing
can give a different digest. Copying the digest from the database during
the employee read would defeat the independent local check.

## One rule for discovery and direct use

`ListMemberActionsAsync` and `SelectMemberActionAsync` share the
[internal reader](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionReader.cs).
Compile one ordinal [policy lookup](../../apps/Korat.Cloud/Mcp/Space/MemberActionPolicy.cs)
for the whole listing. Decode the [snapshot](../../apps/Korat.Cloud/Mcp/Space/MemberToolSnapshot.cs)
once and match each original name and durable generation in memory. Keep
the query count independent of the number of actions. Return only eligible
definitions. Exclude hidden names, metadata, totals, cursors and private
denial reasons. Keep business payloads and credentials out of logs.

Evaluate a direct request independently using the same rule. Keep the
ticket returned in `MemberActionCall` internal.
Preserve the admission, original name and policy revision even when deferring
to the service route. A restricted ticket also pins the selected generation
and verified execution with its witness. After a wait, use
`RecheckMemberActionAsync` with the actual name and current admission before
reuse. A change followed by restoration creates a new revision. Only a
fresh selection can use it.

A complete refresh can preserve an unchanged action's generation even
when another action changes. It cannot replace a pending request's witness.
After a lost save acknowledgement, read the committed policy in a fresh
context.

## Acceptance and release boundary

Use two organizations, independent employees and overlapping app and action
names. In [synthetic checks](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionReader.cs),
verify that employee reads leave owner audit events and receipts unchanged.
Compare lists, direct decisions and [database command counts](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionReader.Limits.cs)
for one and 10,000 actions. Check cold discovery without a self-call, interrupted reads,
changed or missing definitions, [expired evidence](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionReader.Evidence.cs),
replacement grants, employee or owner removal and an edit during selection.
Check a fresh read after recovery and that the other grant still works.
These are correctness checks. They establish no throughput or latency target.

The [compatibility initializer](member-action-storage.md#issuance-and-migration)
applies to ordinary approvals. [Restricted enrollment](member-action-enrollment.md)
starts with an empty decision in the original transaction. Both reader
snapshots verify the stored enrollment and exact approved issuance.
Keep live enrollment closed until all hosts can enforce the restriction.
On rollback stop restricted routes everywhere and drain
sessions before changing readers. Retain decisions, receipts and audit.
Never reinterpret restricted grants as service-wide.

A revocation can commit after the second database snapshot. A sibling
worker can change after the last remote read without the local observer
knowing yet. The final local check closes neither interval. These reads
cannot order revocation with a later send or recall a delivered operation.

[#9](https://github.com/korat-ai/mcp-hub/issues/9)
still requires coordinated restricted readers, writers and [dispatch checks](tool-permissions.md#a-verified-action-waiting-for-http-dispatch),
result release, retries and reconnects for restricted operations, transport
coverage, stricter classifications, owner controls in English, Russian and
Spanish, upgrade
and rollback rehearsal and acceptance with installed clients.
