# Local workload admission

This is an internal, single-process step toward [#23](https://github.com/korat-ai/mcp-hub/issues/23).
Neither hosted nor self-managed gateways currently enable it. It adds no network route,
credential issuer, authorization grant, configuration key or worker. Rollback requires only
reverting the code and tests. No schema or stored state changes.

## Trust and lifetime

Keep one [gate](../../apps/Korat.Cloud/Gateways/Admission/LocalWorkloadAdmission.cs)
per organization across calls and reconnects. A future trusted adapter must verify the
workload credential, customer, delegated user if any, consumer and audience. Check current
membership, publication approval and Space access independently. Never deserialize
these inputs directly from a request. The gate only compares the verified inputs to
[explicit policy](../../apps/Korat.Cloud/Gateways/Admission/WorkloadPolicy.cs).
Use opaque internal IDs throughout. Never log a partition or credential.

Install complete authoritative reads in order, with a strictly increasing organization
watermark per fresh read. Reject stale reads. Invalidate immediately on failure or an
uncertain read, including a failed refresh. Serialize invalidation with reads so a
delayed pre-outage response cannot reopen access. Obtain a fresh read before recovery.
Policy lifetime starts at installation, so the adapter must bound read age independently.
Use new credential generations on rotation and new grant generations for changed rights.
A service name conveys no authority. A caller and service revision must resolve to one
grant. Shared bindings and upstream accounts across verified callers are unsupported.

Use the entire partition from a successful admission for any future backend state.
New reads invalidate cache keys across the organization. Unchanged in-flight grants
remain valid on their original partitions. Check the independently resolved recipient
partition and actual response length with `TryComplete` immediately before a single
delivery. Cancel on disconnect. Do not replay uncertain calls. Revocation fences the
decision under the local lock. Transport delivery after that decision is outside the gate.

## Capacity and evidence

Each traffic class has separate limits for the organization and workload. Public
work also consumes a customer budget across workloads. Reject immediately on
overload with zero queued requests. Charge one request and the measured input plus
the maximum response at admission. No refunds on failure or cancellation. Enforce
the response cap while reading upstream to avoid unbounded buffering. Fixed windows
can burst at boundaries. Concurrent reservations survive a window reset. Expired
reservations are reclaimed on the next admission, completion or policy installation.
Reclamation cannot stop a running backend worker.

Run the synthetic tests in one .NET 10 process from the repository root.

```sh
dotnet test tests/Korat.Auth.Tests --filter FullyQualifiedName~LocalWorkloadAdmissionTests
```

The pressure test offers 64 calls to one class while holding every admitted lease.
With concurrency 2, 100 requests and 1,000 bytes per 10 seconds, exactly 2 enter,
62 are rejected and both slots in the other class remain available. The test reverses
the classes. A manual clock checks a 15-second reservation and 60-second policy age.
These are test values. No production defaults have been chosen.

The checks exercise key equality and admission decisions only. Before enabling either
deployment mode, integrate authenticated reads, durable revocation, actual discovery,
sessions, caches, subscriptions, delivery and worker cancellation. Partition worker
pools and issue fenced capacity allocations across replicas. Independent instances
multiply the limits and process restart forgets all charges. Measure sustained rates,
latency percentiles, resource use and worker loss across replicas before claiming an
internal reserve under load. Export only bounded decisions as metric labels and keep
identity attribution in protected events.

The optional [shared coordinator](../architecture/workload-capacity.md)
wraps this gate for multi-replica use. It preserves local authorization and
adds durable, organization-wide reservations before a callback may run.

[Private sessions](../architecture/workload-sessions.md) use the coordinated
path for every operation, including a local catalog hit or a queued event read.
Pass the verified route alongside the original session handle. A reissued
grant needs a new connection.
