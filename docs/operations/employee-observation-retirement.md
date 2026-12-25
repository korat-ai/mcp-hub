# Rehearse removal of expired previous employee tool lists

Use this rehearsal only on a disposable synthetic installation. A previous list
can occupy space after it stops appearing in the owner's comparison. This
exercise previews that space and explicitly removes eligible predecessors,
even if the employee never requests another list. The [review lifetime](../architecture/member-tool-observations.md#optional-review-lifetime)
alone does not schedule this work.

## Run from the repository root

Use a non-root Unix account with the repository .NET 10 SDK, Python 3.10+
and PostgreSQL 16 binaries. Set `PG_BIN` to their directory. For example on
Debian with PostgreSQL 16 installed, run the following command.

```sh
PG_BIN=/usr/lib/postgresql/16/bin
python3 -B tests/release/check_employee_retirement.py --postgres-bin "$PG_BIN"
python3 -B tests/release/check_employee_processes.py --postgres-bin "$PG_BIN"
```

The [runner](../../tests/release/check_employee_retirement.py) starts a new
cluster on a private Unix socket, overrides the test database settings and
removes the temporary cluster on exit. It verifies the required cases and
their exact argument rows in the test report. A skipped or missing case fails
the rehearsal. Expect a required-case count and a passed-case count. There is
no database address, organization selector or write switch for an operator
to supply. For a deployed installation use only the
[read-only inventory](../architecture/member-tool-observations.md#measure-one-organizations-stored-lists).

The [second runner](../../tests/release/check_employee_processes.py) builds a
separate test assembly in a temporary directory (six-minute build limit).
It starts a fresh private cluster and runs a recorder and an operator in
separate processes with independent service providers and connection pools
of up to eight connections each. The recorder uses an additional unpooled
connection for each coordinated call. The test controls concurrency itself.
The pair has five minutes to finish. Both named tests must pass exactly once.
Success prints `Verified both employee maintenance processes`. The extra
entry point and process tests exist only in this temporary build.

The pair observes actual database waits in both arrival orders for starting
and completing a list. It also exercises a pending reservation, competition
between operators, cancellation after the update, and a third process exiting
with an open transaction. A subsequent preview and retry check the committed
state. Separate cases cover another organization making progress and a missed
notification from a second session of the same grant. The first runner also
checks loss of the recorder connection and loss of just its shared lock
between two transactions.

## What the two operations do

1. The [fixture](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeListStatusFixture.cs)
   resolves the organization from the original request, activation and grant.
   In a newly migrated database it binds the one organization, a new installation
   ID and the effective review interval to a single test marker. The organization
   override wins over the default. The fixture freezes a unique positive integer
   per activation in that installation before recording any lists. Use the same
   policy, time and database on every process. A normal host has no maintenance
   service, marker, slot map, worker or route.
2. Call `PreviewAsync` with that organization and a window of 1–32 distinct
   nonempty activation IDs from trusted provisioning. The transaction is
   read-only. A missing key, a different organization's key and a key without
   a predecessor contribute nothing. The window is not a complete inventory.
3. Inspect the totals. In a separate call, `RetireBatchAsync` takes the same
   kind of input plus a limit of 1–8 attempts. It reads a new window. Preview
   grants no write authority and reserves nothing. The [implementation](../../apps/Korat.Cloud/Web/Spaces/MemberToolRetirement.cs)
   rechecks the organization, original approval, consent, grant, observation
   revision, current ID, previous ID and previous capture time under lock.
   Both clocks must reach the capture time plus the configured interval.
   Equality qualifies. A replacement during the wait is skipped.
4. The update clears only the previous ID and bytes. The existing trigger
   clears the associated date. The batch checks all three and compares the
   other metadata before committing. The tests also compare actual current
   bytes, outstanding reads, access state and audit history. Start the owner's
   list or search again on page one after removal. Old cursors can conflict
   even if they already showed only the current list.

## Read the result

| Fields | Meaning in this window |
| --- | --- |
| `DueCount`, `DueBytes` | Eligible at selection, including attempted or busy entries. A mismatch seen during revalidation is excluded. |
| `UnknownCount`, `UnknownBytes` | An unusable capture date or deadline prevents removal. Preserve the data. |
| `MismatchCount` | Inconsistent ownership or approval. No byte totals for these entries. Stop and investigate the fixture. |
| `BusyCount` | A recorder or another operator held this activation when a write was attempted. |
| `RetiredCount`, `RetiredBytes` | Entries cleared in this committed batch. Both are zero on preview. |

These categories overlap. A stale selection can consume an attempt without
clearing anything. Run a fresh preview to measure what remains. Byte totals
measure logical payload length. Clearing live columns cannot establish disk
reclamation, secure erasure or expiry of backups.

## Stop conditions

- Do not proceed on absent or inconsistent policy, installation, migration
  history or trigger configuration. Keep both clocks synchronized. If either
  may have moved backwards, stop and recreate the fixture.
- The [local coordinator](../../apps/Korat.Cloud/Web/Spaces/MemberToolMaintenanceGate.cs)
  and [database session](../../apps/Korat.Cloud/Web/Spaces/MemberToolMaintenanceSession.cs)
  permit concurrent recordings. A recorder waits for maintenance before opening
  its first serializable transaction. Maintenance skips a busy activation without
  spending a write attempt. The fixture requires direct connections to one
  PostgreSQL database and a fixed set of activation keys. Stop on a missing
  mapping. Never mix participating and uncoordinated list writers.
- The recorder requests cancellation after five seconds. Lock, statement
  and idle timeouts are 3, 4 and 5 seconds, with one second for explicit
  release. It closes its dedicated connection between calls, including
  while waiting for the next upstream page.
- Maintenance requests cancellation after four seconds. PostgreSQL lock,
  statement and idle-in-transaction timeouts are 1.5, 2 and 4 seconds. Connection
  shutdown can take longer.
- On cancellation, timeout or a failed postcondition, discard the result.
  A lost commit acknowledgement can leave the outcome unknown. Check the
  installation and clocks and perform a fresh preview before any retry.
  Never replay a delayed completion to recover a list.

The exercise excludes transaction poolers, failover, mixed versions,
dynamic registration and production load. Keep current-slot removal, unknown
dates, policy transitions, restore protection, fair scheduling and quotas with
[#288](https://github.com/korat-ai/mcp-hub/issues/288). Do not copy the test
marker or enable this rehearsal on shared infrastructure.
