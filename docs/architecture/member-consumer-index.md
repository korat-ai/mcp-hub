# Employee connections across registry restarts

[Stage 7](https://github.com/korat-ai/mcp-hub/issues/21#issuecomment-7755958515)
covers the following race. An employee opens a service. PostgreSQL commits the
registration, but the caller is still waiting for the reply. The owner withdraws
access or the consumer ends its sessions. Even if the registry has restarted,
the delayed reply must never open that connection. A new approval must still work.

This path is exercised on isolated data. Keep employee entry and the recovery
worker disabled on the deployed host.

## Opening and closing one connection

1. The [opening transaction](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Opening.cs)
   writes a receiver plan, its consumer registration, a zero
   [transfer counter](member-transfer-history.md), a zero response counter
   and the original handle, in order. The serializable commit publishes all
   five together. The employee path needs no second in-memory registration.
2. [The registration](../../src/Korat.Persistence/Migrations/20261216011859_AddMemberConsumerRegistrations.cs)
   binds a handle to one consumer and one unique receiver ID. The database
   checks the plan on insertion and the immutable parent and consumer at commit.
   The only update changes an open row to closed. There is no row deletion or
   reassignment. A lost reply permits best-effort closure only for that attempt's
   exact ID. A process exit may leave the original row open for recovery.
3. The grain rechecks the registration and authority after waits, including
   the receiver start reply. [Admission](../../apps/Korat.Cloud/Mcp/Space/MemberConsumerIndex.cs)
   takes a shared lock on the open index row for tracked work. Start, backend
   admission, session writes and response admission must respect closure.
   A policy transaction releases its lock on commit. The final [HTTP and publisher
   queries](../../src/Korat.Persistence/EfMetadataRepository.ConsumerDispatch.cs)
   check the matching receiver and open registration again in the same statement
   that verifies the session. A later close can still race an external send.
4. [Withdrawal recovery](../../apps/Korat.Cloud/Mcp/Space/MemberOpeningRecovery.cs)
   visits the original verified opening, closes its exact index entry and
   accounts for the [receiver](member-receiver-stop.md) and backend separately.
   A read without sealing reports open, closed or unknown without changing state.
   A missing registration is unknown. A closed registration cannot establish a
   drained receiver, a finished HTTP write or a completed withdrawal.

## Ending a consumer's current sessions

The [registry](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpConsumerSessionsGrain.cs)
merges legacy in-memory entries with open employee handles for `ListAsync`.
A durable handle shadows a stale in-memory copy even when closed or owned by
another consumer. `ReadPageAsync` retains its in-memory generation and cursor.
Employee recovery uses the independent [opening scan](member-opening.md).

Each `TerminateAllAsync` call selects its own set. It snapshots the local
entries and reads all durable pages of 64 and their original bindings under one
read-only repeatable-read snapshot. The two sources do not share a global clock.
The [close transaction](../../apps/Korat.Cloud/Mcp/Space/MemberConsumerSnapshot.cs)
then locks the captured rows in database order at read committed. It verifies
every original handle and receiver ID, accepting a concurrent close of the
same row. A missing or changed row aborts the transaction before callbacks.
A new connection after the snapshot stays outside this call. A later call can
select it.

After commit the registry attempts to end only matching live employee bindings.
An unverified binding cannot trigger unconditional termination. No database lock
is held across these calls. This operation holds the captured set in memory and
locks all its rows in one transaction. Page size bounds each query, not total
memory or lock duration. Large-tenant throughput remains unmeasured.

## Rollout boundary

The index is migration 54, following the response and receiver histories.
Do not backfill earlier openings. Direct backend reservations with no receiver
and no index retain their existing path. A tracked receiver without a matching
registration cannot start via that path. A missing current table is an error.
Older recognized layouts are useful for migration fixtures and historical
reads. They do not establish mixed-writer compatibility.

Keep the Linux release on its approved schema until the host migration and
rollback checks cover the added histories. The downgrade takes an exclusive
lock at read committed and refuses to drop nonempty history, including closed
rows. Coordinate writers before the first tracked opening. Stopping a feature
does not undo a migration. See [recovery metrics](../operations/telemetry.md#member-session-recovery).

## Evidence

Use isolated PostgreSQL and Core NATS fixtures as in the
[receiver tests](member-receiver-stop.md#reproduce-on-synthetic-data).

```sh
dotnet test tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj \
  --filter 'FullyQualifiedName~.OrganizationPublicationWebTests.ConsumerIndex|FullyQualifiedName~.OrganizationPublicationWebTests.ConsumerSnapshot|FullyQualifiedName~.OrganizationPublicationWebTests.ConsumerDispatch|FullyQualifiedName~.SpaceMcp.MemberCatalogTests.'
```

- [Two Orleans silos](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ConsumerIndexCluster.cs)
  run in one process. The test verifies placement and registry reactivation
  while the reservation reply is held. Both employee withdrawal and session termination
  keep the old attempt out of backend admission. A fresh attempt reaches an
  admission double that records the attempt and denies it.
- [Snapshot tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ConsumerSnapshot.cs)
  cover concurrent closure on page two, rollback on a genuine error, independent
  consumers and a new approval during termination.
- [Dispatch tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ConsumerDispatch.cs)
  close the registration between the policy commit and the final lookup.
  [Migration tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ConsumerIndexMigration.cs)
  cover older openings, mismatched identities and downgrade ordering.

The [queued reply check](member-delivery.md#receiving-a-queued-employee-frame)
also observes owner removal on an existing connection. Recovery reads
[inter-node attempts](member-transfer-history.md) separately. The
[completion decision](member-invalidation-completion.md) requires both
registration closure and all related outcomes. Real client acceptance
remains open.
