# Releasing one employee reply on the source host

[Local acceptance](https://github.com/korat-ai/mcp-hub/issues/351)
follows the [source admission](member-action-start.md). Anna's application
asks for a release guide. The source answers once. If Marina removes
that action while the response waits for the local receiver, Anna's old
selection loses the result. Restoring the same action allows a fresh
read. An invocation admitted first can finish after the change.

The [employee entry](employee-action-entry.md) remains closed to restricted
calls. Only the isolated fixture installs the typed receiver. A local
callback return proves neither an HTTP response nor receipt on a device.

## What moves through the queues

1. [MemberActionOffer](../../apps/Korat.Cloud/Gateways/MemberActionOffer.cs)
   retains the confirmed source reservation on the worker. Consume that
   permit once. Check the complete JSON-RPC response against the original
   numeric backend request. Freeze a single normalized UTF-8 line including
   the trailing LF. Success and error data follow the same route. The
   [reply](../../apps/Korat.Cloud/Gateways/MemberActionReply.cs) binds the
   server dispatch to those exact bytes. Its digest covers the request,
   attempt, application binding, choice, worker and response. The digest
   alone confers no authority. Store no payloads in release history.
2. The [worker](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.cs) waits
   behind other pushes on this consumer. A missing or stale result can
   produce only a new refusal for the original typed request. The
   [local router](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.ActionReply.cs)
   checks the receiver ID, connection, handle and backend binding.
   An incompatible local writer or a different receiver ends the attempt.
   Only the absence of a local registration permits a separate
   [typed transfer](member-action-transfer.md) of a confirmed source result.
3. Take the recipient's writer semaphore. Finish employee and receiver
   checks. Reconstruct the action at this point, including after the
   receiver's own asynchronous admission. A service-level permission
   or a previous read of the policy cannot replace this decision.
4. Under the local worker witness and registration gates recheck worker,
   deadline, cancellation and binding. Charge the local tracker only for
   an admitted frame. Start a single callback and release the synchronous
   gates before waiting for its task. The per-connection writer remains
   serialized until the callback settles. Send any limit notifications
   after releasing that semaphore. Track cleanup for this registration
   even if the consumer has stopped waiting.

The worker records the attempt ID at the first dequeue on the original
execution, including refusals and work stopped before any bytes were sent.
A repeat on that FIFO cannot choose a new route. Charge response bytes
only when a callback or publication begins. Keep all IDs until the
execution retires. A minimal response line exceeds 32 bytes. Use the
session byte ceiling divided by 32 as a separate maximum ID count,
including uncharged attempts. At capacity reject new attempts before
starting any work and retain previous IDs. This permits up to
8,192,000 entries per execution. Memory usage depends on the set layout.
Measure actual costs and set per-organization limits before activation.
The persistent start and output records remain independent of the
in-memory duplicate check.

## Ordering and interruption

The [coordinator](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActionOutput.cs)
uses the same [row lock order](member-action-start.md) as source admission,
under [read committed isolation](https://www.postgresql.org/docs/16/transaction-iso.html).
Reconstruct the original binding, receiver, receipt, session, execution,
observation, definition and current choice after pinning them. Require
the exact ticket and confirmed source start. Commit one pending output
for this attempt before returning to the sender. Recheck current service
and action evidence after commit. No database transaction spans callback I/O.

| Stored evidence | Effect on an edit | Effect on removal |
|---|---|---|
| Pending invocation | Conflicting change reports busy | Wait |
| Proven skip before invocation | May proceed | This output is settled |
| Synchronous invocation threw | May proceed | Wait for evidence |
| Invoked, including faulted or cancelled task | May proceed | Wait for return |
| Observed return, including explicit decline | May proceed | This output is settled |

The [transition guard](../../src/Korat.Persistence/Migrations/20261226103000_AddMemberActionOutputs.cs)
requires a started attempt, the original grant pair and a unique release
reservation. A [lost commit acknowledgement](https://learn.microsoft.com/en-us/ef/core/miscellaneous/connection-resiliency)
cannot authorize a write. A sender that never invoked the recipient may
settle only its own skip. A lost acknowledgement of recorded progress permits
one repeat of the identical conditional update. Never issue a second source
call, send a replacement after ambiguous invocation, or infer a return
from elapsed time. A receiver can drain while the record of a real return
is missing. Removal still waits. Losing the process while pending can
leave an edit blocked indefinitely.

## Verification and next boundaries

The [local scenarios](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionOutput.cs)
use separate providers and PostgreSQL connections. They pause in receiver
admission, after the reservation commit and inside an invoked callback.
[Ordering](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionOutputOrdering.cs),
[completion](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionOutputCompletion.cs),
[another employee](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionOutput.Colleague.cs)
and [schema](../../tests/Korat.Persistence.Tests/MemberActionOutputMigrationTests.cs)
checks distinguish source attempts, offered results, fresh refusals,
observed returns and outstanding history.

- [Transfer](member-action-transfer.md) makes separate decisions at
  publication and the remote receiver. The local callback and publication
  share a single initial route per attempt.
- [Space aggregation](https://github.com/korat-ai/mcp-hub/issues/353) must
  accept only the exact typed response into the pending operation. Caller
  cancellation after the [Orleans call](https://learn.microsoft.com/en-us/dotnet/orleans/grains/cancellation-tokens)
  returns needs a separate channel. The current worker observes its own
  lifetime and the request deadline.
- [Final HTTP admission](https://github.com/korat-ai/mcp-hub/issues/354)
  must order the transformed bytes and response history in both telemetry
  modes. Pins or successes at earlier boundaries cannot authorize it.
- [Recovery and capacity](https://github.com/korat-ai/mcp-hub/issues/349)
  require separate evidence before activation. History grows per attempt.
  Older hosts can miss pending outputs. Keep restricted paths closed
  throughout upgrades. Rehearse mixed versions, drain all writers before
  rollback and preserve existing history. Reverting this migration is
  permitted only with an empty output table. With history, keep the
  schema and fix forward.
