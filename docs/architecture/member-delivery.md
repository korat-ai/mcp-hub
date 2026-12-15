# Employee responses on a reused connection

An employee loses access while the service is sending a result. A new
connection later uses the same address. Delayed data and close messages
captured by the old subscription belong to the old connection. Sending
them to the new one could expose a response or close a valid session.

This is the local receiver part of [#85](https://github.com/korat-ai/mcp-hub/issues/85).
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

## Evidence and remaining work

[Routing tests](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.ConnectionRegistrations.cs)
hold subscription setup, serialized callbacks and admitted writes separately.
[Activation tests](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.Delivery.cs)
exercise initialization, teardown and a parsed response through the
callback writer. They use synthetic grain references and a simulated broker.
The replacement fixtures have separate consumer indexes.

The connection address on the wire still lacks a receiver generation.
An old message first published after takeover can reach a new subscription.
The local handle cannot establish which activation owns a shared index entry,
prove delivery across hosts or survive a process crash. A broker acceptance
or callback return cannot attest to the final client write. Recheck authority
at the HTTP boundary, account for already-started output, and require durable
evidence for each original receiver before finishing the job. Bytes already
handed to a client cannot be retracted.
