# Transferring one employee reply between hosts

Anna requests a release guide. The worker and Anna's connection can live on
different hosts. If Marina removes the action after the worker sends the
reply and before the receiver admits it, Anna gets none of those bytes.
Restoring the action requires a fresh request. A callback already invoked
can finish. This is the [transfer boundary](https://github.com/korat-ai/mcp-hub/issues/352)
of the [response design](https://github.com/korat-ai/mcp-hub/issues/348#issuecomment-8090083378).
Only the isolated fixture opts into reception. The
[employee entry](employee-action-entry.md) remains closed for restricted calls.

## Decide twice

1. Preserve the [confirmed source reservation](member-action-start.md).
   The [router](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.ActionReply.cs)
   chooses the [local writer](member-action-output.md) whenever a local
   registration exists. An incompatible local receiver ends the attempt.
   Otherwise prepare one remote publication, with no fallback. A refusal
   created on the sender never travels this route.
2. The [sender](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.ActionTransfer.cs)
   encodes the packet before committing. Probe the original receiver and
   current backend binding. The probe carries a nonce, receiver ID, session
   and connection hash. A matching answer only indicates readiness at that
   instant. Complete the asynchronous service checks.
3. [Pin the decision](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActionOutput.cs)
   against the original source and ticket after those waits. Commit a pending
   publication and the counted [transfer](../../apps/Korat.Cloud/Mcp/Space/MemberTransferStore.Action.cs)
   together. Recheck the worker witness, lifetime, route and byte budget at
   invocation. Start at most one publish. A local registration that appears
   during admission prevents this publish. Never reroute the bytes.
4. The recipient checks the exact dispatch and reply digest. Match the
   transfer, receiver, handle, session, action attempt and both reservations.
   A fast message can arrive before the publisher records invocation. Wait
   up to four seconds outside the writer and transaction. One conditional
   update can claim an invoked or returned publication. A missing or mismatched
   record, lost claim confirmation or duplicate gives no permission to write.
5. Take the original receiver's writer semaphore. After its admission waits,
   reconstruct the current action, exact choice, service and execution.
   Reserve the receiver output against the same claim, commit, then recheck
   current evidence. Under the registration gate check binding, lifetime and
   cancellation. Start the typed callback once. No transaction spans I/O.
   Both routes bind self-removal to the original registration across awaits.
   A replacement at the same address cannot inherit that callback or be
   closed by it.

## Distinct evidence

| Recorded fact | What follows |
|---|---|
| Publication pending | Conflicting edits wait. The transfer exists in the same commit. |
| Publication skipped before invocation | Only this confirmed skip permits sender-side withholding. |
| Publication invoked or returned | A matching receiver may claim once. A publisher return proves only the transport call returned. |
| Claimed, receiver still waiting | A policy change can still prevent the callback. |
| Receiver pending | The edit waits for this stage's decision. |
| Receiver returned | The claim owner can record completion or an explicit decline. |
| Closed before admission | The claim owner may withhold if there is no receiver reservation or a proven skip. |
| Missing invocation evidence or uncertain completion | Keep unresolved obligations visible. Time alone never proves a return. |

[Output and transfer guards](../../src/Korat.Persistence/Migrations/20261226115818_AddMemberActionTransfers.cs)
allow one initial route and at most one receiver output per source attempt.
A transfer row serializes receiver insertion against withholding using
[PostgreSQL row locks](https://www.postgresql.org/docs/16/explicit-locking.html).
Keep the receipt ID for the same claim when confirming settlement.
Ordinary transfers cannot claim or finish a restricted row. An
[ambiguous commit](https://learn.microsoft.com/en-us/ef/core/miscellaneous/connection-resiliency)
never justifies repeating a read, publish or callback. Only identical
conditional progress writes may be retried. Track output and transfer
obligations independently even after a registration drains.

## Transport limits and release conditions

- The [v1 packet](../../apps/Korat.Cloud/Gateways/MemberReplyPacket.cs)
  uses a private receiver-specific subject, explicit canonical metadata
  up to 16 KiB and one complete response line. The whole packet must fit
  in 1 MiB. Both source success and error details follow these rules.
  History retains identifiers and digests without the response body.
- [Core NATS](https://docs.nats.io/learn/core-nats/) offers at-most-once
  delivery. Each [typed inbox](../../apps/Korat.Cloud/Gateways/NatsRelayBackplane.ActionSubscription.cs)
  buffers 16 messages. A full queue drops incoming work to preserve the
  buffered tail and avoid blocking other subscriptions. Failure to answer
  one probe leaves the next probe eligible. On close, stop new callbacks
  and allow up to eight seconds for withholding buffered replies after
  unsubscribe. The [subscription drain](https://docs.nats.io/using-nats/developer/receiving/drain)
  cannot account for unseen packets. Loss can leave removal waiting indefinitely.
- The [fixture](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionTransfer.Fixture.cs)
  uses separate routing tables, database providers and connections in one
  test process, one PostgreSQL instance and one loopback broker. It exercises
  registration replacement and concurrent organizations. It does not
  establish process restart recovery, broker reconnect, sustained capacity,
  mixed-version operation, or delivery to an application.
- [Migration tests](../../tests/Korat.Persistence.Tests/MemberActionTransferMigrationTests.cs)
  preserve existing local and ordinary history. Previous SQL can insert
  local rows using the default stage. New restricted writers require the
  new schema. Stop writers before downgrade. Downgrade refuses any remote
  action history, including settled rows. Retain the schema and fix forward
  in that case.
- Keep activation closed through [Space matching and cancellation](https://github.com/korat-ai/mcp-hub/issues/353),
  [HTTP response admission](https://github.com/korat-ai/mcp-hub/issues/354)
  and [recovery, mixed versions and load trials](https://github.com/korat-ai/mcp-hub/issues/349).
  Verify broker permissions, configured packet limits and the outstanding
  transfer count in those trials.
