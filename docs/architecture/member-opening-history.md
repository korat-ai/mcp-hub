# Was the employee approval ever used to open a connection?

When Anna leaves a shared service, Marina needs to know whether there is
any old work to finish. A lookup that returns no rows is ambiguous for
earlier approvals. The Hub needs evidence that it recorded every opening
from the start. An opening here is a committed reservation. A reservation
can precede any actual connection, backend session or read.

## Evidence at issuance

[Migration 56](../../src/Korat.Persistence/Migrations/20261216092700_AddMemberOpeningCoverage.cs)
adds one row per new employee activation. The activation insert records
its original version, grant and a zero handle count in the same transaction.
The composite foreign key keeps that grant attached to that activation.
Retirement rotates the live version, leaving the original version available
for verification. Issuance must precede the first opening in a separate SQL
statement. Existing activations receive no row, including on their next use.

Each successful insert into `MemberHandleIntents` advances the associated
counter by one. A rolled-back reservation, a duplicate that inserts nothing
and additional backend children leave the count unchanged. Concurrent
openings can contend on this one row. The [normal writer](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Opening.cs)
retries serialization conflicts. The count records attempted openings even
when the caller loses the commit response. It says nothing about device
receipt. Ordinary direct edits, deletion and truncation are rejected by the
database. These checks assume the installed schema and trusted schema owners.

## What the two people can see before withdrawal

In the [inbox](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.RequestInbox.cs)
the employee and the Space owner already see the confirmation of the
same request. If Hub has also reserved an opening under that approval,
the response can include `connectionAttemptRecorded: true`. This records
an attempt at some point during the approval. Reconnecting the same app
does not reset it. The signal carries no times, counts, credentials or
connection identifiers. An absent field is inconclusive.

The [lookup](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.RequestAttempts.cs)
uses the inbox's repeatable-read snapshot. It starts with visible,
confirmed approvals within this installation's pilot. It matches the
original submission and confirmation, assignment, active grant, employee
and registered application. It rebuilds each approved binding and pairs
the activation with its own expected stamp in a single batch. A positive
result requires a committed opening with that stamp, grant, consumer and
activation version between issuance and the snapshot cutoff. The lookup
reads no list of handles into the application. A count, a session for the
same service or an opening for another approval is insufficient.

The inbox rechecks the request and path deadlines before returning this
signal. A later change requires a fresh read. The UI hides it during a
refresh, at the request deadline or when the decision is no longer confirmed.
Older clients can ignore the optional field. Older servers omit it. On a
schema that predates opening records, the field stays absent. A missing
table after its migration remains a storage error.

The [two-host test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ConnectionAttempt.cs)
separates confirmation, code exchange, opening, withdrawal and reissue.
It checks two employees on the same service, including mismatched opening
records and a deadline passing before the expiry worker runs.

## Checking a retired approval

At the end of a session scan the [worker](../../apps/Korat.Cloud/Mcp/Space/MemberSessionInvalidation.cs)
checks the grant once, including when the session scan found no rows. The
[reader](../../apps/Korat.Cloud/Mcp/Space/MemberOpeningRecovery.History.cs)
uses a fresh repeatable-read transaction. It verifies the original employee,
assignment, service, reviewed publication and grant. It compares the counter
with the total number of parent handles and the subset matching the original
version, stamp, employee client and time window. It checks every session of
the grant, including terminal sessions. It also checks the reverse mapping
and backend reservations that have no session yet. A new invitation cannot
supply missing evidence for the old one.

| Observation | Meaning |
| --- | --- |
| `no_openings` | Retired approval with verified coverage from issuance, zero handles and no conflicting session. |
| `recorded` | Retired approval with matching positive totals and corroborated associations. Individual work can still be pending. |
| `awaiting_retirement` | The assignment has closed and the evidence matches, but the original approval has yet to retire. |
| `unknown` | Missing history, conflicting evidence or an interrupted measurement. |

An enabled recovery worker [retires a matching approval](member-assignment-retirement.md)
before it reads the first page. A reader running between the owner's action
and that transaction can still see `awaiting_retirement`.

Previously issued approvals can still have individual openings cleaned up.
They cannot acquire a known zero by an upgrade or a later successful pass.
A missing table is tolerated only on the known earlier recovery schemas.
A missing table on schema 56 fails the read.

The check scans the history of one approval. Work per scan grows with that
history. Before starting, the worker moves its cursor to the first opening.
If the page or database budget expires, a saved cursor lets cleanup proceed
even if every count times out. The worker reports [one observation per saved
grant scan](../operations/telemetry.md). Cancellation by the caller or a lost
claim cannot publish an observation for the abandoned page.

## From counts to completion

A summary is an observation in one snapshot.
It cannot establish the end of [remote replies](member-transfer-history.md)
or local transport work. The [completion decision](member-invalidation-completion.md)
verifies retirement of the original grant, then checks all pages and every
outstanding obligation. It rechecks the claim in the transaction recording
the single outcome. Repeated observations
and a completed pass cannot substitute for this decision. Large-organization
throughput and the cost of repeated full-grant scans remain unmeasured.

## Reproduce on synthetic data

Use the [isolated PostgreSQL and NATS setup](member-receiver-stop.md#reproduce-on-synthetic-data).
Verify that each selected suite ran with zero skips.

```sh
dotnet test tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj \
  --filter 'FullyQualifiedName~.OrganizationPublicationWebTests.Opening|FullyQualifiedName~.OrganizationPublicationWebTests.ServiceOpening|FullyQualifiedName~.OrganizationPublicationWebTests.TransferRecovery'
dotnet test tests/Korat.Persistence.Tests/Korat.Persistence.Tests.csproj \
  --filter 'FullyQualifiedName~.MemberActivationStorageTests.Opening'
```

- [Issuance and upgrade](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.OpeningCoverageMigration.cs)
  cover old approvals, rollbacks, duplicate and concurrent inserts.
- [Reservation ordering](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceOpeningOrder.cs)
  holds one ordinary opening open against a second or a withdrawal.
- [Recovery](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.OpeningEvidence.cs)
  covers unused approvals, old data, removal and reinvitation, repeated
  measurement deadlines and disagreements in both directions.

## Release boundary

Single-host startup can migrate even with employee entry disabled. Keep
the schema-51 release separate. Review host checks, backup, coordinated
writer versions and restoration for schemas 52 through 56 before switching.
Stop writers and use the reviewed migrator at read committed for an empty
downgrade. Even one covered approval with a zero count prevents dropping this
table. Earlier migrations retain their own downgrade restrictions. A restored
backup is a separate recovery path with its own data freshness requirements.
