# Measure retained action history for one organization

Use this report to compare the logical size of request history at two
points in time. For a single outstanding operation, use the
[recovery inventory](member-action-recovery.md).

## Collect one snapshot

For SaaS and self-hosted installations, use an existing authorized read-only
PostgreSQL connection. Confirm the organization UUID, database and writer
versions with the operator. The tables must be in the public schema with
migrations through `20261226153000_AddMemberActionHttpOutputs`. Older writers
can leave incomplete evidence. If the versions, organization or chain of
records are in doubt, stop and investigate before using these figures.

From the corresponding repository checkout, start a fresh session with
the usual approved connection settings. Keep the session and its output
private. The database role can read underlying fields beyond this report.
The organization filter does not grant or restrict database access.

```sh
PSQL_HISTORY=/dev/null psql -X -w -q --csv -v ON_ERROR_STOP=1
```

In that session, supply only the authorized UUID at the prompt.

```sql
\prompt 'Organization UUID ' organization_id
\i operations/employee/action-history-size.sql
\q
```

The [script](../../operations/employee/action-history-size.sql) runs one
statement in a read-only transaction. A two-second lock timeout, 30-second
statement timeout, malformed input or other error invalidates the result.
A nil UUID or unknown organization without matching history returns no
data row. A known organization with no matching records returns zeros.
When `organization_present` is false, only the original approval history
identifies the organization. Verify that history before attributing costs.

## Interpret the row

At `as_of` (UTC), each pair counts retained rows and their logical field bytes.

| Count | Bytes | Included records |
| --- | --- | --- |
| `starts` | `start_bytes` | One per original action attempt, including pending, skipped and uncertain starts, even without an output |
| `outputs` | `output_bytes` | One per recorded local, publication, receiver or HTTP stage |
| `transfers` | `transfer_bytes` | The transfer linked to the original start and publication reservations |
| `http_writes` | `http_write_bytes` | The HTTP write on the original opening for that stage's reservation, including unconfirmed writes |
| `other_http_writes` | `other_http_write_bytes` | All other retained HTTP writes on the organization's original openings, including openings with no action starts |

The query follows the original request, grant and retained opening even
after revocation or a new approval. It excludes ordinary transfers.
One action can have several stages. A write record alone proves neither
a successful return nor receipt by an application.

An opening can record initialization, an ordinary reply or a refusal even
when no new action starts. These writes have no matching HTTP action
reservation on that opening. The last two columns count them separately.
The records do not identify which were refusals. A flat start count can
therefore coincide with growing storage. Check both sets of writes before
estimating headroom.

In the [registered HTTP rehearsal](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpOrder.Capacity.cs),
one synthetic organization reaches its ceiling after one successful start.
Two batches of four refusals add eight confirmed ordinary writes. The
original start and its outputs stay intact. A colleague using the same client
has a separate opening. Each read adds one confirmed write to that opening.
Withdrawing the first member's assignment adds none. The test compares the
colleague's retained writes field by field, including their timestamps.
Another organization sharing the database receives its own reply before,
between and after the batches.
Each reply increases only that organization's ordinary write count and bytes.
The test knows which requests it sent. Production totals alone cannot
attribute an increase to refusals or establish a sustained request rate.

A [separate test with two applications](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpOrder.PeerApp.cs)
uses two client registrations for one account. It checks the second application's
initial write both while the first application has no grant and after reapproval.

The first ten columns retain their earlier meaning and order. Readers that
expect a fixed column count must accept two additional columns. Use the
first four byte columns for the action history alone. Add
`other_http_write_bytes` for the broader estimate. Subtract the earlier total
from the later one for the same organization, database, schema and report
version. Divide by elapsed time to estimate net growth over that interval.
Rows can change size when a timestamp or confirmation arrives even if the
count stays constant. A negative delta or a gap in evidence needs review.
Keep the snapshots with the authorized case, outside logs and metric labels.

The ordinary response ledger identifies a retained attempt by the pair
`(Handle, AttemptId)`. The [persistence rehearsal](../../tests/Korat.Persistence.Tests/MemberActionHistorySizeTests.cs)
checks that a conflicting insert for the same pair leaves the count and
logical bytes intact. The first confirmation contributes eight bytes for
`ConfirmedAt` without adding a row. A repeated guarded confirmation affects
zero rows and preserves that first timestamp. The same attempt ID on a
different organization's opening has its own count and confirmation. These
are observations of receipt storage only. They do not require or authorize
repeating the original business operation or sending a response again.

A zero ordinary write count reports zero matching retained rows. An opening
with a coverage marker and no attempts and an older opening without a
coverage marker both contribute zero to these totals. Check the
[recovery evidence](../architecture/member-response-history.md)
for the opening to distinguish `NoWrites` from `Unknown`.

The estimate sums text octets and fixed-width scalar values. Nulls contribute
zero. This excludes table overhead, indexes, dead tuples, replication,
backups, shared opening records, cleanup history and the owner audit.
Measure physical capacity separately. The query traverses matching history
and can become expensive. Use it for scoped checks, never on the request path.

This report sets no retention limit. Preserve original decisions, duplicate
protection, cleanup evidence and audit records. No count or size here
authorizes deletion, compaction, another invocation or release of a pending
operation. The [separate start ceiling](member-action-start-capacity.md)
limits the number of starts when configured. Recovery across application
versions remains open in [#349](https://github.com/korat-ai/mcp-hub/issues/349).
