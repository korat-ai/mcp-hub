# Limit retained employee action starts for one organization

This is a storage guard for the restricted HTTP path. That path stays closed
to users. The tests set ceilings in disposable databases only. No customer
policy, lifetime, tariff, control screen or permission is introduced. Hosted
and self-managed installations use the same PostgreSQL migration.

## What is counted

`MemberActionStartCapacity` has one row per organization with history or
a configured ceiling. `RecordedStarts` includes every original start across
all applications, grants and sessions. A missing ceiling (`MaximumStarts`
is null) leaves admission unchanged. Zero refuses the first start. A lower
ceiling than the existing count preserves the history and stops new starts.
A higher ceiling permits new requests up to the new total. The tests never
release old request identities or reset counters.

The existing database checks bind a start to the original execution and
policy. An after-insert trigger reserves one slot in the **same transaction**
as the validated start. Competing grants for one organization update the same
row. The conditional increment is checked against the latest row after any
wait. The regular application still uses its existing lock and request
deadlines. No database lock waits for the source to answer.

- A conflict that inserts nothing consumes nothing. A rolled-back start
  releases its slot automatically. A committed start counts permanently,
  even when skipped, uncertain, or missing a confirmation.
- At capacity the transaction fails before the worker can call the source.
  The application gets the existing generic unavailable response. The server
  retains the ordinary refusal write. The refusal carries no capacity details.
- Earlier responses, confirmations, withdrawal and cleanup need no new slot.
  Missing evidence stays unresolved. Never retry a call to resolve ambiguity.

The ceiling bounds **starts** and the action stages tied to them. It does
not cap all storage. Ordinary response records, including refusals, can still
grow. Indexes, logs, replication, cleanup records, the owner audit and physical
disk usage are separate. Use the [size report](member-action-history-size.md)
for synthetic measurements and the [recovery guide](member-action-recovery.md)
for individual outstanding calls.

## Upgrade and recovery

1. Keep the feature closed and drain writers before schema maintenance.
   Use the migration set containing `20261229184422_AddMemberActionStartCapacity`
   under PostgreSQL read committed isolation. The backfill scans all retained
   starts once while holding a write-conflicting table lock. Allow a maintenance
   window and check the installation's migration time and writer permissions.
   The trigger runs as the invoker and requires access to the new counter.
2. Keep a single schema version for all writers. A writer that inserts the
   existing start record is counted at the database boundary. This says
   nothing about clients that predate those records. Stop old application
   instances before starting the new version. Rehearse a return in isolation.
3. Before resuming, verify the installed migration, the enabled insert trigger
   `reserve_member_action_capacity` on `MemberActionStarts`, and the configured
   ceiling for the authorized organization. Compare its `RecordedStarts` to
   the same organization's count in `MemberActionStartTotals` using a single
   snapshot. No row in the totals view means no starts. The view scans history.
   Keep it off the request path. Stop and escalate inconsistent counts or
   missing objects. Never repair by editing rows or replaying requests.
4. Use only the current migration set for rollback. Reversal refuses if any
   limit is set, including zero with no starts. Fix forward in that case.
   With no limits the counter is derived and can be rebuilt on upgrade.
   A later rollback step can still refuse after the counter step commits.
   Earlier migration programs and previously generated scripts do not know
   this guard. Never use them to reverse this schema.

## Rehearsal evidence

The release checker requires the `MemberActionCapacity` storage tests and
both telemetry modes of `RegisteredActionHttpFullHistoryKeepsTheAdmittedReplyAndRefusesTheNextStart`.
They exercise the original approval, revocation, competing grants, rollback
and the registered HTTP route with synthetic data.

### Repeated contention between two organizations

Run `dotnet test tests/Korat.Persistence.Tests --filter FullyQualifiedName~MemberActionCapacityKeepsAnotherOrganizationMovingUnderRepeatedContention`
with the disposable PostgreSQL 16 fixture. Require one passing case and zero
skips. Never point the fixture at a working installation.

In each of 24 rounds the test locks one organization's counter. Two different
grants submit the same request number in their own sessions. PostgreSQL must
show that both writers are waiting for the holder, directly or through the
other writer. Before releasing the lock, the holder must see a committed start
from another organization on a separate connection. That writer uses a
two-second database lock timeout.

The busy organization admits 25 of 48 starts, including exactly one winner
for the last slot. The other commits all 24, including 11 after the first
organization has filled its allowance. The test checks the exact reason for
each refusal, retries the first request identities at storage level only,
compares the retained rows field by field and reconciles both counters.

For a longer local rehearsal in a disposable checkout, change only the even
`rounds` constant in `MemberActionCapacityContentionTests.cs` (for example,
to 32768) and run the same test. For N rounds expect N + 1 admitted starts,
N − 1 refusals and N independent commits. Record the run duration separately.
The fixture deliberately controls lock order. Its elapsed time cannot predict
HTTP throughput, disk usage or capacity for real customers. Operator controls,
end-to-end load and a trial with released applications remain open in
[#349](https://github.com/korat-ai/mcp-hub/issues/349).
