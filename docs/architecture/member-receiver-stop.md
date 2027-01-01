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
   confirms each tracked connection, transfer, reply and readiness subscription
   before exposing it to a sender. SUB and a subsequent PING on the same
   connection share one command timeout per inbox. The client retains the SUB
   token, so the adapter detaches that token before waiting for PONG. Cancellation
   or failure during confirmation waits for unsubscribe and fails registration.
   PONG orders SUB on the connected broker. It cannot prove authorization
   or guarantee delivery across reconnects. The adapter rejects an already
   ended inbox after PONG. Under the registration lock, the routing table
   checks every tracked reader again because an earlier inbox can end while
   the last one is being set up. A failed group is disposed before registration
   fails and cannot attest to a drained receiver. Later failures remain subject
   to the shutdown checks below.
   Cleanup stops the local reader, waits for its loop, awaits client disposal
   and checks the remaining channel and subscription end state. Unexpected
   termination or an observed disposal failure prevents confirmation.
   [Buffered employee replies](member-transfer-history.md#two-replies-on-a-closing-connection)
   need independent outcomes for the original receiver. The ordinary
   subscription path retains best-effort cleanup.
4. Successful cleanup invokes only that entry's callback with an independent
   three-second wait budget. The [original receiver](../../apps/Korat.Cloud/Mcp/Space/MemberReceiverReservation.cs)
   records its first drain with a conditional update. If the database provider
   reports a transient failure, the callback waits 50–150 ms and retries the
   update once in a fresh context. Both attempts use the same deadline,
   handle, receiver ID and observation time. Cancellation stops the retry.
   The reservation, start, subscription and admitted writes are never replayed.
5. A lost reply can follow a successful commit. The condition on `DrainedAt`
   prevents a second write from changing the timestamp. Recovery reads the
   durable record before deciding completion. If neither attempt commits,
   or the receiving process exits before storing the receipt, the removal
   stays pending. A replacement worker cannot attest to another receiver's
   local cleanup.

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
  --filter 'FullyQualifiedName~.OrganizationPublicationWebTests.Receiver|FullyQualifiedName~.OrganizationPublicationWebTests.RegisteredCrossHost|FullyQualifiedName~.OrganizationPublicationWebTests.MemberRecoveryWorker|FullyQualifiedName~.OrganizationPublicationWebTests.PilotWorker|FullyQualifiedName~.SessionRoutingTableTests.|FullyQualifiedName~.SpaceMcp.MemberCatalogTests.'
```

- [Start and withdrawal](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverOrder.cs)
  wait for each other in PostgreSQL. [Migration tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverMigration.cs)
  exercise concurrent reservations, older snapshots, incomplete schema and
  refusal to lose history.
- [Registration during removal](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverRegistration.cs)
  holds the original subscription while the employee withdraws or loses an
  assignment. When registration is cancelled before the transport returns,
  the late subscription is disposed once. The receiver still needs its own
  confirmation after recovery. Replies to a colleague and a newly approved
  connection cannot settle that earlier registration. This test uses
  PostgreSQL and a controlled transport in one process.
- [Recovery tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverRecovery.cs)
  separate a missing start reply from a lost confirmation before or after commit.
  [Retry tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverRetry.cs)
  interrupt the update before execution or after commit, advance the clock and
  check both the original row and a second receiver. They also cover a second
  failure, cancellation and errors classified as permanent by the provider.
  [Callback tests](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.Receiver.cs)
  and [adapter tests](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.ReceiverNats.cs)
  inject failures and cancellations into otherwise controlled lifecycles.
- [Original receiver process loss](../../tests/release/EmployeeProcesses/ReceiverExit.cs)
  runs in the [employee process rehearsal](../../tests/release/check_employee_processes.py).
  A [child](../../tests/release/EmployeeProcesses/ReceiverExitChild.cs) registers
  one opening on the local routing table with a synthetic transport. It withdraws
  access, closes the consumer index and pauses in the cleanup callback before
  or after saving the original receipt. The router's wait expires in both
  cases before process loss. There is no backend or outstanding write.
  The supervisor compares independent PostgreSQL reads across process loss.
  A fresh worker with an empty registry gets a matching close from the simulated
  peer in both cases. Without the receipt, the owner still sees a pending
  confirmation with a scheduled retry. With it, exactly one completion event
  is recorded.
- [Loss during an admitted write](../../tests/release/EmployeeProcesses/TransferExit.cs)
  uses a [child process](../../tests/release/EmployeeProcesses/TransferExitChild.cs)
  with a simulated NATS inbox and the receiver's normal frame handler. The
  first frame reaches a writer that never returns. The second remains in
  the same inbox. The owner revokes the approval in one run and the employee
  withdraws it in another. The backend ends and the index closes. The
  child verifies that only one write began and the original second frame
  is still queued before it signals readiness.
  The supervisor checks the two PostgreSQL attempts before revocation,
  before and after process loss, and after a new worker runs. The first
  retains its claim and cannot be claimed again. The second has no claim.
  Neither has a final outcome. A terminal session and a successful close
  from a simulated peer cannot replace the missing drain receipt. The
  owner still has a pending retry and no completion event. A colleague
  receives distinct frames on one local route throughout. A new approval
  for the original employee receives only fresh frames on another route
  before and after recovery. Neither run uses a network broker or observes
  a device displaying a reply.
- In the open-index case, the employee withdraws access while the original
  route is active. The supervisor reads the open registration and missing
  receiver receipt from PostgreSQL on both sides of the child's forced exit.
  A replacement worker with an empty registry closes the original index.
  The supervisor checks the original start and missing drain receipt, then
  waits for PostgreSQL to reach the saved due time. Only this first retry
  uses a 250 ms interval in the fixture. Another process with an empty
  registry repeats the full pass. Both workers get a successful answer from
  the synthetic peer, but neither has the original receiver's receipt.
  The new check time must reach the previous due time. The next check is
  scheduled an hour out and the owner still has no completion event.
- The [live receiver test](../../tests/release/EmployeeProcesses/ReceiverExitNeighbors.cs)
  repeats the loss of a receiver after three different actions. The owner
  revokes an approval, the employee withdraws a request, or the owner ends
  membership and the employee rejoins by invitation. In each case the employee receives
  a new approval. The supervisor checks the recorded reason on the original
  activation before and after recovery. Each case uses its own handshake
  and must produce its own result.

  The supervisor keeps two routes open. The colleague and
  the newly approved employee receive distinct replies before the original
  receiver exits. Its index is closed, its local subscription is still
  active and there is no receipt. Another receiver on the new
  approval then closes and records its own receipt. After recovery, the same
  two routes receive fresh replies and the original removal still needs
  confirmation. These process checks use a synthetic transport and recording
  writers. They do not cover broker delivery, an installed client or a database outage.

  When the owner revokes a single approval, the supervisor also keeps a
  second application open for the same employee and publication. Its
  original receiver, session and writer must deliver four distinct replies.
  The first precedes revocation, the second precedes reapproval, the third
  follows process loss, and the fourth follows recovery. Both the employee and the owner must still see
  the second application's original approval. The release check requires
  a separate result for this case.
- [The broker exercise](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverBroker.cs)
  uses a real broker with three connections and local routing tables. The
  [two web hosts](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.CrossHostResponse.cs)
  share PostgreSQL and exercise a held HTTP write through TestServer with
  synthetic backend adapters. These are separate tests in one process per
  case. Neither exercises an actual Orleans cluster or a desktop client.
- [Owner continuity](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.OwnerDelivery.cs)
  uses one owner grant and a single bound writer for the same service.
  Each reply checks the session both in memory and in PostgreSQL, looks up
  the original active grant and reads a distinct marker from that writer.
  In [queued delivery](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedRemoval.cs)
  the marker crosses a separate NATS connection before removal, while the
  employee's first write is held and the next is queued, and after cleanup
  runs. In the process rehearsal the owner stays in the supervisor. Four
  markers travel locally before removal, while the original receiver is
  still alive after removal, after it exits and after a new worker checks
  the missing receipt. These tests observe delivery to a synthetic writer.
  Reading a document in an installed application remains a separate check.
- [Hosted recovery](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.PilotWorker.cs)
  uses a two-silo Orleans test cluster, a live NATS subscription and a replacement
  HTTPS host running the normal background service. It covers an opening whose
  synthetic source declines backend admission. The receiver can discover
  withdrawal during its own periodic check or via the worker. The test checks
  the durable outcome without attributing teardown to one of those paths.
