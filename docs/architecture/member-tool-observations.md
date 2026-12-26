# Durable member tool observations ([#141](https://github.com/korat-ai/mcp-hub/issues/141))

This increment records review evidence from discovery. The existing service-wide
member grant continues to authorize tools, independently of the recorded generation.
[Publication review](publication-review-policy.md) (#22) and the future owner
editor, explicit tool decisions and enforcement in [#9](tool-permissions.md)
are separate decisions and work.

## Supported entry and authority

`Organizations:MemberToolObservationsEnabled` is a startup opt-in, default off.
[SpaceWebEntry](../../apps/Korat.Cloud/Web/SpaceWebEntry.cs) registers the observer
only with employee entry enabled. Employee entry retains all its existing prerequisites.
The recorder uses PostgreSQL and the admitted member session to verify an approved
`anonymousHttp` source (`HttpCloud`, no publisher node, execution binding equals source revision).
Personal grants and the local CLI do not attach a watch. Verified `localProfile`
member sessions report `Unsupported` internally, leaving their service grant intact.
The recorder also returns `Unsupported` for non-PostgreSQL persistence.
Opaque routes and authenticated HTTP principals remain outside observation coverage.
Unverified member bindings produce `Unavailable`. No MCP response or browser API
exposes these internal statuses yet.

[MemberToolObserver](../../apps/Korat.Cloud/Mcp/Space/MemberToolObserver.cs) accepts
an internal scope minted by the aggregator for a live backend. Every operation
including a read resolves the active session with its unsealed receipt and pins
the current member authority, original handle, consumer and backend reservation.
This checks the activation/version, exact admitted grant, Organization, Space,
account, app/client, owner and recipient membership, service approval/digest,
source revision, execution binding and deadlines from authoritative records.
Server display names and tool titles confer no identity. A reapproval creates
a new activation/grant and an independent observation record.

## Reading and ordering

1. The [backend reader](../../apps/Korat.Cloud/Mcp/Space/SpaceBackendSession.cs) begins
   the observation before paging. It captures full tool objects by ordinal original
   name before building the projected catalog. Existing page validation and limits
   apply (100 pages, 10,000 tools, 8 MiB of reserialized responses). The byte limit
   applies after decoding and does not bound raw transport buffering.
2. [MemberToolWatch](../../apps/Korat.Cloud/Mcp/Space/MemberToolWatch.cs) serializes
   short recorder operations for one backend incarnation. Page requests run outside
   the observation transaction. A fresh observer ID belongs to each new backend.
3. Each [observation operation](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ToolObservations.cs)
   uses serializable transactions and the existing opening lock order, with shared receipt
   and session locks. A start first commits a unique ticket for the grant. The
   recorder tries the insert directly using the activation key. Searching
   for a missing ticket before writing it could cause a serialization failure
   between unrelated activations in a small shared table. If the insert reports
   an existing key, the recorder must update exactly one row for the original
   activation and grant. It records the interruption in that case. There is
   no retry of a failed reservation. While that
   ticket exists, even another session on another host cannot claim a previous result
   is current or complete an older attempt. The installer rechecks authority and locks
   the ticket, stream marker and observation. It consumes its own ticket atomically
   with a fresh revision and `pending` state. A newer start can replace a stranded
   ticket and starts new generations. If the ticket table itself times out on a lock,
   the recorder tries to retire the old observation directly under the same grant locks.
   Only the current observer, session and pending revision may complete or fail it.
   A committed invalidation also defeats earlier completions and failures.
   A new tool change from another verified session of this same grant interrupts
   both pending and current evidence. This holds even if the notifying session
   has not refreshed since its last event. A delayed failure or close remains
   scoped to its original attempt. Other grants for the same server are independent.
4. The recorder completes only after the listing reader succeeds and the source
   advertises tools. A complete empty listing is a current snapshot with zero tools.
   Only a complete list establishes absence. An incomplete listing, failure or
   unsupported capability supplies no new evidence.
   The grain independently rechecks admission and installs its own catalog afterward.
   Durable snapshots and the client projection have separate publication lifecycles.

## Continuity and evidence

A successful read on the same backend and uninterrupted tool notification stream can reuse generations for unchanged
definitions, including after one witnessed notification invalidates a current snapshot
and is followed by a complete refresh. The watch queues invalidation on notification
or close without waiting for a database round trip. Overlap, multiple notifications
before a successful read, failed refresh and a new backend or process require new
generations. A removed and reappearing name receives a new generation, as does a
definition changed and subsequently restored. Complete objects are compared with
`JsonElement.DeepEquals`, including schemas, hints, titles and unknown extensions.
The latest snapshot ID changes when its generations change or continuity restarts.

The [HTTP worker](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.cs) records a fresh
[stream ID](../../apps/Korat.Cloud/Mcp/Space/MemberToolStreams.cs) after receiving a
successful standalone SSE response for an employee service advertising tool changes.
Each exit, including normal EOF, retires that exact ID. A late close leaves the
replacement alone. A reconnect uses the same backend session but cannot replay
missed events. The worker and discovery reader use PostgreSQL to compare stream IDs
even on separate hosts. A changed or closed stream invalidates the preceding result
and any attempt pinned to it. When a POST-only service has never established a
stream, a full listing supplies a point-in-time result with fresh generations.
A first GET starting after discovery changes the binding too. If a stream becomes
available while an initial listing without a stream is in flight, only its exact
pending revision can reserve a replacement under the latest stream lock. The
backend discards the earlier pages for evidence and requests one fresh listing
with a five-second budget. Only a verified second response can replace the first
service-wide listing. A failed retry supplies no current evidence. It never repeats
a tool call. A later stream transition after completion requires a new discovery.
Reading the client's cached catalog alone cannot confirm a fresh version.
A known disconnected stream supplies no current result. If delivery of a tool change fails inside the
Hub, the worker checks the active session, connection, receipt and exact grant.
The HTTP client distinguishes a notification in a POST response from one on
the standalone GET. A recorded GET must still match its stream marker. A POST
can report a change even during a reconnect. A live GET whose registration
failed can report one even without a durable stream ID. Either event retires
older evidence for that grant, including another session's pending read.
An unavailable observation table triggers a separate interruption ticket.
A blocked invalidation, first GET registration
or close records a gap independently of both tables. A gap for the current
stream or for the absence of a first marker prevents repeated service listings
from restoring continuity. A new confirmed GET supersedes the gap. Ordinary
service-wide access stays active.

This continuity is bounded by what the live observer witnessed. Upstream may change
silently, coalesce notifications or return pages from different revisions. There is
no upstream revision attestation. The saved `current` status is a committed read
outcome. A disconnected process, failed write or in-flight notification may leave
that value in storage. A newly minted observer must begin again even if definitions
match. A fresh repository service needs the same live scope and its local confirmation
of the committed revision. The watch clears that confirmation synchronously on change,
close or refresh, even if the database is temporarily unavailable. A raw row or
a restored observer ID cannot establish continuity after restart. If a worker disappears
or the store cannot record either a transition or its gap, storage alone
cannot detect the interruption.
For a [pending employee call](tool-permissions.md#a-verified-action-waiting-for-http-dispatch)
selected with live evidence, the aggregator and HTTP worker now require
the original execution, stream and grant change version through dispatch.
This short-lived check grants no rights and never reads a stored generation
as permission. A future owner decision still needs a fresh review, an
explicit grant mode and a matching durable generation.

## Last complete listing

[`LastCompletedAt`](../../src/Korat.Persistence/Migrations/20261223062304_AddMemberToolObservationCompletionTime.cs)
records when PostgreSQL accepted the last complete listing for this activation
and grant. An unchanged listing and a complete empty listing both count. A
cached read has no effect. `UpdatedAt` also changes on failures and attempts.
Keep both times separate from the time an owner checks the permission.

The [row trigger](https://www.postgresql.org/docs/16/plpgsql-trigger.html)
uses the [database clock](https://www.postgresql.org/docs/16/functions-datetime.html#FUNCTIONS-DATETIME-CURRENT)
when the pending attempt becomes current. The binding, revision, session,
observer and stream must still match. This covers both the preceding writer
and the new model. It measures row acceptance inside the transaction. The time
becomes visible to other readers only on commit. A rollback preserves the
prior record. Check the revision against the active attempt. Revision IDs
are random, and timestamps can tie or move backwards. Neither provides a
sort order for attempts.

| Event | Stored completion time |
| --- | --- |
| Existing row at upgrade, new activation or insert | Unknown |
| Matching complete write | Current database time |
| Retry reservation, new attempt or invalidation retaining the snapshot | Previous completion time, if known |
| Different binding, incompatible completion or snapshot replacement outside completion | Unknown |

The contract relies on the [writer](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ToolObservations.cs)
rotating the snapshot ID whenever it replaces the saved definition bytes.
The trigger does not read large byte arrays to detect out-of-band edits.
Only the [authorized owner card](employee-grant-review.md#what-the-owner-can-confirm)
can disclose this time alongside a summary status after rechecking access.
It cannot establish a live connection, an action's current availability or
delivery to a client.

See [comparing two saved versions](member-tool-comparison.md) for the
distinction between a repeated reading, a changed definition and a change
of generation after an interruption.

## Age of the retained lists

Suppose an employee app reads A on Monday, sees A again on Tuesday and
receives B on Wednesday. After a repeat of B on Thursday the last complete
read is Thursday. The current instance of B dates from Wednesday and the
previous instance of A still dates from Monday.

[`SnapshotCapturedAt` and `PreviousCapturedAt`](../../src/Korat.Persistence/Migrations/20261225083948_AddMemberToolCaptureTimes.cs)
follow the ID of each retained instance. A newly accepted current ID gets
the database time of that completion. The displaced current ID carries its
own time into the previous slot, including an unknown time. This applies to
complete empty lists too. A failed attempt, invalidation or identical repeat
with unchanged IDs cannot renew either date. After a gap the writer can
store identical definitions under a new ID. Its new time measures the age
of that instance. A → B → A also creates a new instance of A. Two slots
cannot establish the first appearance of an individual action or its full history.

PostgreSQL [runs row triggers of the same kind in name order](https://www.postgresql.org/docs/16/trigger-definition.html).
Keep `record_member_tool_completion` before `record_member_tool_snapshot_times`.
The first validates the binding and pending attempt and supplies one acceptance
time. The second ignores caller-supplied dates. It assigns a fresh date only
on a matching completion with a new ID and the expected predecessor. A
direct insert, incompatible completion or changed binding has unknown dates.
Both triggers rely on the writer's immutable snapshot ID contract above.

Apply the capture migration before using the new reader or inventory. Keep
existing slots undated, even if a last completion time exists. Earlier writers
can still write their original columns. This alone does not allow mixed
pilot hosts. [Pilot startup](../../apps/Korat.Cloud/Web/SpaceWebEntry.cs)
requires an exact migration history. Coordinate the application version
and schema before starting it. Returning the schema to the preceding
migration removes both capture dates and the new trigger while preserving
the bytes and last completion time. Reapplying it leaves those dates unknown.
Restoring an older backup may likewise leave dates missing. A stored date
confers no access and schedules no deletion.

## Optional review lifetime

Set `Organizations:MemberToolReviewMaxAgeSeconds` on every host that reads
or records employee observations. This setting is independent of the opt-in
capture switch. It applies to saved instances in an authorized organization,
including instances recorded before configuration. Example for a test installation:

```json
{
  "Organizations": {
    "MemberToolReviewMaxAgeSeconds": {
      "Default": 3600,
      "9abcde01-2345-4678-9000-000000000001": 600
    }
  }
}
```

This example gives one organization ten minutes, all others one hour.
Both kinds of entry are optional. Only listed organizations have a time limit
when `Default` is absent. Omitting the section preserves existing behavior.
The [startup reader](../../apps/Korat.Cloud/Web/Spaces/MemberToolReviewLimits.cs)
accepts a nonzero hyphenated organization UUID or `Default` with a whole
number of seconds from 1 to 2147483647. Malformed scalar values and unknown
keys stop startup. With environment variables use double underscores between
segments. The settings are fixed at startup.

For a configured organization each slot expires at its capture instant plus
the configured interval. At equality the slot is already unavailable. An
unknown, future, infinite or unrepresentable date cannot establish eligibility.
PostgreSQL timestamps accepted instances. The later of its current wall clock
and the application clock limits remaining time, including after database
waits. Keep both clocks synchronized. A fast clock can shorten the review.
There is no persistent high-water mark to survive clock reversal.

An ordinary observer read cannot return an expired list. A successful complete
listing starts with fresh versions if the saved current instance has aged out,
even on identical input. Under the same transaction and locks the writer can
repeat the acceptance from a savepoint if saving outlasted the old instance.
It first rotates the slots as required by the capture trigger, then unlinks
an ineligible predecessor. Failed, superseded or unauthorized attempts cannot
perform this replacement. On a continuous stream, repeating a still eligible
list with the same instance ID preserves its original capture time. Without a
stream, or after a gap, identical definitions may create a new instance.
The [owner view](employee-grant-review.md#what-the-owner-can-confirm)
checks the time independently. It does not wait for subsequent writes.

Coordinate one version and policy across all hosts before serving requests.
Drain older readers and writers and allow outstanding browser views to expire
before relying on a shorter limit. Never treat the setting as a deletion
guarantee. A longer interval, removing a key, rollback to an older reader,
clock rollback or a restore can make retained data reviewable again. Before
reopening a restored installation verify capture dates, clock alignment and
the effective limits against the source installation. Keep affected routes
closed if that cannot be established. Automated policy transitions, restore
fencing, cleanup and backup retention remain open in [#288](https://github.com/korat-ai/mcp-hub/issues/288).

## Storage and operations

[MemberToolObservation](../../src/Korat.Persistence/MemberToolObservation.cs) has
one row per activation with an exact activation/grant foreign key, scope fields,
attempt revision, observer/session identity, state and updated time. The latest and
immediately previous distinct snapshots have IDs and versioned UTF-8 JSON (`version: 1`,
`tools` entries with `generation` and `definition`).
[MemberToolSnapshot](../../apps/Korat.Cloud/Mcp/Space/MemberToolSnapshot.cs) limits
the compact listing to 8 MiB and each encoded snapshot to 10 MiB. Database
constraints limit each row to two snapshots of at most 10 MiB each. The independent
`MemberToolReadHeads` table has at most one outstanding ticket per activation,
with the same restrictive grant foreign key. A stranded ticket contains only the
activation ID, grant ID and revision. It can survive until the next start.
A separate
[stream marker](../../src/Korat.Persistence/MemberToolStream.cs) contains only session
and stream IDs and a connected flag, with at most one row per session receipt.
The independent gap table uses the session and stream IDs as a composite key.
A zero stream ID records a gap before any confirmed GET exists. A new GET clears
older gaps after its marker commits. A delayed gap or failed cleanup can leave
obsolete IDs until receipt deletion. Stream and gap rows share the receipt
lifetime. Size accounting
excludes row/index, storage engine and backup overhead. Snapshots are stored as `bytea`
without feature-specific encryption.

Treat snapshots, including descriptions, schemas and extensions, as sensitive,
untrusted metadata. They require the same restricted operator and backup handling
as other sensitive member data. The recorder adds no call arguments, results,
credentials, raw response envelopes or snapshot data to audit/log records. A source
can embed secrets in its tool metadata. There is no dedicated metadata redaction
or full history endpoint. The [owner comparison](employee-grant-review.md#comparing-actions)
can show names, titles, flags and changes from two saved versions. The
review event records status and availability only, alongside the owner
and grant scope. It omits completion time and all source metadata.

Replacement rotates the two saved slots. Closing, expiring or revoking an activation
removes live read authority but retains the evidence, including after session deletion.
The foreign key restricts activation deletion while the evidence row exists.
There is no scheduled deletion, per-tenant quota or supported per-activation deletion operation yet. The operator
must account for retained rows and backups before enabling capture. A dedicated
retention and deletion policy is still required.

Recorder operations have a five-second cancellation budget and a three-second
database lock timeout. Stream markers use a separate two-second budget.
Conflicts, serialization or storage failures during discovery return
`Unavailable`. A later begin can supersede an abandoned read. An uncommitted
operation may leave older stored evidence in place. If admission cannot finish,
or neither the ticket nor the fallback update can commit, another process has
no durable signal of this read. The optional recorder adds waits
to discovery and service access continues independently of its success. Disable the
startup flag on all serving replicas to stop collection and keep existing evidence for recovery.
Re-enable with compatible code and migration history, fresh observers and fresh discovery.
Apply the completion migration before deploying a reader that selects the
new column. The preceding writer's SQL remains compatible with the added
column. For a pilot application rollback, also match the migration history
to the target release as described above. Reverting the completion migration after returning to
compatible code removes its trigger, function and timestamps. Reapplying it
leaves saved listings with unknown completion times until a new full write.
The earlier [observation migration](../../src/Korat.Persistence/Migrations/20261222033840_AddMemberToolObservations.cs)
has a wider effect. Its down migration drops the four tables and
their evidence. Reapplying starts with empty tables. Keep authorized grants intact
and treat schema downgrade as evidence deletion.

## Measure one organization's stored lists

A hosted or self-hosted database operator can run the
[observation inventory](../../operations/employee/observation-inventory.sql)
on a PostgreSQL 16 database with the capture migration and tables in `public`.
Use a fresh [psql](https://www.postgresql.org/docs/16/app-psql.html) session
with an existing restricted read-only connection to the intended database.
The operator needs access to sensitive columns to measure their length.
Keep this operation within the database administration team. Anyone with
that access could query other organizations or read the source data directly.

From the repository root, set `organization_id` to one authorized organization's
UUID and run the command below with your usual connection settings.

```sh
psql -X -w -q --csv -v ON_ERROR_STOP=1 \
  -v organization_id="${organization_id:?Set one organization UUID}" \
  -f operations/employee/observation-inventory.sql
```

Check the exit status before using any result. Errors, including a malformed UUID,
a two-second lock timeout or a 30-second statement timeout, give no measurement.
The read-only transaction takes all counts from one statement. It returns a CSV
header and at most one data row, without the input UUID or any names or payloads.

* **No data row** means a nil UUID or no matching organization or activation
  history. Check the target. An existing empty organization returns zero counts
  and bytes with both oldest dates empty.
  `organization_present=false` means that only historical activations identify
  the organization. Confirm the history before interpreting those totals.
* **Check `scope_mismatches` first.** Each activation belongs to the organization
  on its original request. A conflicting organization on an observation counts
  here only for that request's organization. The report excludes that observation
  from all other observation totals. Any positive count means **incomplete figures**.
  Investigate the discrepancy before using the result for planning.
* `observation_rows` includes pending and unavailable rows, even without payloads.
  `current_count` and `previous_count` count occupied slots. Add `current_bytes`
  and `previous_bytes` for the [logical bytes](https://www.postgresql.org/docs/16/functions-binarystring.html)
  retained across both slots. A current slot can hold an older list after a failed read.
* `ended_rows` counts the subset of observation rows on ended activations.
  `ended_current_count` and `ended_previous_count` count occupied slots within
  that subset. `ended_current_bytes` and `ended_previous_bytes` measure their
  respective sizes. Each row qualifies once if the activation or grant records revocation,
  or either the activation or its assignment path has expired by `as_of` (database
  statement time). The report does not test the request deadline separately. These
  figures cannot establish access, payload age or eligibility for deletion.
* `read_heads` counts stored tickets, including stranded ones.
  `session_receipts` counts the receipts reached through the original handle
  and backend intents. This includes receipts without a stream or a live
  session. `stream_markers` and `stream_gaps` count the linked rows independently.
  Multiple gaps on one sealed receipt count that receipt once. A marker can
  be disconnected and a gap can precede the first marker.
* The six age columns give the oldest known capture and the unmeasured
  portion of each slot's total. Compare `oldest_current_capture_at` and
  `oldest_previous_capture_at` to `as_of`. They may come from different
  activations. A blank timestamp means no occupied slot of that kind has
  a usable date. `undated_current_count`, `undated_current_bytes`,
  `undated_previous_count` and `undated_previous_bytes` include missing,
  non-finite and future dates on occupied slots. If any count is positive,
  the oldest known date cannot bound the age of all stored lists.
* The five appended fields are `session_receipts`, `session_receipt_bytes`,
  `read_head_bytes`, `stream_marker_bytes` and `stream_gap_bytes`. Each byte
  total covers the stored fields of its own rows. Count the encoded bytes of
  text IDs and the [sizes of the fixed-width values](https://www.postgresql.org/docs/16/functions-admin.html#FUNCTIONS-ADMIN-DBSIZE)
  (16 for a UUID, one for a boolean, four for a present execution count).
  Null fields contribute zero. Whole-row packing can vary with the query plan.
  Keep these figures separate from the snapshot budget. They exclude row
  headers, alignment, indexes, free space, WAL and other tables such as audit.
  Use the [two-organization check](../operations/employee-observation-retirement.md#measure-employee-discovery)
  to observe a ticket while another listing is still in progress.

Run this report on demand. It looks up observations by the selected activation's
primary key to avoid buffering other organizations' lists in a large join.
Repeated index lookups can cost more on small installations. Shared request,
activation and history tables may still be scanned. Check the plan on representative
data before scheduling repeated reports across an installation.

A single report gives no estimate of physical disk or backup space. It does
not reserve capacity, enforce a retention period or change collection.

## Rehearse previous-list removal

The [disposable installation exercise](../operations/employee-observation-retirement.md)
shows how to preview eligible predecessors and clear one small batch with
the existing capture trigger. Ordinary installations have no such operation.
A current list remains in storage even when it has expired for review.

Only the fixture provisions the installation marker and an immutable slot map.
The [recorder](../../apps/Korat.Cloud/Web/Spaces/MemberToolMaintenanceSession.cs)
uses a shared [session lock](https://www.postgresql.org/docs/16/explicit-locking.html#ADVISORY-LOCKS)
on one dedicated, unpooled connection. It takes the lock before the first
serializable snapshot. The two short transactions for one call borrow that
same connection and each checks the backend, slot and held lock. Losing the
session after a committed reservation leaves the read head in place. A new
listing must establish its own revision. No lock spans an upstream page fetch.

The operator attempts the [exclusive transaction lock](https://www.postgresql.org/docs/16/functions-admin.html#FUNCTIONS-ADVISORY-LOCKS)
on the same two-integer key before locking the selected rows. It skips busy
keys, rechecks the approval and predecessor under row locks, and holds the
exclusive lock through commit or rollback. The independent stream-gap and
read-head fallback writes remain available while the operator waits. A late
completion from a sibling session must still yield to that newer revision.
These guarantees assume the fixture's fixed mapping and a single PostgreSQL
database with participating writers. The exercise measures no tenant capacity.

## Rehearse a per-organization byte limit

[The budget exercise](../operations/employee-observation-retirement.md#read-the-budget-checks)
is confined to explicitly provisioned test hosts. It limits the combined
logical length of the two stored payloads across all activations of one
organization. Expired and withdrawn records still occupy space until their
bytes are removed. The count excludes receipt data, stream markers, audit
events, table overhead, temporary writes and backups. A normal host retains
its previous behavior and has no budget table or configuration switch.

1. Before starting recorders, the fixture resolves each activation through its
   original request and verifies the initial usage against the stored rows.
   Only this fixed set participates. A separate key space identifies the
   organization's slot. The writer revalidates the mapping inside its
   transaction and must match the organization in the authorized binding.
2. Both completion paths obtain exclusive ownership of the organization's
   slot on the dedicated connection **before** taking the activation lock
   and the first serializable snapshot. This order lets the next writer see
   the previous commitment. Upstream reads and page fetches hold neither
   lock. PostgreSQL may still [interrupt a transaction](https://www.postgresql.org/docs/16/transaction-iso.html#XACT-SERIALIZABLE).
   An interruption does not establish a refusal.
3. The [writer](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ToolObservations.cs)
   saves tentatively, including normal timestamp triggers, a possible
   re-evaluation on expiry and removal of an expired predecessor. For the
   locked activation the [budget check](../../apps/Korat.Cloud/Web/Spaces/MemberToolBudget.cs)
   subtracts the previously occupied bytes once and tests the actual final
   pair against the remaining space. Acceptance commits usage, evidence and
   the decision together. Separate retirement tries the organization lock
   before any activation and releases the exact removed bytes in the same
   transaction. A busy organization is skipped.
4. On insufficient space, roll back to the [savepoint](https://learn.microsoft.com/ef/core/saving/transactions#savepoints)
   before the tentative acceptance, close only the exact pending attempt
   and commit its refusal. Both stored payloads and their capture dates
   survive. The owner sees an unconfirmed list. No old comparison, matches
   or counts are returned. A stale cursor conflicts. Existing permissions
   and the independent access audit are preserved.
5. One decision per activation records the last committed attempt and its
   outcome. It is superseded on the next committed decision. Authorization
   and the exact pending revision are still required for every completion.
   A repeated callback cannot restore an older result even if space becomes
   available. Recovery requires a fresh listing.

All participants must use the same provisioning. The byte limit alone
cannot bound concurrent observations. A superseding read can replace
the pending row while an older reader still has pages outstanding.

## Rehearse one active observation per organization

The [capacity exercise](../operations/employee-observation-retirement.md#read-the-capacity-checks)
adds one preallocated slot per organization and two worker positions to a
disposable installation. Every writer opts in before the first observation.
No migration, deployment switch or normal host registration enables it.

1. **Admit an observation.** The writer commits the usual read head first.
   In the second transaction it revalidates the active session and resolves
   the organization from the approved binding. The [allocator](../../apps/Korat.Cloud/Web/Spaces/MemberToolObservationCapacity.cs)
   checks the activation, original request and fixed installation mapping.
   It locks a registered worker and a free slot using
   [PostgreSQL row locks with SKIP LOCKED](https://www.postgresql.org/docs/16/sql-select.html#SQL-FOR-UPDATE-SHARE).
   The worker, activation, attempt, initial revision and database start time
   commit with the pending observation. All locks, transactions and connections
   for those writes end before the first page.
2. **Keep serving the employee.** A busy slot, stopped worker or unavailable
   slot store prevents optional capture. The committed read head still
   blocks the older comparison even if the physical history is intact.
   The owner sees an unconfirmed list and cannot continue an old cursor.
   A failure before even the read head can be written still depends on the
   existing observation and live-witness rules. This exercise assumes a
   working authority store. It cannot invalidate durable data in an
   unreachable database.
3. **Keep one attempt through a retry.** Both completion paths require the
   registered worker and the exact revision for that activation. If the first
   notification stream opens during discovery, the transition and the new
   revision commit together on the same slot. A failed retry leaves the
   employee's first valid definitions usable. Change and close can invalidate
   evidence immediately. They never wait for a slot or free another reader's
   work. The [reader](../../apps/Korat.Cloud/Mcp/Space/SpaceBackendSession.cs)
   finishes the original attempt only after the page callback returns, even
   on cancellation or error. Each optional worker stamp still has a 250 ms
   wait budget. If the underlying task outlives that wait, the employee can
   receive the catalog without a witness. The slot stays occupied. A retry
   skips another stamp while the first is outstanding. The recovery loop
   rechecks that one task without a database connection before releasing the
   slot. This covers the local task lifetime. It cannot prove that a remote
   worker stopped after a network partition.
4. **Resolve missing replies.** The host remembers a claim before sending
   the admission commit. On an ambiguous result it finishes that exact claim.
   Cleanup locks the fixed row first, then rechecks the worker, activation
   and original attempt in a fresh [Read Committed statement](https://www.postgresql.org/docs/16/transaction-iso.html#XACT-READ-COMMITTED).
   This waits for a pending commit even when the previous row looked free.
   Once the stamp has settled, each storage attempt has a one-second
   cancellation budget. At most two run immediately on the caller. One
   loop per host retries finished claims every two seconds while needed,
   with at most one record per fixed slot. A delayed cleanup cannot release
   a replacement. Async host shutdown joins the loop.
5. **Retire a stopped worker.** A deadline or a missed response does not
   prove that a callback has stopped. PostgreSQL records time for diagnosis.
   There is no automatic expiry. After the supervisor observes the specific
   process exit, it marks that worker stopped and clears only its slots in
   one transaction with a five-second cancellation budget. An unresolved
   failure can keep a slot unavailable. A fresh read is required to restore
   the comparison.

The limit covers optional observations only. An authorized listing still
uses page requests, definition parsing, version reconciliation, memory and
the original access checks. No additional tool call is made on refusal.
Internal and customer-facing execution capacity stays separate under
[#23](https://github.com/korat-ai/mcp-hub/issues/23). Keep sustained load,
fairness, metadata and memory budgets, fleet supervision, sizing, migration,
mixed versions and restore in [#288](https://github.com/korat-ai/mcp-hub/issues/288).

## Test coverage

- [Inventory tests](../../tests/Korat.Persistence.Tests/MemberToolInventoryTests.cs)
  run the operator SQL against migrated PostgreSQL data, including conflicting
  organization references and independent receipt and read records.
- [Snapshot tests](../../tests/Korat.Auth.Tests/SpaceMcp/MemberToolSnapshotTests.cs) cover
  full-definition comparison, Unicode, strict decoding, generations and bounds.
- [Observation tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservations.cs)
  exercise real member admission and PostgreSQL with scripted paginated backend
  responses, invalidation, a blocked evidence write, stale attempts, restarts of the observer and lost authority.
  [Competing reads](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationAttempts.cs)
  use two sessions of one grant, a delayed reply, independent locks on history
  and ticket storage, and a fresh successful discovery after each interruption.
  Two simultaneous notification workers exercise a fresh change on the other
  session, including failed delivery, repeated signals, a late close, a POST
  during reconnection and an active GET without a recorded marker.
  [Stream test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationStream.cs)
  joins the backend to an HTTP worker with a synthetic HTTP handler. It checks
  immediate discovery, a first GET during discovery, a failed refresh, normal
  EOF, reconnect, a late first GET, blocked opening and closing updates,
  lost delivery, unchanged generations
  on each continuous stream and one read-only tool call after the reconnect.
  [Scope tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationScopes.cs)
  use two hosts and two app registrations, both across Spaces and within one
  service, including grant replacement and publication withdrawal by the owner.
  [Entry tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationEntry.cs)
  verify startup gating and the unsupported local profile outcome.
- [Completion tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationCompletion.cs)
  cover identical and empty lists, a retry and overlapping sessions.
  [Completion migration tests](../../tests/Korat.Persistence.Tests/MemberToolCompletionMigrationTests.cs)
  exercise upgrade, earlier writer behavior, rollback and incompatible updates.
- [Capture migration tests](../../tests/Korat.Persistence.Tests/MemberToolCaptureMigrationTests.cs)
  exercise transfer, re-observation, old writers and rollback.
  [Inventory tests](../../tests/Korat.Persistence.Tests/MemberToolInventoryTests.cs)
  check the actual report against multiple organizations and a mix of
  dated, undated and absent payloads.
- [Migration tests](../../tests/Korat.Persistence.Tests/MemberToolObservationMigrationTests.cs)
  cover constraints, preserved grants and reapplication. The [product gate](../../tests/release/check_product_tests.py)
  checks passing results for selected observation and migration scenarios.

These tests use synthetic sources and independent database clients. Live client
discovery through the complete deployed HTTP path, real process failover,
two-host owner confirmation and enforcement remain to be demonstrated.
