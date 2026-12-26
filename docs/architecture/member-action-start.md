# Starting a restricted employee HTTP action

[Issue 346](https://github.com/korat-ai/mcp-hub/issues/346) covers the last
queue wait before one **anonymous HTTP** call. Anna selects a read. Marina
removes that choice from Anna's app while a previous read waits for an
answer. A queued read loses its authority, even if Marina immediately
restores the same definition. A fresh selection can proceed. Boris keeps
his own access.

The [employee entry](employee-action-entry.md) still withholds restricted
calls. Only isolated tests connect the internal selection to this worker
path. Keep enrollment and editing closed on serving hosts. There is no
new user endpoint, operator flag, client change or OAuth change.

## Identity across the queue

1. [Freeze](../../apps/Korat.Cloud/Gateways/MemberActionOffer.cs) one
   server-side selection with the exact request bytes, original tool
   name, positive backend JSON-RPC ID and a short absolute deadline.
   Generate a fresh attempt ID just once. The [Orleans record](../../src/Korat.GrainInterfaces/MemberActionDispatch.cs)
   carries the employee grant and execution stamp, receiver, policy revision,
   action generation, observation, snapshot identity and digests. Keep it
   separate from the frame. The admission digest is an equality check on
   the server's reconstructed binding. It conveys no authority of its own.
2. The [router](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.cs)
   requires this HTTP session and its aggregator. Use a distinct Orleans
   method. An unavailable route or incompatible receiver cannot select
   the ordinary method. The [worker](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.cs)
   copies and validates the bytes, queues the call on the existing consumer,
   checks the worker stamp again and waits for capacity. Only the original
   request goes to the source. Never use a name, a preceding list, JSON
   supplied by the caller or a tool annotation as a policy decision.
3. After the waits, the receiver creates a private reservation ID. The
   [start coordinator](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActionStart.cs)
   independently verifies the employee and application, live grant and
   publication, registration, receipt, running execution, ungapped stream,
   definition bytes, review window and stored choice. A change to any
   relevant identity invalidates the selection.

The restricted grain call remains active through the start decision. The
[Orleans cancellation contract](https://learn.microsoft.com/en-us/dotnet/orleans/grains/cancellation-tokens)
propagates cancellation only during an active call. The receiver waits
on a per-frame signal, with a deadline of at most five minutes and an
independent consumer lifetime. The interface allows interleaving so
another employee can proceed. A stopped queue releases waiting callers
without acknowledging an unprocessed frame. An acknowledged decision
can also be a refusal with a correlated response. It does not prove the
HTTP client ran. Once the grain call has returned, later caller cancellation
is outside that handoff. Remote cancellation requires delivery of the signal.

## Ordering and failure

Use the [owner review lock order](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionReview.cs).
Pin the service binding including the activation first. Lock registration
and receiver, receipt before session, live execution, read head, stream,
observation, then the policy. Use a short local lock timeout. The writer
and reserving transaction use [Read Committed](https://www.postgresql.org/docs/16/transaction-iso.html)
and read pending starts in a fresh statement after acquiring the common
[row locks](https://www.postgresql.org/docs/16/explicit-locking.html).
A shared lock alone would be insufficient for a stale snapshot of an
insert in another table. Hold no worker lock or remote call in this transaction.

| First committed fact | Consequence |
| --- | --- |
| New owner decision | A reservation must select the current revision. Reinstating a name cannot revive old work. |
| Pending reservation | A conflicting edit returns busy without a receipt or a change audit entry. Retry the edit after settlement. Another grant has its own admission. |
| Stream gap, new read or revocation | Further admissions fail. A new observation cannot become current over a pending start. Full removal waits for all outstanding starts and the existing closure history. |

Policy edits and completion of removal are the coordinated boundaries.
A hard revocation or invalidation may begin immediately. An attempt
already reserved can still cross the local invocation point after the last
remote authority check. Do not report completion at the instant a revocation
row is written. Process scheduling can pause between checks, including
across [Orleans turns](https://learn.microsoft.com/en-us/dotnet/orleans/grains/request-scheduling).

The [start ledger](../../src/Korat.Persistence/MemberActionStart.cs)
enforces one pending start per activation and grant. A unique attempt,
reservation and session plus backend request ID prevent reuse. A confirmed
commit is necessary before the sender can act. Recheck the durable state
and local time bounds. Under the worker witness lock check the dispatch
permission, cancellation, deadline and local version, then invoke
[`HttpClient.SendAsync`](../../apps/Korat.Cloud/Mcp/Http/HttpMcpClient.cs).
Settle the row outside that lock and before awaiting the source reply.
Only the original reservation can transition the row once.

| Stored state | Meaning |
| --- | --- |
| `pending` | This attempt may still start. Further starts and conflicting edits for this grant must wait or fail. |
| `skipped` | The original sender established that invocation never began and cannot begin later. |
| `started` | The sender invoked the HTTP client and obtained a task. This says nothing about remote completion. |
| `uncertain` | The invocation threw synchronously. Delivery cannot be ruled out. |

A [lost commit acknowledgement](https://learn.microsoft.com/en-us/ef/core/miscellaneous/connection-resiliency)
never authorizes delivery. A worker which has not invoked the sender
may confirm a skip for its own reservation. A lost settlement acknowledgement
allows one repeat of the same conditional database write. Never retry
the business operation, transfer the reservation, infer a skip from elapsed
time or use a replacement approval. An unconfirmed settlement withholds
the response. If the HTTP client was invoked, signal cancellation and
await its return before releasing the request, the capacity permit or
the worker's execution. A non-cooperative handler can delay shutdown.
A process disappearing before confirmation can leave the
grant blocked indefinitely. Preserve the row, stop affected traffic,
retain the original receiver and execution evidence, and report removal
as pending. No automatic takeover or operator clearance is provided.
Require the [recovery procedure](https://github.com/korat-ai/mcp-hub/issues/349)
before activation. No exactly-once
execution or recall guarantee is implied.

## Remaining work before activation

- [Response admission](https://github.com/korat-ai/mcp-hub/issues/348)
  remains open. The worker checks correlation, current selection and evidence before
  offering the result locally. Its last read cannot serialize a later
  push, a transfer under [#85](https://github.com/korat-ai/mcp-hub/issues/85)
  or a [buffered HTTP write](../../apps/Korat.Cloud/Web/Mcp/Space/SpaceMcpDispatcher.cs)
  against a concurrent decision. Carry the same attempt, session, revision
  and selection through each release boundary. Recheck after waits, order
  release with changes, and track unresolved writes through removal.
- Old application versions can ignore a start. Upgrade storage first and
  keep all restricted entry points closed across the fleet. Before any
  rollback stop and drain affected traffic on all hosts. Preserve policy,
  enrollment, start history and audit. The migration permits schema
  downgrade only with an empty start table. Retain a populated schema and
  fix forward. Rehearse mixed hosts and recovery in isolation.
- The ledger stores IDs, state and times. It contains no request bodies,
  tool names, output or credentials. It grows with attempts. Establish
  retention, archival with replay protection, per-organization cost limits,
  operational reporting for outstanding starts and throughput tests before
  use at scale. It is separate from the owner's decision audit.
- [#9](https://github.com/korat-ai/mcp-hub/issues/9) retains the employee
  entry, transport coverage, owner controls in three languages and
  installed-client verification.

## Evidence and limits

[Queue tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedActions.cs)
and [isolation tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedActions.Isolation.cs)
use separate providers and database connections, an in-process router
and worker, and a synthetic HTTP handler. They distinguish accepted
frames, HTTP attempts, decoded reads at the source and replies. The
[reservation](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.cs),
[interruption](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.Interruption.cs),
[removal](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.Retirement.cs),
[concurrent transactions](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.Ordering.cs),
[shared proxy](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.Colleague.cs),
[HTTP drain](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.Drain.cs),
[routing](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.MemberActionRoute.cs)
and [migration](../../tests/Korat.Persistence.Tests/MemberActionStartMigrationTests.cs)
tests cover the separate failure boundaries. A deferred SQL error, a lost
acknowledgement interceptor and a stopped test worker exercise specific
outcomes. The synthetic RPC breaks cancellation propagation on return.
The fixture does not exercise Orleans scheduling, a full network
partition or a fleet restart.
