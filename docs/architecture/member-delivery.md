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
   registers in the consumer index first. It keeps its own delivery
   registration before waiting for the connection subscription. A late
   subscribe may finish by disposing an already displaced subscription.
   Before opening a backend, the member needs a current registration and a
   current grant. The consumer index remains a separate handle-based record.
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

## Evidence and remaining work

[Routing tests](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.ConnectionRegistrations.cs)
hold subscription setup, serialized callbacks and admitted writes separately.
[Activation tests](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.Delivery.cs)
exercise initialization, teardown and a parsed response through the
callback writer. They use synthetic grain references and a simulated broker.
The replacement fixtures have separate consumer indexes.

[Binding tests](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.RecipientSessions.cs)
hold a write in the queue and then in its authorization check in separate
cases. [The broker test](../../tests/Korat.Auth.Tests/NatsRecipientIntegrationTests.cs)
uses two independent NATS connections and routing tables in one test
process. It sends the old frame, error and close after the old subscription
has finished. A fresh frame on the same subject follows them through the
same sequential subscription loop. The recording writer must see only the
fresh frame. A second connection address remains usable throughout.

Run the broker case with Docker available. The product checks require a
passing result, including on release builds. Outside CI, a disposable Core
NATS instance bound to loopback can be selected with `KORAT_TEST_NATS_PORT`.
Use a dedicated instance with no other workloads. The test sends synthetic
messages and does not use deployed services.

```sh
dotnet test tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj \
  --filter 'FullyQualifiedName~Korat.Auth.Tests.NatsRecipientIntegrationTests.'
```

The local handle cannot establish which activation owns a shared index entry
or survive a process crash. A broker acceptance or callback return cannot
attest to the final client write. Recheck authority
at the HTTP boundary, account for already-started output, and require durable
evidence for each original receiver before finishing the job. Bytes already
handed to a client cannot be retracted.
