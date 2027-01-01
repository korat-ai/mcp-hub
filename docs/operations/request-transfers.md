# Reading employee transfer counts for one HTTP service request

If an employee withdraws a request while a reply is waiting, the sender can
stop the reply before it reaches the other server. Alternatively, the
original receiver can claim it and decide to withhold it. Both outcomes can
have a withheld flag. The [read-only report](../../operations/employee/request-transfers.sql)
counts these outcomes for an approved HTTP service without credentials
(`anonymousHttp`), including after withdrawal.
Use it alongside the [transfer history](../architecture/member-transfer-history.md).

## Take one snapshot

For the [employee pilot](member-pilot.md), use the organization UUID for the
exercise and the **Request reference** from the employee's request details.
The publication, approval version and service name identify different things.
Verify the case with the authorized operator before running the query.
The database must include `20261216092700_AddMemberOpeningCoverage`.

Use an existing approved read-only PostgreSQL connection in a fresh private
terminal at the repository root. Keep inputs and results in the support case.
If the session or SQL text would be logged outside it, stop.

```sh
PSQL_HISTORY=/dev/null psql -X -v ON_ERROR_STOP=1
```

In that session, replace the two placeholders with the verified UUIDs.

```text
\set organization_id 'CASE_ORGANIZATION_UUID'
\set request_id 'CASE_REQUEST_UUID'
\i operations/employee/request-transfers.sql
\q
```

The query uses one snapshot with a two-second lock timeout and a thirty-second
statement timeout, then rolls back. On any error exit the session and leave the
result unknown.

## Read the result

- **No row.** No matching HTTP request, activation and original grant were found
  together. A pending request, for example, has no activation.
- **Zero openings or any incomplete opening.** All five outcome counts are
  null. The original opening and transfer counters must account
  for the recorded rows. Each ordinary attempt needs a matching receiver,
  backend definition and binding, session, connection and receipt. A missing
  issuance counter also makes later openings incomplete. A sealed receipt
  and an ended session still describe the original connection.
- **Covered openings.** Read the five counts as of the UTC `as_of` time.
  Five zeros are possible. A direct reply on one server leaves no remote
  transfer here. On schemas with restricted actions, those attempts contribute
  to the saved counter check only.

| Column | Recorded observation |
| --- | --- |
| `reserved_unclaimed` | A reservation still has no recorded claim or finish. |
| `claimed_unfinished` | The receiver claimed the frame. The final outcome is unknown. |
| `sender_stopped` | The sender finished without a claim, before transport. |
| `receiver_withheld` | The receiver claimed and withheld the frame before writing. |
| `writer_returned` | The receiver's application callback returned normally. Device receipt is unknown. |

The report reads historical records. It does not re-evaluate permissions,
verify the approval stamp or decide that a withdrawal has completed.
For a new approval, take a separate snapshot with its new request reference.
Counts span all openings of the selected request and include notifications
and errors. Totals alone cannot identify a particular document, prove queue
order or establish that the next message arrived. Never resend a call to
resolve an uncertain result. For the pilot, separately match the source read
to the observed handoff and record what the installed client displayed.
If that link is missing, leave the delivery check open.
