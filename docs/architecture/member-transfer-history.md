# Following an employee reply across servers

Anna asks for a guide on one server. Another server starts sending the answer.
Marina removes Anna from the Space, then the first server restarts. An empty
queue on the replacement tells Marina nothing about the previous attempt.

This part of [employee withdrawal](https://github.com/korat-ai/mcp-hub/issues/85)
records what each server observed. The [overall decision](member-invalidation-completion.md)
requires separate evidence for each connection.

## One attempt per remote data frame

1. [Opening a connection](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Opening.cs)
   creates a zero transfer counter for its original handle and receiver in
   the same serializable transaction as the [consumer registration](member-consumer-index.md).
   Older openings lack this evidence. Never add a zero to them on upgrade.
2. Before a remote employee reply, notification or error can be sent,
   [reserve one attempt](../../apps/Korat.Cloud/Mcp/Space/MemberTransferStore.cs)
   in PostgreSQL. Match the active session, publisher, grant, backend,
   consumer and receiver. The insert locks the open registration and started
   receiver and increments the counter atomically. Store identifiers, timing
   and outcome only. Release database locks before calling the producer or broker.
3. [The sender](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.Transfers.cs)
   makes its final producer check. A refusal can finish the unclaimed
   attempt only before entering the transport. An uncertain reservation
   prevents sending. Once publication starts, even an error may follow
   a handoff, so the sender cannot finish that attempt.
4. [The private NATS message](../../apps/Korat.Cloud/Gateways/NatsRelayBackplane.cs)
   carries a zero byte, version 1, the 16-byte big-endian attempt UUID and
   the existing serialized gateway message with a frame. Keep the connection
   subject and the ordering of close and size controls. Employee receivers
   with tracking ignore bare remote data frames. Ordinary subscriptions do
   not accept the new envelope. Direct writes keep their [existing checks](member-delivery.md)
   without an inter-node attempt. The external client protocol is unchanged.
5. Only the original receiver can claim the attempt for that session, once.
   A duplicate cannot write again or complete an outstanding write. After
   waiting for the writer, check the original registration, backend and
   current permissions again. An admitted callback can still finish after
   withdrawal. Retry only the outcome confirmation, at most once with a
   fresh context. Never resend the body to resolve an uncertain result.

## Two replies on a closing connection

Anna's first reply is already in the application writer when Marina removes
her. A second reply is waiting in the same inbox. Closing the registration
seals admission immediately. Wait for the first callback to return. A
failed callback leaves its attempt pending, even if a duplicate follows.

The [channel reader](https://learn.microsoft.com/en-us/dotnet/api/system.threading.channels.channelreader-1.readallasync?view=net-10.0)
can still yield buffered messages after cancellation. The receiver distinguishes
three points in delivery.

- For an attempt already being claimed, keep the original eight-second claim
  deadline independent of reader cancellation. A canceled permission check
  before the writer starts permits a refusal only after a successful claim.
- For messages dequeued during shutdown, retain only attempt and session
  identifiers, up to one configured inbox capacity. Await unsubscribe.
  Include tagged frames left in the local channel, including arrivals during
  unsubscribe. Match the closed original registration, receiver, attempt
  and session in storage. Only the reader winning the claim can record
  `Withheld`. Never look up the new occupant or replay a body.
- For everything the reader never saw, keep the outstanding reservation.
  A duplicate cannot settle a prior claim whose result was lost.

After unsubscribe, the metadata callbacks share one eight-second wait budget.
Storage may finish later. The remaining channel and its terminal state still
need inspection. A failed unsubscribe, premature channel end observed by the
reader or failed write prevents the original receiver's drain confirmation.
Drain and transfer history are separate requirements for completion. A
software update can require a fresh connection while retaining this history.

## An error waiting behind a reply

If the HTTP worker cannot accept a `tools/list` request, the sender produces
a JSON-RPC error. Its body goes through the same transfer and permission
checks as a successful reply. A close for the original session may still
reach that registration after withdrawal.

The [queued error tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.TransferDelivery.Error.cs)
pause Anna's first writer after admission. Behind it the sender queues the
catalog error, a successful Runbooks reply and a close, in that order.
An [independent subscription](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.TransferDelivery.Guide.cs)
matches the exact error and guide on Anna's original NATS subject to their
distinct attempt IDs. The close has no attempt. Only the first transfer
has been claimed when access changes.

In separate runs Marina removes Anna's assignment, Anna withdraws her
request, or Marina revokes just one approval. While the old writer waits,
Marina and Boris can still read. A new approval lets Anna receive a new
error and guide on a different session. Both guide reads use the same
JSON-RPC ID and document, with distinct synthetic receipts in `_meta`.

After the writer resumes, the old callback finishes normally. Both queued
attempts must have a claim, a finish and `Withheld` on the original session
and receiver. Only the close reaches the old writer. Observing it rules
out a stalled queue. Marina and Boris read again on their original
connections. The tests also check membership, Boris's unchanged approval
and, where applicable, the request histories visible to Anna and Marina.

The test HTTP client reads directly from an in-memory source. The fixture
assigns the receipt and hands the reply to the selected session's sender.
The trace from a reply to a database attempt starts at publication. These
tests use separate NATS connections and synthetic accounts. They do not
establish how a live request selected a session, how a call with a separate
permission stamp failed, or what an installed application displayed.

## Reading the result

| Observation in PostgreSQL | What the worker knows |
| --- | --- |
| Reserved, no claim or finish | The handoff remains pending, even if the broker accepted the publication. |
| Claimed, no finish | A callback may have run. Cancellation, an exception or a lost confirmation can leave this pending. |
| Finished without a claim | The sender stopped before entering the transport. |
| Claimed and finished with `Withheld` | The receiver stopped before invoking the application writer. |
| Claimed and finished without `Withheld` | The application callback returned normally. Device receipt remains unknown. |

[Recovery](../../apps/Korat.Cloud/Mcp/Space/MemberOpeningRecovery.cs)
checks all attempts for each handle even if backends span pages. Compare
the count to the saved counter and verify the original receiver, service
definition, binding and publisher. Missing coverage or a mismatch gives
`Unknown`. A covered empty history gives `NoTransfers`. Any unresolved
attempt gives `Pending`. All recorded outcomes give `AllSettled`, including
withheld replies. [Telemetry](../operations/telemetry.md) counts handles per
saved page. A later pass may see the same handle again.

Closing a registration can wait for a reservation without refreshing the
worker's repeatable-read snapshot. The sender increments only the counter
while holding a shared lock on the registration. Before trusting a zero,
the closing worker locks the counter too. A conflicting increment invalidates
that snapshot. Retry from a fresh transaction. A timeout or an empty new
subscription cannot turn pending work into evidence of completion.

## Reproduce on synthetic data

Use the [isolated PostgreSQL and NATS setup](member-receiver-stop.md#reproduce-on-synthetic-data).
Verify the selected cases ran with zero skips.

For the closure cases, use an isolated PostgreSQL fixture. The inbox is an
in-memory channel with controlled cancellation and unsubscribe. The tests
cover the [adapter](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.TransferClose.cs),
[claim and admission](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.TransferClose.cs)
and [the owner's final decision](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.TransferCloseCompletion.cs).
Check the colleague's existing permission while the first write is held.
Check for a single audit event on success and none after an ambiguous write.

```sh
dotnet test tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj \
  --filter 'FullyQualifiedName~.OrganizationPublicationWebTests.TransferClose|FullyQualifiedName~.SessionRoutingTableTests.TransferClose'
```

Keep the separate broker and two-host checks. The in-memory channel does
not demonstrate what a remote device received.

```sh
dotnet test tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj \
  --filter 'FullyQualifiedName~.OrganizationPublicationWebTests.Transfer|FullyQualifiedName~.NatsRecipientIntegrationTests.|FullyQualifiedName~.OrganizationPublicationWebTests.ReceiverFrame|FullyQualifiedName~.OrganizationPublicationWebTests.ReceiverBroker'
```

- [Delivery](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.TransferDelivery.cs)
  covers duplicates, refusals, application errors and missing replies at
  reservation, claim and completion. [Publisher](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.TransferPublisher.cs)
  exercises a synthetic stdio publisher with a test stream and real broker.
- [Recovery](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.TransferRecovery.cs)
  holds an insert open until the worker is waiting on the registration.
  After commit the next valid result must include the pending attempt.
- [Migration tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.TransferMigration.cs)
  exercise the database rules independently of delivery.

## Release boundary

[Schema 55](../../src/Korat.Persistence/Migrations/20261216083716_AddMemberTransferAttempts.cs)
requires a coordinated change of employee senders and receivers. Keep
employee entry and the worker disabled on the deployed host. Verify the
host's schema checks, backups and restore procedure before a switch.
The downgrade requires both history tables to be empty. Even a zero
counter is evidence. Stop writers before an empty downgrade.

The change adds a row per remote employee data frame and database work at
both ends. Retention, recovery of indefinitely uncertain attempts, load,
mixed-version writers and display in real clients remain open. These
records explain an individual handoff. They cannot complete a withdrawal
on their own. [Opening history](member-opening-history.md) covers the
earlier question of whether an employee ever reserved a connection.
