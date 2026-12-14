# Recovering interrupted member opens

This extends [selective invalidation](member-connection.md#selective-invalidation)
in isolated tests. Member connections and recovery remain disabled in the
deployed host.

[Admission](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Opening.cs)
commits a handle before registration and a separate session ID before each
possible backend wake or open. Withdrawal rotates the activation version.
The handle retains the opening version and equality stamp. An interrupted
caller can leave either reservation behind without sending anything.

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
- Check authority again after the handle acknowledgement and before
  registry work. Check it again around wake and open. Account for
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
with the organization, activation and grant IDs. Each page checks the revoked
pair and original request in one database snapshot. The reader reconstructs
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
The reader leaves the queue and `InvalidationCompletedAt` untouched. Before
connecting a worker, fence late arrivals at the peer, confirm shutdown or
enforced expiry for each attempt, and account for legacy sessions without
reservations.
