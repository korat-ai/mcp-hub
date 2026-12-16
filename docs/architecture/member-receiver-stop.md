# Closing the original employee receiver

Anna's access ends while a result is being routed to her Space connection.
Removing the address stops new local writes. A callback may already be
running on another thread. A new routing table, an empty registry and a
replacement subscription cannot say how that callback ended.

This is the local receiver obligation in [#85](https://github.com/korat-ai/mcp-hub/issues/85).
The [final HTTP write](member-response-history.md), consumer index, backend
admission, [HTTP execution](member-http-stop.md) and
[publisher](member-publisher-stop.md) have independent lifetimes. A receiver
observation never completes [the whole withdrawal](https://github.com/korat-ai/mcp-hub/issues/21).

## What a saved opening means

[Reserve](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Opening.cs)
one new receiver ID with the original handle before the employee grain can
subscribe. A serializable transaction inserts the receiver plan,
[consumer registration](member-consumer-index.md), zero
[transfer counter](member-transfer-history.md), zero response counter
and parent handle in that order. The deferred foreign keys require the
parent at commit. All four markers require serializable inserts so a concurrent
legacy opening cannot accidentally supply the missing parent. Existing
openings get no new markers during upgrade.

| State | Durable observation | What recovery can do |
| --- | --- | --- |
| Unknown | The opening lacks verifiable receiver evidence. | Keep unresolved. Never reconstruct it from the current address. |
| Planned | The original plan exists. No start or block has committed. | With verified withdrawal, attempt to block this exact plan. |
| Blocked | Recovery prevented the plan from starting. | A late start cannot win. |
| Started | The original grain won the right to attempt registration. | Ask for closure. Wait for its exact completion, even if no route can be found. |
| Drained | Local registration, subscription disposal and admitted writes completed normally. | Retain this observation across later passes. Check the other obligations. |

The [reservation](../../apps/Korat.Cloud/Mcp/Space/MemberReceiverReservation.cs)
is single-use. After indexing, the grain rechecks the original authority under
the opening locks and commits a conditional start against the original handle,
receiver ID, generation and grant. Start and block compete on one row. The
worker uses the verified withdrawal snapshot and the original handle. A lock
conflict requires a fresh snapshot. A future creation time leaves the plan
pending. The read-only path cannot block a registration.

The [grain](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.cs)
rechecks access and local state after the start reply. Failure or cancellation
before the subscribe attempt leaves an acknowledged start unresolved. An
ambiguous database acknowledgement gives no permission to retry, subscribe
or attest to cleanup. There is no timeout that promotes a start to a drain.

## Last local write

1. The [routing table](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.cs)
   attaches the completion callback to the new entry before awaiting setup.
   It seals admission under the same lock that admits writes. Close can return
   early when called from the very callback being closed.
2. Cleanup waits for setup, disposal of the installed or late subscription,
   and the last admitted write. Earlier writes ran serially. A failed or
   canceled write makes this registration uncertain even if a later write
   succeeds. A write that returns normally after cancellation is observable.
   The [grain bridge](../../apps/Korat.Cloud/Gateways/CallbackServerStreamWriter.cs)
   reports a failed call to this path while retaining its public stream contract.
3. The [NATS adapter](../../apps/Korat.Cloud/Gateways/NatsRelayBackplane.cs)
   limits caller cancellation to subscription setup for tracked connections.
   Cleanup stops the local reader, waits for its loop, awaits client disposal
   and checks the remaining channel and subscription end state. Unexpected
   termination or an observed disposal failure prevents confirmation.
   The ordinary subscription path retains best-effort cleanup.
4. Successful cleanup invokes only that entry's callback with an independent
   three-second wait budget. A conditional update stores the first completion
   for its exact receiver. An absent acknowledgement leaves no local claim
   of durable success. A later read can observe a committed update. Neither
   a foreground wait nor an Orleans deactivation callback is required for
   the worker to find unfinished work after a restart.

A drain is bounded by what the local client and callback report. It cannot
prove server-side unsubscribe, delivery to a device, recall of bytes already
sent or end of unrelated work on another host. [Reused addresses](member-delivery.md)
still require backend identity checks at admission.

## Rollout and recovery

Keep employee entry off. A recovery-only process can read histories ending in
AddMemberHttpExecutions or AddMemberResponseWrites with unknown receiver
state. AddMemberReceiverStops records receiver state but leaves consumer
registration history unknown. An absent table on the current schema fails
the scan. The table holds an opaque ID and timestamps per opening. No frame,
response body, token, or tool arguments are stored. See the
[aggregate counters](../operations/telemetry.md#member-session-recovery).

Coordinate writers before the first tracked opening. Single-host startup can
apply migrations even with entry off. The host compatibility check must cover
the actual catalog and rollback path before release. Use the reviewed migrator
in a transaction at READ COMMITTED with writers stopped for any downgrade.
The response, receiver and consumer index migrations take exclusive locks
and refuse to drop nonempty evidence.
An older fixed snapshot could miss a writer that committed before the lock.
After the first receiver record, including an unstarted plan, rollback to
the preceding writer cannot be assumed safe. Old handles stay unknown.

## Reproduce on synthetic data

Run the tests with an isolated PostgreSQL and Core NATS fixture. The default
fixtures use Docker. See [the broker test](member-delivery.md#evidence-and-remaining-work)
for a dedicated loopback broker and the release test runner for PostgreSQL.

```sh
dotnet test tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj \
  --filter 'FullyQualifiedName~.OrganizationPublicationWebTests.Receiver|FullyQualifiedName~.OrganizationPublicationWebTests.RegisteredCrossHost|FullyQualifiedName~.OrganizationPublicationWebTests.MemberRecoveryWorker|FullyQualifiedName~.SessionRoutingTableTests.|FullyQualifiedName~.SpaceMcp.MemberCatalogTests.'
```

- [Start and withdrawal](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverOrder.cs)
  wait for each other in PostgreSQL. [Migration tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverMigration.cs)
  exercise concurrent reservations, older snapshots, incomplete schema and
  refusal to lose history.
- [Recovery tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverRecovery.cs)
  separate a missing start reply from a lost confirmation before or after commit.
  [Callback tests](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.Receiver.cs)
  and [adapter tests](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.ReceiverNats.cs)
  inject failures and cancellations into otherwise controlled lifecycles.
- [The broker exercise](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverBroker.cs)
  uses a real broker with three connections and local routing tables. The
  [two web hosts](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.CrossHostResponse.cs)
  share PostgreSQL and exercise a held HTTP write through TestServer with
  synthetic backend adapters. These are separate tests in one process per
  case. Neither exercises an actual Orleans cluster or a desktop client.
