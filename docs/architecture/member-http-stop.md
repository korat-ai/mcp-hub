# Confirming a member HTTP worker stop

[Stage 7, #83](https://github.com/korat-ai/mcp-hub/issues/83) asks when the
original HTTP worker finished after access ended. A covered admission
records each worker in PostgreSQL before it can process input. A fresh
recovery reader can distinguish a complete local shutdown from an
incomplete one. The public application still disables member entry.

## What a worker owns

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

The [legacy admission test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpRestart.cs)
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

## What survives a restart

1. [The migration](../../src/Korat.Persistence/Migrations/20261215175826_AddMemberHttpExecutions.cs)
   adds a nullable `HttpExecutionCount` to the admission receipt. Only newly
   covered HTTP admissions start at zero. A null count means unknown history.
   [Execution records](../../src/Korat.Persistence/MemberHttpExecution.cs)
   are keyed by session and a fresh execution ID. Each retains the connection,
   handle, organization, employee, consumer, activation and opening version,
   grant, Space, server, HTTP transport, publication revision and digest.
   The database preserves the identity and first confirmation time.
2. [The first frame](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.Executions.cs)
   triggers classification by stored session, authority and route. An owner
   and an employee may share the same connection prefix. Verified owners and
   legacy admissions keep their previous dispatch checks. For covered sessions
   a failed registration suppresses even a parse error. A fresh permission
   check precedes processing. Sending still has its own authorization checks.
3. [The store](../../src/Korat.Persistence/EfMetadataRepository.HttpExecution.cs)
   locks the receipt at read committed, in the same order as
   [closure](../../src/Korat.Persistence/EfMetadataRepository.SessionState.cs).
   It reads the opening, checks the active binding, inserts one execution
   and advances the count in a single transaction. Reuse requires the same
   pending identity. Sealing first prevents any later registration.
   No lock spans a network request to the service.
4. After both loops, outstanding local operations and disposal have settled
   successfully, the worker can acknowledge its captured identity even after
   withdrawal. A failed drain skips confirmation. The worker makes at most
   two attempts with independent cancellation budgets. It never replays the
   input. After a [lost commit reply](https://learn.microsoft.com/ef/core/miscellaneous/connection-resiliency#transaction-commit-failure-and-the-idempotency-issue)
   the store checks the exact persisted identity in a fresh context.
   Worker task completion alone cannot establish a durable acknowledgement.
   Cancellation is cooperative. A lost worker may leave a pending record.
5. [Opening recovery](../../apps/Korat.Cloud/Mcp/Space/MemberOpeningRecovery.cs)
   checks every execution for each session in the same snapshot as the
   receipt and terminal session. It counts conflicting rows too. A missing
   session with a coverage marker or history cannot prove a blocked opening.

| Evidence on a sealed, matching HTTP session | Local observation |
| --- | --- |
| Count zero and no rows | `NoRegisteredWork` |
| Positive count equal to all rows, each matching and confirmed | `Confirmed` |
| Missing count, pending or conflicting rows, or count mismatch | `Pending` |

The [two-worker test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpReplay.cs)
holds a GET and a POST on separate in-process activations at one address.
Fresh readers see pending, pending, confirmed and confirmed again as the
two operations finish. Each pass keeps the parent job queued. The database
is real. The peers and restart are simulated in process.

## Compatibility and acceptance

[Migrate first](../operations/reviewed-services.md#http-worker-stop-records)
with no backfill. Keep coverage disabled until every node
capable of accepting member HTTP work enforces registration. Start counting
only new admissions then. Before allowing an older writer back, stop new
covered admissions and drain transactions that could still commit a new
count. Invalidate counts for all possibly affected sessions, including
sealed sessions reachable by late frames. Retain execution rows on rollback.
If the affected set is uncertain, invalidate all coverage. Never infer
coverage from elapsed time or a currently uniform cluster.

[Registration tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpReceipt.cs)
cover both lock orders, identity changes, cancellation, duplicate writes
and commit uncertainty. [Worker tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpWorker.cs)
exercise failed registration and acknowledgement through the worker loop.
[Migration tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpMigration.cs)
exercise old-schema records and guarded rollback using the current binary.
Concurrent deployment of different binaries still needs a separate rehearsal.

[Stage 7, #21](https://github.com/korat-ai/mcp-hub/issues/21) still needs
independent evidence for the parent handle, every other attempt, [delivery
between nodes and the final consumer write](https://github.com/korat-ai/mcp-hub/issues/85). A dispatch error generated by
`ForwardFrameAsync` outside the worker also belongs to that delivery path.
No local observation can recall a handed-off frame or establish that the
external service stopped. Keep `InvalidationCompletedAt` unset and retain
[recovery progress](../../apps/Korat.Cloud/Mcp/Space/MemberInvalidationRunner.cs).
