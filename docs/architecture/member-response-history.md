# Employee response history

An employee opens a connection and reads an approved instruction. The
owner removes the assignment while a response is in flight. The Hub has
to distinguish a rejected response, a server write that returned and a
write whose outcome it lost. This is one part of [delivery](member-delivery.md)
and [employee offboarding](https://github.com/korat-ai/mcp-hub/issues/85).

## Order of operations

1. [Opening](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Opening.cs)
   starts a counter at zero and inserts the original handle in the same
   transaction. A deferred foreign key requires the handle at commit.
   A handle already present when coverage is requested cannot acquire an
   empty history. A handle can produce an initialization response even
   when the employee has opened no connection to an upstream server.
2. After the result is ready, [admission](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Response.cs)
   checks the current assignment, original request and covered handle.
   It inserts one row for the attempt. The database advances the count
   with the insert and verifies the opening's identity and time.
   Concurrent replies can cause serialization failures. Only a known
   rollback can start a new transaction with the same attempt ID.
   An uncertain commit gives the dispatcher no permission to send.
3. The [dispatcher](../../apps/Korat.Cloud/Web/Mcp/Space/SpaceMcpDispatcher.cs)
   performs one buffered write after commit, with no transaction held.
   When the server write returns normally it invokes the callback for
   that single attempt. The original approval can already have ended.
   A fresh context conditionally records the first confirmation. After
   a transient database failure the [confirmation helper](../../apps/Korat.Cloud/Mcp/Space/MemberReceiptConfirmation.cs)
   waits 50–150 ms and tries that update once more in another context.
   Both attempts share the original three-second deadline, write identity
   and observation time. Cancellation, a permanent error or an update
   matching zero rows stops the callback. A late or repeated callback cannot
   change the recorded time or confirm another attempt.
4. [Recovery](../../apps/Korat.Cloud/Mcp/Space/MemberOpeningRecovery.cs)
   reads history in the same repeatable-read snapshot as the verified
   handles. It considers all attempts on each handle before checking
   identity and counts. A handle that spans two pages is checked on
   both. Each page observes it once, independent of backend count.

| State | Evidence for one handle in this snapshot |
| --- | --- |
| Unknown | No trustworthy coverage or the count differs from stored attempts. |
| NoWrites | Coverage began at opening and there have been zero attempts. |
| Pending | At least one attempt lacks an exact, timely confirmation. |
| AllReturned | Every recorded attempt has a matching first confirmation. |

## Failure boundaries

| Event | What the Hub can conclude |
| --- | --- |
| Owner withdraws before admission | No new attempt. Withhold the header and body. |
| Withdrawal follows admission | The authorized write may still finish. A later request needs a fresh decision. |
| Lost admission reply or cancellation after commit | The original attempt remains pending, even if output never started. |
| Partial write with an exception or stop before confirmation | The outcome is unknown. Never retry the body. |
| The database reports a transient error before recording the return | Retry the original conditional update once. The application sends no second response. |
| The database commits confirmation but its reply is lost | A repeat update matches zero rows. Recovery reads the committed timestamp. |
| Neither attempt records confirmation | The response remains pending. The recovery worker cannot infer a return from elapsed time. |

The record covers return from the application HTTP write. A client can
disconnect without the application observing an exception. It does not
prove client receipt, transport shutdown, continued session ownership or
the absence of other work. An old or uncertain receipt cannot close the
overall activation. The worker retains its retry schedule. There is no
timer that converts uncertainty to success.

## Operations

After the worker saves a recovery page, the existing .NET meter emits
`korat.member.recovery.response.handles`. Its only tag is `korat.outcome`
with values `pending`, `returned`, `no_writes` and `unknown`. It counts
observations of handles on saved pages. A handle can reappear on the next
page, on a later pass or after a restart. The counter cannot provide a
unique employee count, backlog size or confirmation of client delivery.
The [meter test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RecoveryResponseMeasurements.cs)
checks all four outcomes and a worker that loses its checkpoint.

Keep public entry closed during rollout. The two new tables are additive.
An independently enabled recovery worker can still encounter the preceding
schema before the migration. When both response tables are absent and the
last applied migration is AddMemberHttpExecutions, it records unknown
history and continues the existing cleanup. Missing tables on a database
that claims the new migration still cause the recovery pass to fail.
New employee openings and admission require the migration. Single-host
startup can apply migrations even when employee entry is off.
There is no backfill. Mixing an old writer with a new covered handle would
leave gaps. Drain old writers and coordinate the transition before enabling
new ones. Downgrade to the preceding schema is refused if either table has
any rows, even a zero counter. A separate rehearsal and an updated host
compatibility check are required before deploying this schema. The
[receiver migration](member-receiver-stop.md#rollout-and-recovery) also
enforces serializable creation of coverage records. Both downgrade guards
require a READ COMMITTED transaction so a prior snapshot cannot hide a
concurrent write.

The history stores binding identifiers and timestamps. It stores no request
credentials, input, error text or response body. The counter is local to
one handle. Long-lived connections accumulate an attempt per buffered reply.
The recovery query counts the rows for each handle on a bounded page. Its
cost still grows with that handle's history. Keep the original rows for the
[completion decision](member-invalidation-completion.md). Capacity testing
and a retention policy for large histories remain open.

## Reproduction

The registered handler tests use synthetic accounts, in-process web hosts
and a disposable PostgreSQL database. [Response recovery](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ResponseRecovery.cs)
holds two admissions on a single handle and re-creates the worker between
passes. The two late confirmations in that test are controlled callbacks.
[Write tests](../../tests/Korat.Auth.Tests/SpaceMcp/SpaceMcpTelemetryTests.cs)
hold the real dispatcher at a test stream. [Acknowledgement tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ResponseAcknowledgement.cs)
interrupt EF callbacks before and after a database write. The tests leave
the database process running. [Migration tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceResponseMigration.cs)
exercise upgrade, old openings and guarded downgrade on temporary databases.
The [cross-host tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.CrossHostResponse.cs)
hold a response on one TestServer while another withdraws access. They use
the registered HTTP route and a synthetic backend. They observe the HTTP
obligation separately from the routing subscription.

[Confirmation tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ResponseConfirmationRetry.cs)
interrupt the database command before execution and after a committed
update. A second response on the same handle must keep its own outcome.
[Combined recovery tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.InvalidationCompletionCombined.cs)
hold back a response, a transfer or an HTTP worker confirmation on the
same opening. They check stored observations and one completion event.
These tests exercise the application methods directly on a temporary
database. They do not send a tool request between machines.
