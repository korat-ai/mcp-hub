# Private workload sessions

The [first isolation case in #23](https://github.com/korat-ai/mcp-hub/issues/23#issuecomment-7924818951)
uses an internal workload and two customers calling a service with the same
name. Each connection has its own discovery catalog, replies and subscription.
The adapter runs inside one gateway with synthetic callbacks. Both hosted and
self-managed installations leave sessions disabled by default. There is no
public route or deployment setting.

For sessions backed by [shared authority](workload-authority.md), use
the asynchronous open methods. Each operation also checks the registration
and grant in PostgreSQL, including cached discovery and queued events.

## Who can use a session

A trusted gateway must verify the workload credential, customer, consumer,
audience and any delegated user. It must resolve the Space, approved service
revision and current grant before opening a connection and on each operation.
The [policy](../../apps/Korat.Cloud/Gateways/Admission/WorkloadPolicy.cs)
supplies the owner, traffic class, execution binding and upstream principal.
Keep these decisions server-side. A service name, client-supplied ID or
employee login cannot select a workload or its permissions.

Keep one [local gate](../../apps/Korat.Cloud/Gateways/Admission/LocalWorkloadAdmission.cs)
per organization in each process. Keep the opaque handle from `OpenSession`
with its original connection. Even two opens for the same verified route
receive different handles and session IDs. Bind the event source to that
handle when subscribing. Never look up a replacement connection by route
when a delayed event arrives. Call `CloseSession` on disconnect.

For a [customer read at the source](workload-source.md), open a dedicated
read session with a verified connector. Its handle accepts only reads
through that connector. General callbacks and subscriptions require a
separate connection.

## Operations and delivery

Pass the original handle and independently verified route to
[`RunSessionAsync`](../../apps/Korat.Cloud/Gateways/Admission/CoordinatedWorkloadAdmission.cs).
Every operation requires [local and shared admission](workload-capacity.md),
including cache hits and event reads. Budget for the measured request and
maximum response. Enforce the response bound while reading from the source.
A callback must report the actual recipient, including the session ID and
original policy partition, and honor cancellation.

| Operation | Successful local handoff |
| --- | --- |
| `Call` | Return a private copy of the reply. |
| `Discover` | Cache one complete catalog for this connection. A hit returns a copy without calling the source. |
| `Subscribe` | Return the acknowledgement and activate one subscription for the life of the connection. |
| `Notify` | Append a copy of the event to the subscribed session and return an empty response. |
| `ReadEvent` | Remove and return the oldest queued event without calling the source. |

Commit changes only after shared capacity confirms completion and the local
gate rechecks the live session, lease, recipient and byte limit. A mismatched
recipient, stale handle, duplicate subscription, missing subscription, empty
read or oversized reply yields `Denied` without a payload. An unconfirmed
finish yields `Indeterminate`. Never replay an uncertain call. A successful
read consumes the event at local handoff. There is no client receipt or
redelivery guarantee.

Events enter the queue in local confirmation order. Sources that need to
preserve their emission order must send one event at a time.

Subscription has a single attempt per connection once the gateway selects the
target under the local lock. This holds even if cancellation races the callback.
If the acknowledgement is lost, the source may still
be sending. Keep events disabled and require a new connection to subscribe
again. A rejected reservation before target selection leaves the attempt unused.
Tear down the old upstream subscription separately.

## Limits and recovery

Supply positive `WorkloadSessionLimits` to the local gate for tests. Each
traffic class has its own `PerClass` allowance. Apply `PerWorkload` within it
and `PerCustomer` across workloads for customer-facing traffic. Each session
retains at most one catalog and `EventCount` pending events, each bounded by
`MaxPayloadBytes`. Full queues and session limits return `Overloaded` without
evicting an existing entry. Admitted work remains charged on failure.
These memory limits apply separately in each process.

- `CacheLifetime` bounds catalog reuse. A new policy snapshot clears discovery
  across the organization. Unchanged registrations and grants keep their
  connections, subscriptions and queued events. An earlier discovery, including
  a hit selected while the entry was current and still within its lifetime at
  handoff, may finish for its original recipient. It cannot fill the new
  revision's cache. When two misses overlap, only the most recently dispatched
  lookup may populate the cache. A delayed answer cannot refresh an older list.
- `Lifetime` bounds the whole session, including running operations. Renewal
  cannot extend it. Idle sessions are checked on access and policy refresh.
  Expired entries can remain allocated between checks.
- Withdrawal, credential rotation, expiry and close retire affected sessions,
  discard their state and signal running work to stop. Invalidate the whole
  gate on an uncertain policy read. Recover with a fresh, higher revision
  following the [policy installation rules](../design/workload-admission.md).
  Reapproval requires a new connection and subscription.
- Restart loses local state. Revalidate and reopen before accepting traffic.
  To roll back, stop new sessions, close existing ones and follow the
  [shared capacity recovery procedure](workload-capacity.md) for outstanding
  workers. Preserve the ledger. Cancellation alone cannot prove a worker stopped.

## Evidence boundary

In the [admission tests](../../tests/Korat.Cloud.IntegrationTests/Admission),
give each synthetic connection a distinct catalog, reply and event. Hold a
call open with an event queued for customer A. Withdraw A's grant. Check
that A loses both deliveries while customer B and the internal workload
continue on their original connections. Repeat with a credential rotation
on a separate workload. After reopening, send an event to the old handle and
verify the new queue stays empty.

The [Linux workflow](../../.github/workflows/test-workload-capacity.yml)
provisions temporary PostgreSQL for the capacity ledger. The [customer tests](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadCapacityClusterTests.Sessions.cs)
use two Orleans silos in the same process. The [timing tests](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadCapacityClusterTests.SessionTiming.cs)
replace the capacity RPCs with controlled replies to hold reservation and
start independently. They advance time while the local gate selects a
recipient and again during a running call. Only the first delay should
block execution at the ten-second admission limit. The [local gate tests](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadSessionGateTests.cs)
advance a manual clock to check expiration and overlapping operations.
Session state stays in the gateway. These checks leave
credential enrollment, upstream identity verification, policy distribution,
real MCP delivery and recovery across hosts to separate acceptance tests.
Keep identifiers in protected audit records and payloads out of telemetry.
