# Shared capacity for internal and customer-facing work

[Issue #23](https://github.com/korat-ai/mcp-hub/issues/23) · [Runtime design](runtime-and-operations.md) · [Local admission](../design/workload-admission.md)

The admission component runs inside the .NET/Orleans control plane. It is exercised
through a trusted gateway adapter. Public routes, enrollment, real upstream workers
and customer identity providers are still disconnected. The existing site and
application migrations do not install the optional capacity schema.

## Product contract

If two organization gateways have filled the two customer-facing slots, a third
gateway must turn down more work for that pool. Two internal slots can still be
used. Reversing the load preserves the customer-facing pool. Another organization
has its own limits. The examples use two slots for tests only.

[CoordinatedWorkloadAdmission](../../apps/Korat.Cloud/Gateways/Admission/CoordinatedWorkloadAdmission.cs)
takes an authorized route, measured request size, maximum response size and a
callback. The gateway must first obtain a verified workload, customer if applicable,
current publication, grant and upstream identity. Never copy these, the worker ID,
budget version or traffic class from client input. There is no employee fallback.
A worker ID identifies one process incarnation and must change after restart.

1. The [local gate](../../apps/Korat.Cloud/Gateways/Admission/LocalWorkloadAdmission.cs)
   checks the verified route against the installed policy. Its partition determines
   the organization, traffic class, workload, customer and allowed recipient.
   A refused local request never contacts shared capacity.
2. A [coordinator](../../apps/Korat.Cloud/Gateways/Admission/WorkloadCapacityGrain.cs)
   per organization and traffic class requests a reservation. A successful
   transaction charges one request and the input plus the maximum output to the
   organization and workload. Public work also charges the customer across
   workloads. The first admission opens a fixed window. Charges survive completion,
   failure, disconnection, replacement and policy changes until the window ends.
   Local limits can be stricter and may charge attempts refused by the shared pool.
3. The gateway watches the local lease before requesting capacity. Closing a
   session or withdrawing a grant cancels the wait. A late reservation needs a
   fresh local check before the gateway can ask to start. A second transaction
   starts the reservation once, before both the admission
   deadline and the permit expiry. The gateway checks the absolute and elapsed
   deadlines again under the local lock, after waiting for it and sweeping
   expired leases. This check precedes selecting a recipient or consuming a
   subscription attempt. Once admitted, the worker is independent of the setup
   timer and receives a cancellation token bounded by local and shared
   lifetimes. When an unchanged grant and registration are renewed, a pending
   timer rechecks the latest policy expiry under the same lock. Renewal cannot
   move either execution limit. Withdrawal signals cancellation without waiting
   for user code under the local lock.
4. The callback must enforce its byte cap while reading and return only after
   execution stops. It supplies the independently resolved recipient, bounded
   response and optional stop acknowledgement. Finishing a reservation releases
   concurrency exactly once. Delivery requires a current started reservation,
   matching recipient, live local permission, timely completion and acceptable
   response size. A result authorizes the local handoff only. Client delivery
   and durable receipt remain separate.

## Failure and recovery

- No application queue. The coordinator's [non-reentrant scheduling](https://learn.microsoft.com/en-us/dotnet/orleans/grains/request-scheduling)
  can add RPC delay. The adapter applies a ten-second admission deadline, including
  queueing and transport. Database time is authoritative for the window and expiry.
  Keep clocks synchronized. Setup and cleanup calls have bounded waits.
- The [PostgreSQL ledger](../../operations/workloads/capacity.sql) uses a locked
  pool row under READ COMMITTED. [NOWAIT](https://www.postgresql.org/docs/16/explicit-locking.html)
  contention at reservation can produce `Overloaded` even below the numerical
  limit. Internal and external pools lock different rows. Missing configuration,
  stale configuration and unconfirmed storage operations cannot authorize work.
  Shared capacity is independent of in-memory Orleans storage.
- An issued permit identifies a unique allocation. Duplicate attempts are rejected
  through their original RPC deadline. Never retry an uncertain invocation.
  An unstarted permit holds a slot until the earlier of the admission deadline
  and the permit expiry. The admission deadline no longer applies after start.
  A started permit still occupies a slot after expiry. A late finish can
  release the slot but cannot return a usable result.
- If admission ends during the start request, no worker is dispatched. The
  gateway attempts cleanup with an independent timeout. An unconfirmed finish
  after issuing start yields `Indeterminate`, even if no callback ran. A
  reservation that never reached start can expire without a supervisor.
- A normal cancellation acknowledgment sets `Stopped`. An exception during work
  or an uncertain finish yields `Indeterminate` and no payload. If the worker
  has not confirmed termination, keep the slot occupied. The supervisor must
  stop that incarnation, verify its termination and call `FenceStoppedWorkerAsync`
  for each affected pool. After the fence commits, the old worker cannot start,
  reserve or finish more work in the pool. Use a new worker ID on replacement.
  A timeout, a failed heartbeat or loss of a silo alone cannot prove termination.
  There is no automatic supervisor or time bound on this operational step yet.

## Provisioning and rollout

For a laboratory deployment first install the [SQL file](../../operations/workloads/capacity.sql)
once in a dedicated PostgreSQL 16 database. Use one atomic transaction. Provision
an explicit pool row per organization and class (1 internal, 2 customer-facing).
Specify positive limits for concurrent work, requests and bytes for every scope,
plus a window and lease duration in milliseconds. The example
[fixture](../../tests/Korat.Cloud.IntegrationTests/Admission/CapacityDatabase.cs)
creates and disposes a fresh database per test. Never run the fixture against an
existing installation.

Hosted deployments need consistent policies and the same durable database
across all replicas. Self-managed installations also need to retain this
ledger through upgrade and restart. Keep administrative writes separate from the
coordinator's database role. The runtime uses schema access, function execution,
pool reads and updates to `observed_ms`, permit reads and mutations, and reads
and inserts on stopped workers. Restrict direct access to trusted control-plane
identities. The ledger contains opaque operational identifiers and no tool contents.
Keep IDs out of metric labels. It does not replace the audit trail.

Advance the affected pool's budget version for a configuration change and refresh
all adapters. Each adapter has separate internal and customer-facing versions
for its organization. A stale customer budget leaves internal work available.
Keep pool identity and window duration stable. The active window and executing
permits survive a revision. To roll back, stop admitting managed work, drain or
fence confirmed stopped workers and keep historical state through all accounting
windows and outstanding requests. Do not redirect shared work to local-only limits
or drop the ledger under a running worker.

## Verification and remaining work

The [Linux workflow](../../.github/workflows/test-workload-capacity.yml) exercises
the existing single-process tests, independent database writers and a pair of
Orleans silos in one test process. The test creates its own PostgreSQL 16 instance
on a private Unix socket. It requires passing results from all five test classes,
including [renewal and cancellation checks](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadCapacityDeadlineTests.cs)
with a controlled clock. The
[cluster suite](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadCapacityClusterTests.cs)
uses synthetic callbacks. It reports offered and admitted rates over each batch,
decision latency percentiles and test-process memory. These measurements include
test setup in the first call and fresh database connections. They are unsuitable
for production sizing.

The ledger aggregates charges in the current window on admission and reclaims
expired rows in bounded batches. Stopped-worker IDs are retained. Evaluate storage
growth, query cost, worker retirement and cleanup policies before sustained load.
Shared database resources, Orleans scheduling and downstream CPU still need
separate operational limits. Verify dedicated worker pools, supervisor recovery,
policy distribution and repeated load on separate hosts before enabling routes.
The [private session adapter](workload-sessions.md) adds connection-specific
discovery, replies and subscriptions to this path. Its synthetic tests cover
local handoff. Verify isolation at the actual source and at the client before
enabling real upstream sessions.
