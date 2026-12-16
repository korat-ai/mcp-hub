# Following an employee reply across servers

Anna asks for a guide on one server. Another server starts sending the answer.
Marina removes Anna from the Space, then the first server restarts. An empty
queue on the replacement tells Marina nothing about the previous attempt.

This part of [employee withdrawal](https://github.com/korat-ai/mcp-hub/issues/85)
records what each server observed. The [overall job](https://github.com/korat-ai/mcp-hub/issues/21)
still needs independent evidence for every connection and a final decision.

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
