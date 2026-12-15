# Confirming a member HTTP worker stop

[Stage 7, #83](https://github.com/korat-ai/mcp-hub/issues/83) asks when the
original HTTP worker finished after access ended. The local observation
below is process scoped. The storage design is a proposal for separate
review. This change adds no migration or public entry point.

## What survives a restart

Each [proxy](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.cs)
`ConsumerUpstream` owns one execution. A close can remove it from the
dictionary while a request is still running. A later frame can create a
new execution with the same session and connection. Capture the original
execution before close. Keep the Orleans turn free while it winds down.

| Work | Last local observation |
| --- | --- |
| Inbox and POST | Input is closed, queued frames discarded, in-flight processing and serialization finished. |
| [Notifications](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.Notifications.cs) | GET and renewal loops have exited and cleanup has released the stream, client and synchronization resources. |
| [Handoff](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.cs) | Each submitted route write or publish has settled, including worker-initiated close and payload-limit notices. Cancelling a wait can leave the original operation running. |

The [handoff tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpStop.cs)
hold a synthetic local stream writer or a simulated backplane in the
same routing table. The [address reuse test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpGeneration.cs)
uses two employee accounts on one service. The owner removes one
assignment while a response is in flight. The other employee reads
through the same worker before, during and after shutdown.

The [restart test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpRestart.cs)
holds a synthetic GET after cancellation. Withdrawal has already closed
the session and sealed admission. A fresh recovery worker saves a pass
while the read is held. After the local worker exits, another worker
reprocesses the same PostgreSQL records. Both see the original admission
as `RequiresTransport`. Both leave the work pending. The test recreates
readers and workers in process and uses simulated peers.

The [receipt](../../src/Korat.Persistence/MemberSessionReceipt.cs)
records admission. The [opening](../../src/Korat.Persistence/MemberOpenIntents.cs)
pins a publication revision in `ExecutionBinding`. Neither identifies a
worker. A [publisher stop](member-publisher-stop.md) binds one installation
to a publisher node and stream epoch. HTTP has no such node. A checkpoint
records scan progress. None of these stores the local observation.

## Proposed storage contract

1. Add `MemberHttpExecutions` keyed by `(SessionId, ExecutionId)` with a
   restrictive foreign key to the receipt, a fresh nonempty worker GUID,
   reservation time and nullable `ConfirmedAt`. Bind the row to the original
   connection, handle, organization, account, consumer, activation and
   opening version, grant, Space, server, HTTP transport, revision and
   digest. Keep this identity immutable. Add a nullable execution count
   to the receipt. Null means incomplete history. Only covered HTTP
   admissions start at zero.
2. Before processing the first frame, classify by stored session and
   grant. The connection prefix and the initial value of `Employee`
   cannot distinguish an owner from an employee. An early parse or
   configuration error can precede `PinKind`. Preserve verified owner
   traffic. For members require registration before **any** upstream
   request or output, including errors. Suppress work on ambiguity.
3. Follow [publisher reservation](../../src/Korat.Persistence/EfMetadataRepository.PublisherStop.cs).
   Lock the receipt in a short read-committed transaction, in the same
   order as [session closure](../../src/Korat.Persistence/EfMetadataRepository.SessionState.cs).
   Recheck the unsealed admission and original active binding, insert once
   and increment the count once in that transaction. A seal that wins
   excludes later registrations. Release locks and recheck
   [dispatch permission](../../src/Korat.Persistence/EfMetadataRepository.HttpDispatch.cs)
   before sending. An uncertain registration cannot authorize work.
4. Only the original worker can confirm after all local obligations settle
   and its local stop task completes successfully. A faulted or cancelled
   worker cannot confirm.
   Use its captured identity even after eviction or withdrawal. Update
   only a matching pending row. Duplicates preserve the first timestamp.
   On a [lost commit reply](https://learn.microsoft.com/ef/core/miscellaneous/connection-resiliency#transaction-commit-failure-and-the-idempotency-issue),
   reread the exact key and binding in a fresh context. Bound retries.
   Never replay input. A lost worker, failed write or timeout leaves
   unconfirmed work pending.
5. Extend [opening recovery](../../apps/Korat.Cloud/Mcp/Space/MemberOpeningRecovery.cs)
   with a separate HTTP result. After sealing, aggregate by original
   session ID in the same snapshot, independently of reservation paging.
   Require a matching terminal session, complete coverage, a positive
   count equal to all rows and every row matching and confirmed. A
   covered zero describes no registered work, never a worker exit.
   Check for conflicts before filtering by identity. A missing session
   with execution history or an admission count cannot be classified as
   a blocked open. Leave disputed or incomplete history unresolved.

## Compatibility and acceptance

Migrate first with no backfill. Keep coverage disabled until every node
capable of accepting member HTTP work enforces registration. Start counting
only new admissions then. Before allowing an older writer back, stop new
covered admissions and drain transactions that could still commit a new
count. Invalidate counts for all possibly affected sessions, including
sealed sessions reachable by late frames. Retain execution rows on rollback.
If the affected set is uncertain, invalidate all coverage. Never infer
coverage from elapsed time or a currently uniform cluster.

Test both registration and seal orders, two executions of one session,
wrong-account and replacement acknowledgements, duplicate writes, failure
before commit, lost replies, a fresh reader replaying a page, missing rows,
mixed versions and rollback on isolated PostgreSQL. Preserve owner and
colleague traffic. Keep the current no-receipt case as a legacy fixture.

[Stage 7, #21](https://github.com/korat-ai/mcp-hub/issues/21) still needs
independent evidence for the parent handle, every other attempt, delivery
between nodes and the final consumer write. A dispatch error generated by
`ForwardFrameAsync` outside the worker also belongs to that delivery path.
No local observation can recall a handed-off frame or establish that the
external service stopped. Keep `InvalidationCompletedAt` unset and retain
[recovery progress](../../apps/Korat.Cloud/Mcp/Space/MemberInvalidationRunner.cs).
