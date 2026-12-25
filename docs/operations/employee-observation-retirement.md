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
Require all four success lines on standard error and one validated
[discovery summary](#measure-employee-discovery) on standard output.

```text
Verified both organizations during overlapping reservations
Verified both employee maintenance processes
Verified both organization budget orders and both shared table controls
Verified both observation workers, four capacity orders and stopped worker recovery
```

The extra entry point and process tests exist only in this temporary build.

The pair observes actual database waits in both arrival orders for starting
and completing a list. It also exercises a pending reservation, competition
between operators, cancellation after the update, and a third process exiting
with an open transaction. A subsequent preview and retry check the committed
state. Separate cases cover another organization making progress and a missed
notification from a second session of the same grant. The first runner also
checks loss of the recorder connection and loss of just its shared lock
between two transactions.

## Read the budget checks

The same commands exercise a separate [test-only storage policy](../architecture/member-tool-observations.md#rehearse-a-per-organization-byte-limit).
The first command checks an initial refusal one byte below the required
size, an exact fit, repeated reads and rotation, expiry during acceptance,
interruption before commit, a lost reply, owner searches and four stale
cursors. An earlier listing from a second authorized session completes
late after a refusal, during a new attempt and after recovery. Both completion
paths must preserve the winning state. Withdrawal retains bytes and only a
committed cleanup releases space. The fixture changes the limit only between attempts.

The second command places two writers in separate processes on a single
database with shared tables. Organization A has room for one additional
list. Both arrival orders must show one acceptance and one recorded refusal.
While one writer waits, B must read, replace and reread its own list.
In the operator-first run a cleanup frees enough space on the winning
activation. With the limit unchanged, the refused callback remains refused
and a new listing of the same actions succeeds. The controls repeat both
orders with a pause immediately before commit.

Require six distinct receipts, one for each process, one for each admission
order and one for each control. A missing receipt, serialization failure or
unrecognized result fails the command. An admission interrupted by PostgreSQL
`40001` stops before its success receipt. In a control, the aggregate can
identify the interrupted writer and order. Check the committed state before
starting another observation. Do not replay the old callback.

This scenario proves the specified interleavings on a small private dataset.
It provides no default allowance, production capacity estimate or guarantee
for a saturated installation. The fixed marker permits retirement only
for A. Both organizations have independent recording limits.

## Read the capacity checks

The [optional observation limit](../architecture/member-tool-observations.md#rehearse-one-active-observation-per-organization)
uses the same two commands. The first checks employee listings, owner
comparisons, stream changes and retry, cancellation, lost storage replies,
shutdown and an unavailable slot table. A control keeps a reader between
pages after a change has cleared all pending rows and read heads. The
ordinary host must still serve the verified comparison without either
capacity table. Five delayed worker stamp cases cover both sides of the
first listing and its one retry, including late success, fault and cancellation.
Another case withdraws the employee's grant between two pages. The normal
access check must stop the second page and leave the stored lists intact.

The second command requires eight additional confirmations. Each writer
must finish. Each of the four [arrival orders](../../tests/release/EmployeeProcesses/CapacityOrders.cs)
must finish independently. Use two sessions of the same grant or two
employees separately approved for the same source, with each host going
first. A callback in the running reader signals the start
of optional work independently of PostgreSQL. While that reader waits for
page two, A's second session gets both authorized pages without starting
another observation. The test publishes the tools into the in-memory
aggregate catalog, resolves the guide and explicitly requests one synthetic
read. Discovery alone must issue zero reads. B saves and rereads its own list.
The checks sample both writers for open transactions and advisory locks
during page waits. Idle pooled connections are expected. After release, the
skipped session must refresh successfully. The checks include the stored
byte totals, access records and audit.

The last two confirmations cover a separate [child process](../../tests/release/EmployeeProcesses/CapacityExit.cs)
and its supervisor. The occupied row must survive process exit until the
supervisor confirms the PID has exited and retires that worker. The surviving
worker must then record a fresh authorized list. A missing confirmation or
unexpected value fails the run. Never clear an occupied slot based on age.
The test uses scripted pages and a private database. It does not establish
production throughput or prove an installed client can connect.

## Measure employee discovery

The ordinary two-process run includes a three-round check inside the recorder.
To run the longer [measurement](../../tests/release/EmployeeProcesses/DiscoveryLoad.cs)
alone, use the same prerequisites and a fresh private database.

```sh
python3 -B tests/release/check_employee_processes.py --postgres-bin "$PG_BIN" --measure-discovery
```

Require exit code zero and a single JSON object with `rounds` equal to 64.
Both modes first run a [controlled reservation check](../../tests/release/EmployeeProcesses/ReservationOrder.cs)
on a separate database. With two different employees and no outstanding tickets,
pause one serializable transaction just before the ticket insert. The second
organization must finish a fresh listing and confirm its saved revision before
the first transaction resumes. The first must then save its own revision without
changing the second. This step is outside all timings. Require `Verified both
organizations during overlapping reservations` on standard error.

The recorder checks each case on one host, first with collection disabled
(`off`), then enabled (`on`) in a separate database. Both runs use the same
two organizations, three distinct approvals and one optional slot per organization.
The first employee belongs to both organizations and holds a separate grant
in each. The second employee belongs to the busy organization. The fixture
warms up each session with one listing. Each measured listing uses
the existing authorized session and a new in-memory backend with two scripted
pages. Each page requires the normal dispatch check. No tool calls are expected.

Read each group separately. In each round the busy organization's first
listing (`held`) stops between pages until all of the following have finished.

1. The second employee refreshes seven times. The quieter organization requests
   a listing (`quiet`) concurrently with that loop. Neither first listing can
   request its second page until the other has started. Any wait for this
   rendezvous is included in the timing. Both tasks must finish before
   checking the result against storage.
2. The second employee makes an eighth request. The eight listings make up
   `busy`. With collection on, none may start optional work. The last leaves
   a read head for this employee while the prior saved data stays unchanged.
3. The quieter organization always requests a separate list (`quiet_check`).
   Its first result stays in the measurement even if it was unsuccessful.
   The check must save a new revision with collection on. The original
   listing must still own the same slot in the other organization.

After the holder finishes, `recovery` requires the second employee to refresh
and clear the outstanding ticket. The access records and audit must still match.

* `listed` counts complete authorized two-page responses. With collection on,
  `observed` counts confirmed fresh saves and `skipped` counts listings without
  one. A worker callback alone cannot confirm a save. A missed simultaneous
  save must leave the previous payloads and dates intact. The live reader
  must withhold that old result. Skips include storage interruptions, so a
  count alone cannot identify a database error or a capacity refusal. With
  collection off both optional counters must be zero.
* `p50_us`, `p95_us` and `max_us` are nearest-rank elapsed microseconds for
  the listing operation, including page authorization and optional recording.
  Setup, warm-up and subsequent verification are outside that timer. The
  holder also includes the deliberately nested work and checks. Compare the
  other groups to their matching groups with recording off.
* `busy_store` and `quiet_store` sample the [inventory](../architecture/member-tool-observations.md#measure-one-organizations-stored-lists)
  before the last holder resumes. `payload_bytes` covers the current and
  previous lists together. Compare this separately with the counts and field
  bytes for receipts, heads, stream markers and gaps. No stream gap is
  induced in this workload. The storage tests cover several per receipt.

A successful check can still report missed simultaneous observations. Inspect
`on.quiet.skipped` before drawing conclusions. Scheduling two tasks does not
guarantee overlap of individual SQL statements. The numbers describe a small,
closed workload with shared tables, simulated pages and no network delay.
They cannot establish production capacity, fairness at saturation or a
recommended customer limit.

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
dates, policy transitions, restore protection, fair scheduling and production limits with
[#288](https://github.com/korat-ai/mcp-hub/issues/288). Do not copy the test
marker or enable this rehearsal on shared infrastructure.
