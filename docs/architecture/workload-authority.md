# Shared authority for isolated workloads

[Issue #23](https://github.com/korat-ai/mcp-hub/issues/23) · [Private sessions](workload-sessions.md) · [Customer reads](workload-source.md) · [Shared capacity](workload-capacity.md)

Withdrawing one customer's approval in the shared database can stop a read
already running on one gateway and prevent its stale handles from being used on
another. The gateways retain their own sessions. Other approved customers and
internal workloads can continue with their existing connections. This component
is exercised through trusted adapters. Application startup and public routes
have yet to integrate the publisher and reader.

## Authority and publication

The [authority schema](../../operations/workloads/authority.sql) stores an
organization's current policy revision and entries for workload registrations
and grants. A grant entry carries the complete registration and grant pair,
including the verified caller route, service revision, binding, effective
principal and both generations. A separate current registration entry must match
the registration in the pair. The reader checks exact record equality and
requires a database revision at least as high as the local partition's revision.
Unchanged pairs remain usable across unrelated policy changes until local expiry.

Only the trusted policy publisher may call
[`PublishAsync(policy, expectedRevision)`](../../apps/Korat.Cloud/Gateways/Admission/PostgresWorkloadAuthority.cs).
Supply a complete validated organization snapshot. Bootstrap uses expected
revision zero. Later writes compare with the current revision and advance it to a
strictly higher value. Competing writers serialize on the organization head. The
head and all entries commit in one transaction, or the whole publication fails.
Resolve a failed comparison against the latest trusted policy before retrying.

An entry omitted from the current revision is retired. Its row preserves the
highest generation. Reusing its identifier after removal requires a higher
generation. A continuously present identifier can retain its generation only
with its exact identity unchanged. Credential rotation requires a higher
registration generation and higher generations for affected existing grant IDs.
Reapproval creates a fresh generation or grant ID and cannot restore old sessions.

## Checks, withdrawal and recovery

1. Install a verified local snapshot and pass an `IWorkloadAuthority` reader
   when constructing the local gate. Use `OpenSessionAsync` and
   `OpenCustomerReadSessionAsync` for session establishment. Shared gates refuse
   the original synchronous open and standalone admission methods.
2. Local checks reserve concurrency for the authority read. Only a positive
   decision spends the request and byte allowances. The gate rechecks every
   balance in the current window under its lock before applying any charge.
   The coordinated adapter checks durable authority before these charges and
   shared capacity reservation, again after start
   before dispatch, and after capacity confirms completion before local handoff.
   Even cached discovery and queued events follow this charged path.
3. During dispatched work the [monitor](../../apps/Korat.Cloud/Gateways/Admission/WorkloadAuthority.cs)
   waits 500 ms between checks of that operation's approval. Each read has a
   two-second decision timeout, subject to shorter request deadlines. A negative
   read retires the affected local route, sessions and leases and signals their
   cancellation. A failed or timed-out read also retires that approval. A late
   negative read for an old identity leaves its replacement intact.
4. The adapter awaits the worker's actual return, including an acknowledged stop.
   Shared capacity is released only after confirmed completion or the existing
   [worker recovery procedure](workload-capacity.md). Withheld results carry no
   payload. A blocked source read must honor cancellation and report its receipt.

Recovery needs the trusted adapter to synchronize a freshly committed policy at
a higher local revision. The authority reader only validates local approvals.
It cannot install missing or retired routes. Open new handles for reapproval.
Idle handles are checked on use, and local policy and session lifetimes still
apply. Cancellation is cooperative and the sampling settings impose no fixed
bound on worker termination. A withdrawal committed before the final authority
SELECT's statement snapshot is visible to that check. Commit may race its
subsequent local handoff or delivery. Previously delivered bytes cannot be recalled.

## Deployment and rollback

For a laboratory installation apply the [authority SQL](../../operations/workloads/authority.sql)
once in a transaction alongside the optional capacity schema. Hosted replicas
and self-managed replicas must use the same database primary for each deployment.
Restrict writes to the trusted policy publisher as sole authority writer. Gateways
need schema access and SELECT on authority tables. Reserve reader connection and
database capacity independently of blocked source reads and capacity admission.
Protect policy identifiers and exclude identities, requests and payloads from logs.
Before rollback stop new managed operations, close sessions, drain or fence
confirmed stopped workers and preserve both authority and capacity state. Never
rewind revisions, erase generation history or resume managed work in local-only mode.

## Evidence boundary

The [store tests](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadCapacityClusterTests.AuthorityStore.cs)
exercise competing full snapshots, retained generations, exact identities and
organization isolation. The [cluster journeys](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadCapacityClusterTests.AuthorityJourneys.cs)
hold a synthetic PostgreSQL source read open, withdraw only its durable approval,
verify an acknowledged stop and slot recovery, and check old discovery and event
handles after withdrawal, rotation and reapproval. The
[timing tests](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadCapacityClusterTests.AuthorityTiming.cs)
cover authority loss at admission boundaries, outage, late reads and retention
of uncertain capacity. The [quota cases](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadCapacityClusterTests.AuthorityQuota.cs)
check two buyers sharing a final request or byte allowance and competing approvals.
Two Orleans silos share a test process. These tests leave
separate-host operation, real credential and upstream
integration, production policy distribution, client delivery, failover, and load
sizing to further acceptance checks.
