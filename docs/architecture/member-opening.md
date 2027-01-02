# Recovering interrupted member opens

This extends [selective invalidation](member-connection.md#selective-invalidation)
in isolated tests. Member connections and recovery remain disabled in the
deployed host.

[Admission](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Opening.cs)
commits a handle and its [consumer registration](member-consumer-index.md)
together, then commits a separate session ID before each
possible backend wake or open. Withdrawal rotates the activation version.
The handle retains the opening version and equality stamp. An interrupted
caller can leave either reservation behind without sending anything.
The same opening transaction reserves the [original Space receiver](member-receiver-stop.md).
Recovery can prevent a late start on a plan after verified withdrawal.
Once started, only that registration can confirm its local cleanup.

## Order a reservation against withdrawal

In each fresh serializable transaction, lock the registration, Space and
owners, member path and authorization in exchange order. Reread the live
binding, deadlines and exact consumer and compare the approval stamp.
A backend also requires a matching parent, synthetic connection, service
definition and publisher. Check deadlines on both sides of commit.
Release database locks before contacting a grain or waiting on a peer.

- When withdrawal commits first, the original approval cannot reserve
  another handle or backend. When the reservation commits first, the
  withdrawal queue can find that attempt even if the process stops.
- Retry only a confirmed serialization rollback or deadlock, with the
  same keys. A duplicate, cancellation or [unknown commit outcome](https://learn.microsoft.com/ef/core/miscellaneous/connection-resiliency#transaction-commit-failure-and-the-idempotency-issue)
  stops dispatch. Retain any committed row for reconciliation.
- Check authority and the exact registration after the handle acknowledgement
  and again around wake and open. Account for
  [interleaved grain turns](https://learn.microsoft.com/dotnet/orleans/grains/request-scheduling#reentrancy)
  after each wait. Withdrawal can still race the last check before send.
  A receiver must reject such a late open even when it arrives after close.

[Ordering tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceOpeningOrder.cs)
hold each write in turn and observe the other waiting in PostgreSQL.
[Admission tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceOpening.cs)
observe committed rows from another connection, including a lost reply
and withdrawal while the caller waits for confirmation. The
[local publisher case](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceOpeningPublisher.cs)
uses a synthetic wake and open. Recovery checks the publisher named at
review even if the current profile now points to another machine.

## Read one page

Call [MemberOpeningRecovery.ReadAsync](../../apps/Korat.Cloud/Mcp/Space/MemberOpeningRecovery.cs)
with the organization, activation and grant IDs. Each page checks the original
request and either the revoked pair or the [closed recipient assignment](member-connection.md#selective-invalidation)
in one database snapshot. The latter can still have its original grant
before a replacement retires it. The reader reconstructs
the pin from the historical approval and opening version and checks its stamp.
It needs no live directory, OAuth registration, consumer registry or session
row. An approval for the same client and service gets its own activation.

- A null page means the target or evidence could not be verified. Keep the
  work pending. A valid empty first page means no reservations were found.
- Start with a null cursor. Read up to 64 rows in PostgreSQL order by handle
  and session ID. A childless handle contributes one row with a null backend.
  One handle can span pages. Pass `Next` back only for the same target and
  only after processing the entire page. The cursor is opaque and stays
  in the caller process. On process loss restart at the first page.
- A null `Next` ends the scan. No scan proves delivery, absence of in-flight
  work, or remote shutdown. Never replay a registration, wake or open.

[Recovery tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceOpeningRecovery.cs)
cover lost registry state, empty sessions, page boundaries and reapproval.
The read-only API leaves the queue and `InvalidationCompletedAt` untouched.

## Resume after a restart

The [isolated worker](../../apps/Korat.Cloud/Mcp/Space/MemberSessionInvalidation.cs)
still scans persisted sessions first, including legacy sessions without
reservations. If the affected activation has recorded opens, a separate
turn reads at most the configured page size. A position with no
`BackendThrough` and a non-null `BackendAfter` is reserved for this phase.
The empty string starts the scan. The next position is the 32-character
historical handle followed by the 32-character session ID when present.
Session positions always have a non-null upper bound. The database stores
the seek key only for scheduling. Never expose it in logs or accept one
from a client.

1. In one repeatable-read snapshot, verify the original withdrawal,
   publication and opening evidence as above. Skip an inconsistent entry
   and report it as unknown so other entries can progress. A failed
   target check leaves the entire page unresolved.
2. Insert a sealed receipt for each verified child without a session.
   The insert never replaces an existing receipt. If admission already
   committed, the ordinary session path must still contact the receiver.
   A conflicting commit can force the transaction to roll back. Retry
   from a fresh session scan on a later pass.
3. Commit before contacting a peer. Ask each original handle on the page
   to close only if its full pin still matches. Include childless handles
   even if the registry is empty. A timeout can leave a partial checkpoint.
   Losing it entirely may repeat both the insert and conditional close.
   Retain the original work until a later pass can account for every peer.

The [restart tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceRestart.cs)
use PostgreSQL, new workers and simulated peers. They cover a lost
checkpoint after the insert, an admitted neighbor, late arrival, a new
approval, an independent owner, a bad stamp and a blocked peer. Neither
a sealed receipt nor a matching handle proves remote shutdown. An opt-in
[completion check](member-invalidation-completion.md) revisits the
whole approval after the cleanup pass.

### Evidence for an individual attempt

The count of sealed receipts cannot tell an interrupted open from a
previously admitted session. After the conditional insert, read the
receipt and session for each verified reservation in the same
[repeatable-read transaction](https://www.postgresql.org/docs/16/transaction-iso.html#XACT-REPEATABLE-READ).
Join by session ID before comparing the historical address. Filtering a
conflict out of that join could make an existing session look absent.

- **Blocked.** The receipt is sealed and no session, publisher installation,
  HTTP coverage marker or execution history exists. An open arriving
  later cannot acquire that ID. This says nothing about a parent handle or
  a wake-up already sent to a publisher.
- **Requires transport confirmation.** The original session was admitted.
  Its address, lifecycle and receipt agree. A closed or failed session can
  have a sealed receipt and still have output in flight.
- **Unknown.** History is absent, conflicting or incomplete. Keep it pending.
  A read-only scan cannot create missing evidence. A transaction failure
  must not yield evidence for any item on that page.

Both unresolved outcomes count towards uncertainty. A sealed receipt
counter is descriptive only. Each handle, including one without children,
still requires its own conditional close. If every child on a page is
inconsistent, independently verify the parent before requesting its close.
A disputed child's ID advances the seek position only. It cannot trigger a
receipt or a backend close. An invalid parent receives no close request.
A lost checkpoint can be replayed by session ID without allowing a
replacement to stand in for the original receiver.

The independent session scan uses the original grant and its bounded
session ID range so it also sees legacy rows without opening reservations.
Check consumer, Space and server before attempting termination. When a
reservation exists, verify its historical binding and receipt as well.
A mismatch remains unresolved and must never select a different target.
Unrelated grants stay outside this scan.

The [per-attempt tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceOpeningEvidence.cs)
cover mixed evidence and replay. These outcomes do not record a remote
acknowledgement or remove a queue entry.

## Decide at the metadata receiver

The sender may lose its last check while an RPC is in flight. The
[session grain](../../src/Korat.Grains/SessionGrain.cs) still accepts the
same identifiers. It keeps the proposed route private while the
[store](../../src/Korat.Persistence/EfMetadataRepository.SessionState.cs)
makes a decision. Both the reserved session ID and the grant identify
employee work. Either match requires employee authority. The owner and
ordinary node paths retain their admission checks and do not create
employee receipts.

1. In a fresh serializable transaction, [match the attempt](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.SessionWrite.cs)
   to the original consumer, connection, client node, Space, server,
   transport and execution target. Repeat the live approval and deadline
   checks using the reservation lock order. Reject a missing policy or
   mismatched evidence, including a replacement grant.
2. Insert one local receipt keyed by reserved session ID and one active
   metadata row in the same transaction. A conflict, known rollback or
   uncertain result cannot authorize another open. Check the deadline
   before and after commit. Reread the unsealed row and current permission
   together in a fresh snapshot before publishing the route. A withdrawal
   that wins prevents creation. One that follows the write can still
   prevent the response.
3. Close by reserved session ID even when the caller never received an
   open reply. Insert a sealed receipt or seal the existing one. A close
   that wins creates no session. If it waits for an open to commit, the
   next query sees the newly committed row under PostgreSQL
   [Read Committed](https://www.postgresql.org/docs/16/transaction-iso.html#XACT-READ-COMMITTED).
   Lock and match that row against the original attempt before recording
   the terminal state. A repeat cannot replace the first employee close
   reason or end time.
4. For an active employee route, `GetAsync` checks the stored identity,
   receipt and live permission again. A negative result gives the existing
   route sweep an unusable address and failed status. A database or network
   error can still delay eviction. A sweep is not an admission decision.
   A late byte flush increments only counters on the same session. It
   cannot create a session or change its status.

### What remains open

A receipt records a local decision only. The runner checks each attempt
but still needs durable closure evidence from every admitted receiver. A process
can stop after commit before the caller sends close. A request can already be
in flight to an HTTP endpoint or local publisher. Both handoffs are described
below. A sealed row, an empty registry, a transport cancellation
and a lost response are all insufficient to set `InvalidationCompletedAt`.
Test peer shutdown or enforced expiry across real failover before enabling
this path. Keep the existing owner path independent.

[Admission tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceSessionAdmission.cs)
exercise the admission handler and real session methods with synthetic
grain lookup. [Ordering tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceSessionOrder.cs)
and [close races](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceSessionBoundaries.cs)
hold actual database writes. [Lifecycle tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceSessionLifecycle.cs)
exercise the route sweep, cold activation, owner retries and a local
publisher identity. These do not run an Orleans cluster or contact a publisher.

## Check access when the HTTP proxy sends a request

The [proxy](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.cs) processes a
queue for each session outside the Orleans turn. Access can expire while a
frame waits behind another request or for an egress slot. The worker rejects
frames from a different connection. The [HTTP client](../../apps/Korat.Cloud/Mcp/Http/HttpMcpClient.cs)
checks permission for each operation immediately before `HttpClient.SendAsync`.

1. The proxy captures the Space, server, definition digest and HTTP mode of
   the destination it will use. The incoming JSON-RPC payload supplies no
   identity or grant. A current approval for a different URL cannot authorize
   a cached destination.
2. For every consumer, [the repository](../../src/Korat.Persistence/EfMetadataRepository.HttpDispatch.cs)
   matches the stored active session and connection to an active grant for the
   same consumer, Space, server and captured definition. It also checks the
   current published server definition. The old destination and grant can
   still match each other after the server changes. Owner and ordinary node
   sessions use this path independently of employee authorization.
   A reserved session ID **or** a grant with an employee activation requires
   the employee path. That path requires **both** forms of evidence, so an old
   employee session missing a reservation fails closed.
3. For employees, reuse the [session policy](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.SessionWrite.cs)
   in the same repeatable-read PostgreSQL snapshot. Validate the synthetic
   connection, original grant, activation version and stamp, execution binding,
   publisher and reviewed definition against current membership, publication,
   authorization and deadlines. Only reviewed anonymous HTTP is eligible.
4. After that snapshot, a fresh statement confirms the active session,
   unsealed receiver receipt, original grant and activation, and the server's
   publication revision. This catches a concurrent close, withdrawal or
   destination change reflected by those rows. A later approval cannot revive
   the original connection. No database lock spans network I/O.
5. Check cancellation on both sides of the lookup and the returned deadline
   at the send site. Missing evidence, uncertainty and errors deny dispatch.
   Discard the result after the operation.

The check covers every POST, including pass-through and fallback initialization,
the initialized notification and later calls. It also covers each notification
GET, reconnect and retry. The proxy checks separately before initiating or
joining a shared OAuth refresh. A prior successful send cannot authorize a retry.
If the one-way initialized notification cannot pass admission or its check
times out, the worker takes the terminal notification close path. A denied GET
or refresh also takes that path without another request. This lets the peer
observe a broken subscription and reconnect after a temporary policy outage.
A server that simply responds 405 to GET still supports POST-only operation.

### When only the notification stream fails

A failed stream, for example a 404 or an immediate end, does not close the
session, because its requests may still work. This applies to owners too.

- **Pauses.** The proxy tries again after 1, 2, 4 seconds and so on, five minutes
  at most. A stream that stayed open for 30 seconds starts the pauses over. The
  wait for the server's answer does not count as an open stream. A session that
  finds all 32 places taken waits in the same way. Nothing is open in a pause, so
  it holds no place and needs no renewal. Each try is a new GET with its own checks.
- **Ping.** From the third failure in a row on, each failure is followed by an MCP
  `ping` in the same session, with the same dispatch check as any POST. Only a
  well-formed answer to that very ping keeps the session. An error is such an
  answer too, because a server need not know `ping`. Anything else closes it after
  four seconds, so that apps do not reconnect in a tight loop.
- **Session ended by the server.** A 404 to a POST that carries `Mcp-Session-Id`
  means this in MCP, also when the POST is the hub's own `ping`. The worker
  stops the notification loop before handing off its last reply. A slow
  application cannot keep the GET retries running during that handoff.
  A terminal ping also stops admission before waiting for an accepted write.
  The next request in the same queue cannot start while the session closes.
  Ordinary requests get an error, restricted actions keep their typed refusal,
  and notifications get no reply. The session closes with the reason
  `upstream_session_ended`. A 404 to a GET is only a missing stream.
- **Missed changes.** MCP has no message for "no updates for now". When a stream
  opens after three or more failures, the app gets `list_changed` for every list
  whose changes the server announces, and reads it again. The restored
  stream uses the same delivery path as an incoming notification. A tool
  list change invalidates earlier selections for the grant before the write,
  including when the application cannot receive the update.

The [withdrawn action test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EndedAction.cs)
holds the response to one accepted tool call until the caller cancels it.
The simulated server then returns 404. The worker closes that session
without another request, without sending the action again and without
delivering a reply for the cancelled call.

The [linked cancellation test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EndedNotification.cs)
adds an observer to the active notification lifetime. It asks the original
worker to retire after the server ended the session but before cancellation
reaches the observer. The notification side must leave closure to the
worker that still owes the caller a reply. This exercises the retirement
decision directly. It does not drive a real renewal timer through that gap.

### Quiet HTTP sessions and pending responses

An employee can have a service subscription even when the agent sends no
requests. The [subscription monitor](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.Notifications.cs)
belongs to one consumer of the service. The stored dispatch decision identifies
an employee. Owners can have the same connection prefix. The worker pins the
kind of session on its first authorized request.

1. Before each GET, reserve five seconds against the current permission deadline.
   Measure elapsed time from the **start** of the check using both monotonic
   and UTC time. Refuse a backwards step or an expired window. Each actual
   GET still needs a fresh ordinary check.
2. Start one renewal at a time, normally halfway through the window. The
   previous deadline bounds the next check, including a stuck database read.
   Renew independently of the request queue, SSE reader and output writer.
   A timely 405 stops the monitor while subsequent POSTs still require
   authorization. Check elapsed time again at cleanup. A late 405 or final
   EOF cannot erase an expired window even if a timer has yet to run.
3. Check each employee response or notification again after acquiring the
   local writer or just before backplane publication. Propagate cancellation
   into routing and verify the original worker, connection and destination.
   For an employee, an ordinary HTTP reply and the last reply after a 404
   wait for their turn on the original connection while the session is alive.
   A sibling's write does not consume the five seconds for the fresh permission
   check. After the wait, check the original registration before authorization
   and again before admission. A replacement cannot receive the queued reply.
   Stopping the waiting employee session does not cancel the sibling's admitted
   write. The existing limit for employee notifications (GET or POST) and
   publisher output applies to acquiring the local connection's writer. It
   does not bound earlier waits in the session's own output queue.
   A temporary delivery failure alone leaves the subscription in place.
4. On loss of authority, stop admission and signal both lifetimes before
   waiting for persistence or the terminal notice. Keep the closed inbox
   during the bounded persistence attempt. A late check cannot restart that
   reader. The reader holds its slot until its read unwinds and the response
   is disposed. A stalled reader remains unconfirmed.

A POST that ends the session marks its own reply. Only that reply can
outlive the cancelled GET's window. The worker still checks the original
session and connection, cancellation and a fresh permission with its own
deadline. An expired check or a withdrawn grant withholds the reply. A
restricted action can return only its original typed refusal here. The
worker never retries the action.

The reader owns changes from both the GET and its own ping POST. Cancelling
the reader withdraws those changes while they wait for a writer or a
permission check. Changes inside an application's POST, including a ping
sent by that application, belong to the request. Both kinds of change
keep the notification wait limit. The reader cannot cancel a frame already
accepted by the local writer on the agent's shared connection.

The worker records the end before signalling cancellation. A timer may
fire while cancellation callbacks are still running. It cannot renew a
closed stream, even if the renewal started earlier and returns a positive
decision. A late ping failure cannot prevent the original worker from
confirming its stop once all outstanding work finishes.

The [drain tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpFinalReply.cs)
hold the read open or finish it late, and compare an expired output check,
withdrawal and a still-live stream. Separate cases cover a
[pending notification](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpPendingNotice.cs)
and the [owner's original session](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpOwnerEnd.cs).
The [last write tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpEndOutput.cs)
hold an accepted write, queue another request, and check both local and
remote delivery. The [reader tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpNotifications.cs)
delay cancellation and the renewal decision independently.

At steady state each subscribed employee costs approximately 0.4 extra
policy reads per second plus a read per output. The 32 stream slots per
activation also include owners. Measure database and writer contention
before expanding that limit or enabling employee traffic.

### Evidence and limits

[Queue tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpQueue.cs)
hold a synthetic HTTP request during initialization or a call, queue the next
one and withdraw access. They count outbound operations, verify the owner can
continue and exercise a new approval alongside the denied original session.
[PostgreSQL tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpDispatch.cs)
change the destination or withdraw during a successful policy read.
[Client tests](../../tests/Korat.Auth.Tests/HttpDispatchTests.cs) cover retries,
expiring permission, cancellation and failed checks with a recording handler.
[Notification tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpNotifications.cs)
inject failures while completing the handshake, opening a stream and reconnecting.
They require a close notice, a sealed session and uninterrupted owner requests.
[Quiet stream tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpIdle.cs)
hold a read or output in flight during withdrawal and exercise a failed or
stalled renewal. A deliberately slow reader observes cancellation but holds
its slot past the close notice. The test observes stream and response
disposal, reader completion and slot recovery separately. Other cases read
the synthetic runbook from the owner's original session and a newly approved
session. The [405 check](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpPostOnly.cs)
verifies an employee POST beyond the old window in the same upstream session.

The [local HTTP stop](member-http-stop.md) covers one execution. Its
[shutdown tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpStop.cs)
hold a request, reader or handoff open during withdrawal. A
[second worker](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpGeneration.cs)
can reject a late request on an older admission while the first worker is
still writing. With coverage enabled, sealing prevents new registrations
and suppresses that late output. A fresh recovery reader checks every
registered execution before accepting local shutdown. The parent and
final delivery obligations remain open.

Withdrawal can still race a send after the last relevant database read. The
fresh statement rechecks specific rows and cannot repeat the entire policy
atomically with the remote request. Connection-pool waits and packets already
handed to the transport are outside this check. [Cancellation is cooperative](https://learn.microsoft.com/dotnet/orleans/grains/cancellation-tokens#behavioral-notes-and-limitations).
An uncooperative transport can outlive cancellation. A terminal notice does
not establish successful persistence, reader exit or shutdown on the remote
service. A delayed notification already handed off still needs the receiver's
independent delivery check.
Cross-host recovery, durable close evidence and real client verification
remain separate acceptance work. Employee ingress stays disabled.

## Check access at a local publisher

For a member session, the [stop receipt](member-publisher-stop.md)
tracks the original installation even after its routing entry disappears.
The ordinary close notice still permits prompt cleanup.

A grant lets an employee use one reviewed service on one verified machine.
An operator binds the [local profile](../operations/reviewed-services.md#source-identity)
to the catalog entry. The employee's agent supplies neither a command nor
a profile. The normal owner path still supports existing publishers.

1. The [gateway](../../apps/Korat.Cloud/Gateways/NodeGatewayService.cs)
   accepts this protocol only on an authenticated publisher connection with
   `member-dispatch-v2` and an installed policy. A reconnect replaces the
   node's active registration. Old heartbeats and disconnects cannot renew
   or remove the replacement when both gateways use this policy. The
   registration is volatile. Reactivating the node requires a new hello,
   even if the stored capabilities match.
2. The sender waits for the previous handoff on this session, rereads
   authority and assigns the sequence. A remote gateway receives employee
   work on a separate broker subject. Both paths require a current connection
   and a [single claim](../../src/Korat.Grains/SessionGrain.cs) in sequence
   on the same stream. A lost reply consumes that claim. The first offer
   identifies the attempt and contains no request bytes.
3. The [publisher](../../apps/Korat.Cli/Mcp/SessionBridge.MemberDispatch.cs)
   matches its local definition and sends a fresh challenge, profile ID and
   definition digest. The [database check](../../src/Korat.Persistence/EfMetadataRepository.PublisherDispatch.cs)
   matches the original unsealed receipt, session, grant, service revision,
   execution profile revision, identities, assignments and remaining lifetime.
   It repeats the eligibility query after commit. The gateway rechecks the
   connection, [serializes writes](https://learn.microsoft.com/aspnet/core/grpc/services?view=aspnetcore-10.0#multi-threading-with-grpc-streaming-methods)
   and retries the read once on writer contention. Only an allowed decision
   carries bytes. A broker publish alone cannot confirm receipt or execution.
4. Both command modes match the pending challenge once. They reread the
   local configuration before launch and before writing each input. A
   monotonic clock and wall clock limit the round trip to five seconds
   from the publisher challenge. Expiry, withdrawal observed during the
   checks or an uncertain write ends the attempt. No legacy retry follows.
   The host drains the member process's diagnostics without printing them.
   If the profile disappears after approval the publisher sends a close.
   The gateway forwards this notice to the requesting Space connection.
   Notification is best effort, so it cannot serve as proof of shutdown.
5. The first allowed offer identifies a [lease](../../apps/Korat.Cloud/Gateways/MemberPublisherStream.Lease.cs)
   on that stream. A [separate timer](../../apps/Korat.Cli/Mcp/SessionBridge.MemberLease.cs)
   requests renewal after 2.5 seconds even during silence. The gateway
   checks the original installation, registration, Orleans claim and live
   permission. The decision echoes a new challenge and a renewal counter.
   It carries no input and cannot start a process. Both sides require the
   prior and proposed windows to be live. Each uses its own monotonic and
   UTC clocks, starting at challenge creation or arrival, respectively.
   A late grant cannot revive the session. Further inputs do not renew it.
   On expiry the publisher begins disposal independently of a pending
   close notice, renewal, process exit or blocked cancellation callback.
6. The publisher checks the local profile and lease again at the stream
   writer. It sends output in a separate envelope carrying the first offer
   ID and an independent output sequence. The gateway rejects unmarked
   replies on that route. It rereads authority after obtaining the local
   consumer writer or just before publishing to the remote connection.
   A successful handoff still needs the consumer and final delivery checks.

The pilot allows 256 live leases and 32 in-flight renewals per stream.
The [publisher inbox](../../apps/Korat.Cloud/Gateways/MemberPublisherInbox.cs)
orders replies and the final close per session. Waiting for a consumer's
writer does not block reading another connection's owner reply or renewal.
It waits up to five seconds for the local lock and admits up to 32 pending
output messages or 32 MiB per stream, with one extra close per pending
session. Overflow invalidates the affected lease. A submitted write can
still stall its physical stream.

At 5,000 or 20,000 simultaneous sessions
the 2.5-second interval alone implies 2,000 or 8,000 renewal checks per
second, plus input and output checks. These are estimates. Measure actual
database cost, synchronized bursts and delays on shared writers before
choosing production limits.

The [database cases](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServicePublisherDispatch.cs)
use temporary PostgreSQL. The [contract cases](../../tests/Korat.Cloud.ContractTests/MemberPublisherContractTests.cs)
serialize the messages and use the real command handlers with a recording
process. The [local cases](../../tests/Korat.Cli.Tests/MemberPublisherDispatchTests.cs)
exercise deadlines, configuration changes and delayed decisions.
[Lease tests](../../tests/Korat.Cloud.ContractTests/MemberPublisherContractTests.Lease.cs)
hold writers across withdrawal, replacement and expiry. [Storage tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServicePublisherLease.cs)
change the profile revision or withdraw access with the session still active.
[Remote reply tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServicePublisherRemote.cs)
record a serialized handoff to the original consumer connection and no
second publish after withdrawal.
[Registration tests](../../tests/Korat.Cloud.ContractTests/PublisherRegistrationTests.cs)
use distinct [Orleans references](https://learn.microsoft.com/dotnet/orleans/grains/grain-references)
in a test cluster with in-memory metadata.

### Local exit after withdrawal

The [publisher](../../apps/Korat.Cli/Mcp/SessionBridge.MemberDispatch.cs)
reserves each launch before starting the program outside the session lock.
Closing a member seals the route and schedules disposal. Both command
loops can immediately process the next member. A launch already in flight
still belongs to that close. A late child goes directly to disposal without
receiving input. The bridge drain waits for that result even when a timer
already removed the session. An unresolved launch can hold up the drain.
An unconfirmed stop survives cleanup of completed tasks and fails the drain
without exposing the program, parameters or local exception.

The [process wrapper](../../apps/Korat.Cli/Mcp/McpServerProcess.cs)
shares one operation across shutdown and disposal. It closes input
independently of a busy writer, gives the child three seconds by default
and then requests termination if needed. After that request it waits up
to two seconds for evidence on the original process handle. Pipe cleanup
has its own deadline. Total shutdown time can exceed either interval.
The [OS exit check](https://learn.microsoft.com/dotnet/api/system.diagnostics.process.kill?view=net-10.0)
covers only the direct child, which can itself be a wrapper.

Run `python3 tests/release/check_product_tests.py <new-results-directory> --project Korat.Cli.Tests`
from the repository root. The [process tests](../../tests/Korat.Cli.Tests/PublisherProcessExitTests.cs)
and [lease expiry tests](../../tests/Korat.Cli.Tests/MemberPublisherDispatchTests.Child.cs)
use an inert child with a watchdog and no network or MCP implementation.
[Controlled races](../../tests/Korat.Cli.Tests/MemberPublisherDispatchTests.Shutdown.cs)
exercise late launch, stop failures and unrelated sessions. The
[PR workflow](../../.github/workflows/test-publisher.yml) runs these cases
on hosted Linux and Windows machines. macOS is checked on a local Mac
([#386](https://github.com/korat-ai/mcp-hub/issues/386)).

The last read and the OS call cannot be atomic. A request already handed
to the transport or process may finish after withdrawal. The close notice
remains best effort. These tests establish no exit of descendants, remote
confirmation, delivery over a live broker or gRPC connection, executable
identity or result in Codex. The signed Hub image does not distribute a new
CLI. Keep the employee entry point disabled pending those trials, a uniform
gateway rollout, cross-host recovery, final response checks and durable
evidence of shutdown or enforced expiry.

## Proposed confirmation without an operator

Nothing in this section is implemented ([#632](https://github.com/korat-ai/mcp-hub/issues/632)).
Until it is, a local service needs the [operator's record](../operations/reviewed-services.md#record-a-local-service-today).
The goal is that a team confirms its own local service on a running Hub,
with no database access, file edits, environment variables or restart of
the Hub or the publisher.

### What is known about the computer and the program

| Question | Evidence today | Missing |
| --- | --- | --- |
| Whose publisher is it? | The stream opens with an account token. The node belongs to the default Space of that account | Nothing |
| Is it the same computer? | The node ID from its configuration, and a host name, system and architecture that the program reports itself | Proof of a key. The computer has a [publisher key](../../protocol/CRYPTO.md), but the Hub does not record it |
| Which command is declared? | The definition digest and a source revision that PostgreSQL renews on every change | Nothing |
| Which file will run? | Nothing. `korat` looks the program up at every start | The resolved file and its SHA-256, compared again before each start |
| Who confirmed it? | A profile row without an author or a time | Author, time and an audit entry |

### Who confirms

Only the Space owner, because a node can connect only to the default Space of
its own account. An employee can confirm a service on their own computer for
their own Space. Independent review, the employee's request and the
employee's consent stay as they are. No new role is needed.

### Proposed order

1. On the publisher's computer the owner starts a `korat` command for one
   server. It resolves the program the way a real start does and shows the
   path, arguments and SHA-256 on that screen only.
2. The Hub issues a single-use challenge for this Space, node, server and
   source revision. It lasts 10 minutes. `korat` signs it with the computer's
   key together with the SHA-256, and shows a short code.
3. In the console the owner compares the service, the computer and the code,
   and confirms. One transaction stores the profile and its audit entry. The
   path and arguments are not sent for this step.
4. The connected publisher receives the profile over its existing stream.
   Its other sessions continue.
5. Assignment, independent review, request and consent follow as today.

On every connection the publisher signs a new value from the Hub. Before
every start for an employee it compares the file again. A different file is
not started, and the confirmation ends.

The confirmation also ends when the owner withdraws it, the definition
changes, the node is deleted or moved, or the Space leaves the organization.
Synchronization and reconnection never bring it back. A new program version
needs a new confirmation and a new independent review. A withdrawal, a new
definition or a different file affects only that service.

The key belongs to the computer. A new key ends the confirmation of every
service on it, and the owner confirms each one again.

### Live connection and saved profile

Having a saved profile does not mean that the publisher is connected. The
two belong to different Orleans actors, and both must hold for each request.

| | Live connection | Confirmed profile |
| --- | --- | --- |
| Actor | [Node actor](../../src/Korat.Grains/NodeGrain.cs), one per node ID | Proposed: [service actor](../../src/Korat.Grains/McpServerGrain.cs), one per server ID |
| Holds | The current connection and, as proposed, the key proven on it. In memory only | The last confirmed or withdrawn profile. PostgreSQL has the durable copy |
| After reactivation | Empty. With employee checks enabled, a heartbeat does not restore it. The publisher connects again and, as proposed, proves its key again | Loaded from PostgreSQL. It gives no access until a live connection proves the same key |
| When a write fails | Not applicable | The actor keeps the earlier state and reports the failure |

The service actor handles start, confirmation and withdrawal one at a time.
It commits the profile and audit entry before changing its memory. Repeating
a command with the same operation ID returns the first result. Each dispatch
still [reads PostgreSQL](../../src/Korat.Persistence/EfMetadataRepository.PublisherDispatch.cs),
so a stale actor cannot extend access. A withdrawal refuses the next dispatch,
and an open session ends within the five-second lease.

Today `OrganizationPublisherProfiles` is read straight from PostgreSQL and no
actor handles it. This concerns one running node. Several nodes are
[outside this step](https://github.com/korat-ai/mcp-hub/issues/635).

### First supported program

The first version accepts one self-contained executable file. For `npx`,
`uvx`, `node`, `python` and other loaders, SHA-256 describes the loader and
not the server's code. An exact version in the command does not prove the
contents of a package either. The command should explain this and leave the
service unconfirmed. Such a server stays available to its owner. How
employees could use these servers needs a separate product decision.

### What a confirmation does not prove

- `korat` computes the SHA-256 itself. This catches an unnoticed
  replacement or update. It does not stop the computer's owner from
  deliberately bypassing the check.
- Libraries, child programs and data files are not checked.
- The file can still change between the comparison and the start.

### Existing records

Keep existing profile rows unchanged. They do not prove this confirmation and
must not receive it automatically. The transition, the schema change and
compatibility with older publishers need agreement before any code.

### Acceptance

Use one running Hub, disposable PostgreSQL 16 and synthetic data.

- Two organizations each confirm their own service. Another organization's
  challenge, another node and an old, repeated or expired code are refused.
- Before confirmation the service is absent from the source list. Afterwards
  an employee still cannot use it without independent review and consent.
- Change the file and the definition separately. Access to that service
  ends, while a second service on the same computer and the other
  organization continue without reconnecting.
- Replace the computer's key. Access to all its services ends, including
  after the old definitions are published again. The other organization
  continues without reconnecting.
- Deactivate the node and service actors. The profile loads again, and access
  returns only after the publisher connects and proves its key.
- Fail the database write. The console and the command report a failure, and
  the service stays unconfirmed.
- On Linux and Windows, a real process does not start from a replaced file.
- Paths, arguments and keys are absent from responses, the audit log and errors.

Test an installed publisher and a real client separately.
