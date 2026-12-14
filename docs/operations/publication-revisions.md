# Source revisions for organization review

[Issue #22](https://github.com/korat-ai/mcp-hub/issues/22) requires a new approval
when a service is replaced. A digest can match again after an edit and a revert.
The PostgreSQL row now also carries a database-issued UUID. Compare it for
equality only. Order and elapsed time cannot be inferred from it.

## What changes the revision

Migration `20261214072747_AddPublicationSourceRevision` adds an EF shadow
property and a [PostgreSQL row trigger](https://www.postgresql.org/docs/16/plpgsql-trigger.html).
The database generates the UUID even for writers that do not know the new
column. The existing personal grant digest and runtime policy remain unchanged.

| Event | Review input |
|---|---|
| Existing row at upgrade, insertion or recreation under the same ID | Fresh revision |
| Change to ID, Space, publisher node, display name, transport, command, arguments, URL, auth mode or header | Fresh revision, including when values are restored |
| Disable, retirement, re-enable, reassertion or other status change | Fresh revision for each transition |
| Changed encrypted credential or OAuth document | Fresh revision |
| Heartbeat, timestamps, previous-definition fields, masked hint or an identical write | Same revision |

**OAuth limitation.** A normal refresh in
[HttpMcpProxyGrain](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.cs)
can change the ciphertext for an unchanged user. This version conservatively
invalidates the review input in that case. Before turning on shared OAuth
publications, introduce an independently verified upstream principal binding
and verify continuity across refresh, account replacement and reauthorization.
A hint or the endpoint name is insufficient. The UUID alone also says nothing
about executable contents or the HTTP service's behavior.

## Contract for the review service

1. Resolve the current Space and publisher through authenticated authority.
   Use `PublicationSourceReader.ReadAsync` to read the active, asserted row and
   its revision together. It returns no source for the wrong Space, unsupported
   provider, absent row or missing revision. A database error must stop review.
   The returned server is a policy projection with private definition fields.
   Never serialize, log, persist it back via upsert or expose it in the catalog.
2. Pass that revision into the definition revision of the
   [review policy](https://github.com/korat-ai/mcp-hub/pull/34). Bind the
   separately verified publisher, identity, scoped roles, audience and policy.
3. While deciding, use `ReadForDecisionAsync` in the **same explicit transaction**
   as the decision write, supplying the original expected revision. A missing
   match requires a fresh review. The [row lock](https://www.postgresql.org/docs/16/explicit-locking.html#LOCKING-ROWS)
   protects this source through commit. Independently fence the candidate,
   memberships, role grants and assignments. Persist the decision and audit
   intent atomically. Retry the whole operation after a serialization failure.
4. Read afresh on discovery, dispatch and delivery. A matching revision
   cannot grant access by itself. Runtime enforcement and durable approval
   storage are still pending.

## Deployment and rollback

Use the [EF migration](https://learn.microsoft.com/en-us/ef/core/modeling/generated-properties)
before deploying readers. The backfill updates all existing server rows in the
migration transaction. Rehearse lock duration, write volume and rollback on
a representative copy before scheduling an upgrade. The schema owner needs
permission to install the function and trigger. An installation initialized
only with `EnsureCreated` has no revision generator. Do not enable review
there. Verify migration history and trigger health after a restore.

Before downgrading, disable organization review and access dependent on it,
drain new readers and archive related decisions. Run the compatible previous
application before dropping the column. Rolling back removes the trigger,
function and revision column. Upgrading again generates fresh revisions for
every remaining row. Reconcile pending reviews and authorization after a
database restore, since a restored backup also restores its old UUIDs.

Run from a development checkout with Testcontainers or a temporary PostgreSQL 16
admin connection in `KORAT_TEST_POSTGRES`. Each case uses a new database.

```sh
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~PublicationSourceRevisionTests|FullyQualifiedName~PublicationRevisionMigrationTests'
```

The cases cover repository writes, direct updates, every column in the migrated
table, transaction locking, old definitions, upgrade, downgrade and re-upgrade.
They do not establish approval persistence, principal continuity or live calls.
