# Employee responses on a reused connection

An employee loses access while the service is sending a result. A new
connection later uses the same address. Delayed data and close messages
captured by the old subscription belong to the old connection. Sending
them to the new one could expose a response or close a valid session.

This is the Space receiver part of [#85](https://github.com/korat-ai/mcp-hub/issues/85).
[The HTTP worker](member-http-stop.md) can finish before the receiver.
Neither observation completes [the whole job](https://github.com/korat-ai/mcp-hub/issues/21).

## Ownership

1. The [member activation](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.cs)
   registers in the [consumer index](member-consumer-index.md) when
   it reserves the original handle. It keeps its own delivery
   registration before waiting for the connection subscription. A late
   subscribe may finish by disposing an already displaced subscription.
   Before opening a backend, the member needs a current registration and a
   current grant. Index closure and local receiver cleanup are separate observations.
2. [The routing table](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.cs)
   binds the subscription callback to the original entry. A direct write
   also selects its entry once. After obtaining the writer lock and after
   any output authorization, the writer checks that exact entry under the
   same lock as removal. A denied write to a selected local entry cannot
   fall through to a second attempt on the broker.
3. Removal immediately stops admission. A queued write will fail its check.
   A write admitted before removal can finish. The table keeps the
   registration until subscription setup, disposal and the actual write
   settle, including when the caller stopped waiting. Host shutdown also
   waits for displaced registrations. A stuck dependency can delay shutdown.
4. [Invalidation](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.Member.cs)
   closes the exact registration before other cleanup. The writer awaits
   the receiving grain. The broker may wait for that callback during
   unsubscribe. Waiting inside delivery for its own cleanup would create a
   cycle. Callers observe cleanup outside the callback. A canceled or failed
   cleanup remains distinguishable from success on the registration.

## A message first published after replacement

The broker routes by connection address. Even if the old subscription
has finished cleanup, its last response might still be at the sender.
Publishing it now invokes the **new** subscription. Checking the callback's
identity alone succeeds in this case.

Both employee and owner Space activations start with an empty set of backend
session IDs on their exact delivery registration. No bindings carry over
from an earlier registration or survive a restart. A successful admission
binds its server-issued session ID to the registration captured before the
open, before the first handshake reply can arrive. A displaced registration
cannot bind. A failed open retires the distinct late backend. Removal of a
backend drops its binding even if other services on the connection remain.

The routing table checks the ID on frames, payload-limit errors and close
messages under the same lock as write admission. It rejects other message
kinds on these registrations. The check runs again after an asynchronous
authorization. The grain still checks its own session index and current
employee access. A broker callback never reads grain dictionaries.
Ordinary agent streams keep their previous message contract.

This depends on a fresh backend ID per admission. The wire format cannot
distinguish two incarnations reusing **both** IDs. The test forces a reused
connection address and distinct backend IDs. It does not assume this
address reuse occurs on every reconnect. The session check says nothing
about an obsolete receiver still alive in another process with its own
binding. Such a receiver must still enforce withdrawal and report its
own completion.

## Receiving a queued employee frame

Anna and Boris can read a shared guide. While a reply for Anna is waiting
behind an earlier send, Marina removes Anna from the Space. Boris must
still receive his own replies. Reinviting Anna must not deliver the old
reply to either of her connections.

1. Both direct and broker deliveries wait for the original registration's
   writer. Each registration has its own queue. A producer check, when
   present, runs first. An earlier broker publication cannot decide whether
   the receiver may hand off a frame now.
2. For employee data and notifications, the
   [reservation](../../apps/Korat.Cloud/Mcp/Space/MemberReceiverReservation.cs)
   checks the original consumer, handle, receiver, activation and backend in
   a short [PostgreSQL transaction](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ReceiverFrame.cs).
   It uses the opening lock order, checks expiry on both sides of commit,
   and releases the database locks before calling the writer. This adds
   database work per frame. A missing match, database error or expired
   check budget drops the frame. The application does not retry it here.
3. If withdrawal commits first, the receiver cannot admit this frame.
   A decision committed before withdrawal may still reach the callback.
   The routing table rechecks the exact local registration and backend
   after the await. Closing the route before this last check stops the
   handoff. Already admitted sends can finish on multiple connections.
4. Close and payload-limit controls must match the same backend. They can
   still terminate the old session without forwarding a reply body.
   The grain and final HTTP writer have their own checks.

The [queue tests](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.MemberFrame.cs)
hold an earlier send or the receiving check. The
[aggregator tests](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.FrameAdmission.cs)
exercise the registered callback. The
[application cases](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverFrame.cs)
distinguish member withdrawal from owner removal. In the latter case,
two local NATS connections carry synthetic markers. A payload-limit notice
and a close follow the withheld frame on the same subscription. The test
checks the colleague's reply before releasing the first writer and observes
both controls on the original binding. After reapproval it sends the old
messages to the new address. Only the fresh reply and its two matching
controls reach the new writer. The receiver relies on the registration
contract without a separate broker round trip from the test.

The [registration cases](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ReceiverRegistration.cs)
pause subscription setup while the owner removes an assignment or the
employee withdraws. Setup returns just before or after the worker asks
the original receiver to stop. A separate pause holds unsubscribe while
the employee receives a fresh approval. The colleague and the new receiver
can each receive a reply. Recovery still waits for the original subscription.
With the other obligations settled, successful disposal permits one
completion and audit record. Failed disposal leaves recovery waiting for
confirmation. These cases use the application and PostgreSQL with controlled
transport callbacks, independently of the NATS delivery case above.

Run with the [isolated PostgreSQL and NATS fixtures](member-receiver-stop.md#reproduce-on-synthetic-data).

```sh
dotnet test tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj \
  --filter 'FullyQualifiedName~.OrganizationPublicationWebTests.ReceiverFrame|FullyQualifiedName~.OrganizationPublicationWebTests.ReceiverRegistration|FullyQualifiedName~.OrganizationPublicationWebTests.ConsumerDispatch|FullyQualifiedName~.OrganizationPublicationWebTests.ReceiverBroker|FullyQualifiedName~MemberFrame_|FullyQualifiedName~InitializedMemberAggregatorAdmitsBackendFramesBeforeOnDelivery'
```

These tests stop at the application writer. [Transfer history](member-transfer-history.md)
covers the separate inter-node attempt, lost acknowledgements and duplicate
delivery while access is active. Receiver cleanup alone cannot settle a
message still in transit. Client display and throughput under load remain open.

## Evidence and remaining work

[Routing tests](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.ConnectionRegistrations.cs)
hold subscription setup, serialized callbacks and admitted writes separately.
[Activation tests](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.Delivery.cs)
exercise initialization, teardown and a parsed response through the
callback writer. They use synthetic grain references and a simulated broker.
The replacement fixtures have separate consumer indexes. The
[registry reactivation test](member-consumer-index.md#evidence) separately
exercises two Orleans silos with one PostgreSQL index.

[Binding tests](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.RecipientSessions.cs)
hold a write in the queue and then in its authorization check in separate
cases. [The broker test](../../tests/Korat.Auth.Tests/NatsRecipientIntegrationTests.cs)
uses two independent NATS connections and routing tables in one test
process. It sends the old frame, error and close after the old subscription
has finished. A fresh frame on the same subject follows them through the
same sequential subscription loop. The recording writer must see only the
fresh frame. A second connection address remains usable throughout.

The Linux pull request and release jobs verify the checksum of the
[NATS Server 2.9.25 archive](https://github.com/nats-io/nats-server/releases/tag/v2.9.25)
and pass the absolute executable path in `KORAT_TEST_NATS_SERVER`.
Each broker case starts a separate process on a random loopback port.
A setup error fails the check. The release requires a passing result.

Without this setting the fixture uses Docker by default. Outside CI, a
disposable Core NATS instance bound to loopback can be selected with `KORAT_TEST_NATS_PORT`.
Use a dedicated instance with no other workloads. The test sends synthetic
messages and does not use deployed services.

```sh
dotnet test tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj \
  --filter 'FullyQualifiedName~Korat.Auth.Tests.NatsRecipientIntegrationTests.'
```

The [original receiver](member-receiver-stop.md) now has a durable plan and
can report its own local cleanup across recovery passes. Its local route
cannot establish ownership of a shared index entry. A broker acceptance or
callback return cannot attest to the final client write.

## Final HTTP response

The employee's application can lose access while the
[dispatcher](../../apps/Korat.Cloud/Web/Mcp/Space/SpaceMcpDispatcher.cs)
waits for the grain to return a binding it has already read. The dispatcher
prepares the result, checks live access, compares the binding and checks
the deadline. Before setting the session header or returning a body it
requests one further decision for that handle. The original request's
access evidence remains in the HTTP process.

The [decision](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Response.cs)
uses a short serializable PostgreSQL transaction. It takes the opening
locks in their existing order, including the assignment and authorization,
then locks the original access token for reading. It rechecks the access
entry, consumer, grant, activation version, stamp and original handle
reservation. Initialization can have a handle with zero backends.
The application applies a three-second lock timeout and an eight-second
cancellation budget for this decision. It releases the transaction before
output and rechecks time bounds and cancellation. No database locks are
held while sending a response.

- **Withdrawal wins.** Deny the response. An unknown decision also yields
  an empty 404 before output. For initialization, withhold the header and
  attempt to retire only the newly opened handle with the expected approval.
- **Admission wins.** That response can still start or finish after
  withdrawal. A subsequent request needs a new decision. Never retry the
  body, including when a write fails after it may have sent some bytes.
  Tool success is recorded only after the server's write returns.

The rule covers employee initialization, buffered replies and application
errors. An empty notification acknowledgment, GET and DELETE have no
response body to admit. Owner sessions retain their existing behavior.

[Registered handler tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.MemberResponse.cs)
pause a binding lookup and commit withdrawal on another test host.
[Ordering tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ResponseOrder.cs)
observe both directions of contention in a disposable database. They also
advance the clock while admission waits for its last read. An expired
request gets no body. A new request after renewal can use the same handle.
[Writer tests](../../tests/Korat.Auth.Tests/SpaceMcp/SpaceMcpTelemetryTests.cs)
hold a synthetic stream open through withdrawal and check both completion
and interruption.

These are in-process hosts with synthetic session and backend adapters.
The decision orders admission against assignment closure. It cannot
establish continued ownership of a grain after the binding read. A handle
reservation records opening history and does not attest to closure.
The [write history](member-response-history.md) records whether an admitted
server write returned. A crash, an unknown completion or a missing original
receiver must leave the overall job pending.
Client receipt is unobserved. Bytes already sent cannot be retracted.
