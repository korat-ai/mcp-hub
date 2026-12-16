# Confirming a member publisher stop

[Stage 7 of #21](https://github.com/korat-ai/mcp-hub/issues/21#issuecomment-7735806287)
asks whether the original .NET publisher has stopped work for **one**
[local session](member-opening.md#check-access-at-a-local-publisher).
Withdrawal denies new work independently. A publisher receipt covers local
input, output and the direct child. The Hub relies on the authenticated
publisher to report those observations honestly. A receipt cannot complete
withdrawal on its own.

## Identify the receiver before releasing input

The [gateway](../../apps/Korat.Cloud/Gateways/MemberPublisherStream.cs)
claims a session on an authenticated publisher stream. The first offer ID
identifies the lease for the lifetime of that installation. Subsequent inputs
have their own offer IDs. Neither they nor renewals change the lease ID.
The Space consumer's connection and the publisher stream epoch identify
different ends of the route.

Before allowing the first input, [reserve one stop record](../../src/Korat.Domain/IMemberPublisherStopStore.cs)
in PostgreSQL for the session, first offer and publisher stream epoch.
The [table](../../src/Korat.Persistence/MemberPublisherStop.cs) uses
`SessionId` as its primary key. A null `ConfirmedAt` means pending.
Bind it to the original Space, publisher and [opening evidence](../../src/Korat.Persistence/MemberOpenIntents.cs),
including the activation, grant and handle. Keep the opening version through
withdrawal. A new approval for the same consumer and server cannot inherit
the old obligation.

The [writer](../../apps/Korat.Cloud/Gateways/PublisherWriter.cs) can repeat
an authority read after contention. An identical reservation must survive
this retry. Never replace an expectation with another generation or use it
as permission to launch. Recheck authority and the deadline before sending.
A failed or uncertain commit cannot authorize input. Losing the decision
after commit can leave an expectation even if no process started.

## Separate close from confirmation

The [wire contract](../../protocol/node-gateway.proto) retains
`CloseSession` with reason `member-closed`. This best-effort notice lets the
gateway retire the route promptly. It can arrive while launch is blocked.
The gateway must also accept a valid receipt before the close notice or
when that notice is lost.
Only an allowed first `MemberDispatchDecision` can set
`request_stop_receipt` (field 5). The response is a separate
`MemberPublisherStopped` (field 21 of `NodeToGatewayMessage`)
carrying `session_id` and `lease_id`. It contains no process details or
employee identity.

Both [foreground](../../apps/Korat.Cli/Commands/UpCommand.cs) and
[service](../../apps/Korat.Cli/Commands/ServiceCommand.cs) dispatch use
a separate [bridge](../../apps/Korat.Cli/Mcp/SessionBridge.cs) for each
connection. Seal the session before cancelling work. Duplicate closes
share one teardown. Start disposal off the receive loop so an unrelated
member or owner can continue. A stalled physical writer can still delay
other messages on that stream.

| Outstanding work | Required local observation |
| --- | --- |
| Start | No launch can still run. A launch reserved before close must settle. Dispose a late child without sending it input. An ambiguous launch failure leaves the outcome unknown. |
| Input | The dispatch worker and the actual stdin write and flush have settled. Cancelling a wait can release the worker while the write continues. |
| Output | The member pump has ended and an already submitted [gateway write](../../apps/Korat.Cli/Gateway/NodeGatewayConnection.cs) has settled. A timeout cannot count as completion. |
| Process | Launch was prevented or the [process wrapper](../../apps/Korat.Cli/Mcp/McpServerProcess.cs) observed exit on the original handle. [Tree termination](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.process.kill?view=net-10.0) gives no proof about surviving descendants. |

An expired lease triggers cleanup. Its five-second window cannot establish
when an earlier write ended. Once the process outcome is known, the
[bridge](../../apps/Korat.Cli/Mcp/SessionBridge.MemberDispatch.cs) allows
a separate five seconds to join the workers, observe the last write in each
direction and send the receipt. A failed write can have ended even when its
delivery is unknown. An unresolved write, timeout or disconnect prevents
a new send. A receipt already submitted can still be in flight. Only its
database record counts for recovery. A new bridge cannot replay the result.

## Record the result once

Use the authenticated publisher, Space and epoch of the
[receiving stream](../../apps/Korat.Cloud/Gateways/NodeGatewayService.cs)
to match the stored session and lease. The live route and in-memory lease
may already be gone. Set `ConfirmedAt` on the first match. A duplicate
preserves that timestamp. Missing or conflicting history, an agent
stream or a replacement registration cannot supply that evidence. Recording
a stop grants no authority and never closes a sibling session.

The gateway coalesces concurrent duplicates for the same session and lease.
It accepts a burst of up to 256 distinct outstanding receipts per stream,
with four concurrent database writers and a five-second cancellation
budget including queue time. A full queue, a timeout or a lost connection
can leave work pending. Storage runs independently of normal replies and
renewals. Already accepted receipts retain the original registration.

After restart the [worker](../../apps/Korat.Cloud/Mcp/Space/MemberOpeningRecovery.cs)
rechecks the stored identity against the original grant, activation,
publisher, handle and session on the same snapshot. Only matching records
contribute to [observations on saved pages](../operations/telemetry.md#member-session-recovery).
A missing session with a publisher record remains unresolved.

| Gateway | Publisher | Stop evidence |
| --- | --- | --- |
| Earlier | Earlier or updated | No request. Existing close behavior continues. |
| Updated | Earlier member-capable build | No receipt. The expectation remains pending. |
| Updated | Updated | Only a matching, committed receipt confirms the local stop. |

Publishers without `member-dispatch-v2` remain ineligible for this path.
Owner traffic keeps its existing protocol. Apply the [additive migration](../../src/Korat.Persistence/Migrations/20261215130702_AddMemberPublisherStops.cs)
before using the new store. Retain the table on application rollback.

If a database commit reply is lost, check the original record again.
Never resend input or substitute the current publisher. Missing history
for a legacy session leaves its shutdown unresolved.

## Verification boundary

Check both directions against the earlier schema. A reader which lacks
field 5 must still see the same decision and bytes. A reader which lacks
field 21 must never decode it as a close or frame. Schema compatibility
alone cannot verify a deployed binary.

The [child test](../../tests/Korat.Cli.Tests/MemberPublisherDispatchTests.Child.cs)
checks the inert child's OS exit at the instant the publisher reports it.
In [controlled races](../../tests/Korat.Cli.Tests/MemberPublisherDispatchTests.Shutdown.cs)
hold start, input, output and disposal separately across cancellation,
expiry and shutdown. Verify the early close can arrive while confirmation
is withheld. Exercise duplicate closes, a second member, an owner and a
replacement stream with the same identifiers. Check persistence after route
removal, withdrawal and duplicate receipt delivery using the original
expectation.

The [stream tests](../../tests/Korat.Cloud.ContractTests/MemberPublisherContractTests.Stop.cs)
exercise the first write and either order of the two messages.
[PostgreSQL tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServicePublisherStop.cs)
cover reapproval, stream replacement and a new worker reading each result.

The [recovery worker](../../apps/Korat.Cloud/Mcp/Space/MemberInvalidationRunner.cs)
keeps retrying. A local stop cannot recall bytes already handed off, prove
the [gateway inbox](../../apps/Korat.Cloud/Gateways/MemberPublisherInbox.cs)
and final consumer writer have drained, or establish HTTP shutdown. Complete
recovery still requires evidence for every original receiver and attempt.
The [full decision](member-invalidation-completion.md) leaves an admitted
local session pending when the installation record is absent.
