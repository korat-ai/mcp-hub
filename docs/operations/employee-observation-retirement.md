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
```

The [runner](../../tests/release/check_employee_retirement.py) starts a new
cluster on a private Unix socket, overrides the test database settings and
removes the temporary cluster on exit. It verifies the required cases and
their exact argument rows in the test report. A skipped or missing case fails
the rehearsal. Expect a required-case count and a passed-case count. There is
no database address, organization selector or write switch for an operator
to supply. For a deployed installation use only the
[read-only inventory](../architecture/member-tool-observations.md#measure-one-organizations-stored-lists).

## What the two operations do

1. The [fixture](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeListStatusFixture.cs)
   resolves the organization from the original request, activation and grant.
   In a newly migrated database it binds the one organization, a new installation
   ID and the effective review interval to a single test marker. The organization
   override wins over the default. All participating hosts use the same startup
   policy, clock and in-process coordinator. A normal host has no maintenance
   service, marker, worker or route.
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
- The [coordinator](../../apps/Korat.Cloud/Web/Spaces/MemberToolMaintenanceGate.cs)
  permits concurrent observations. New observations of an activation under
  maintenance wait before opening their serializable transaction. The recorder
  releases its lease between calls. No callback is replayed. Every participating
  writer must be in one process using that coordinator.
- The operation requests cancellation after four seconds. PostgreSQL lock,
  statement and idle-in-transaction timeouts are 1.5, 2 and 4 seconds. Connection
  shutdown can take longer.
- On cancellation, timeout or a failed postcondition, discard the result.
  A lost commit acknowledgement can leave the outcome unknown. Check the
  installation and clocks and perform a fresh preview before any retry.
  Never replay a delayed completion to recover a list.

Keep current-slot removal, unknown dates, policy transitions, multi-process
coordination, restore protection, fair scheduling and quotas with
[#288](https://github.com/korat-ai/mcp-hub/issues/288). Do not copy the test
marker or enable this rehearsal on shared infrastructure.
