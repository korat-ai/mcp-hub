# Member action recovery inventory

Use this procedure for an approved support case concerning one employee's
original activation. SaaS support and self-hosted operators follow the same
procedure using their existing authorized database access. Restrict the
result to personnel authorized for that organization and case.
For growth across all approvals in one organization, use the
[action history size report](member-action-history-size.md).
For a configured ceiling and the effect on rollback, see
[retained action starts](member-action-start-capacity.md).

## Collect a snapshot

1. From the authorized case records, match the affected organization and
   original activation to the decision and its grant. Use identifiers from
   that decision, including after a version change or replacement approval.
   Stop if the mapping is missing or disputed. Never guess or enumerate IDs.
2. Confirm the installation, deployed writer versions and applied schema with
   the responsible operator. The inventory requires the schema through
   `20261226115818_AddMemberActionTransfers`, including the Stage column.
   Interpret HTTP output coverage only for writers and receivers upgraded
   through `20261226153000_AddMemberActionHttpOutputs`.
3. From the matching repository checkout, use a dedicated terminal and the
   installation's approved read-only PostgreSQL connection. Disable local
   psql history and keep the session private. Use the existing access and
   credential procedure. If unavailable, refer the case to the authorized operator.

   ```sh
   PSQL_HISTORY=/dev/null psql -X -v ON_ERROR_STOP=1
   ```

   Set both variables to the verified case UUIDs in that psql session and run
   the [inventory script](../../operations/employee/action-inventory.sql).
   The following placeholders require substitution before execution.

   ```text
   \set organization_id 'CASE_ORGANIZATION_UUID'
   \set activation_id 'CASE_ACTIVATION_UUID'
   \i operations/employee/action-inventory.sql
   \q
   ```

   The script performs one read-only transaction with a two-second lock
   timeout, a thirty-second statement timeout and rollback. Stop and exit
   the session on any error. Keep identifiers, counts and dates in the
   restricted support case. Avoid copying results or identifiers into logs,
   metric labels, dashboards or general chat. If query or terminal recording
   would disclose the metadata outside the authorized case, stop.

## Interpret the 28 fields

The inventory follows retained original handle and session records across
activation version changes. Zero rows means the exact target did not match
the retained request, original activation and grant. A matched row with zero
counts indicates no corresponding action records were found in this snapshot.
Keep unknown targets and absent history distinct.

| Fields | Meaning |
| --- | --- |
| `as_of`, `grant_id`, `ended` | Database statement time in UTC, original grant and whether revocation or activation/path expiry is recorded. Both live and ended require independent access and completion checks. |
| `starts`, `pending_starts`, `started_starts`, `skipped_starts`, `uncertain_starts` | Total and recorded start states. Pending has no finish. Started records start settlement. Skipped records a known skip. Uncertain records an unresolved start outcome even after the start reservation has settled. |
| `outputs`, `pending_outputs`, `invoked_outputs`, `returned_outputs`, `skipped_outputs`, `uncertain_outputs` | Totals by state across output stages. One start may have several stages. Invocation lacks a recorded return, skip records a proven skip, and uncertain leaves the outcome unresolved. |
| `open_local`, `open_publication`, `open_receiver`, `open_http`, `open_stages` | Counts of unfinished output records by stage and grouped open stage/state counts, with each group's oldest reservation time. Publication concerns the remote transport, receiver the receiving callback, local the local callback, and HTTP the final response writer. |
| `oldest_pending_start_at`, `oldest_open_output_at`, `oldest_unconfirmed_http_at` | Oldest reservation for the respective outstanding group. Calculate age relative to `as_of`. Null means no matching reservation in that group. Aging alone supplies no completion evidence. |
| `http_returned_unconfirmed`, `http_confirmed`, `http_unconfirmed`, `http_skipped` | Returned HTTP outputs lacking their original write confirmation, confirmed writes, all HTTP outputs without matched confirmation (including skips), and HTTP skips respectively. An unconfirmed return has observed return evidence. A skip has distinct skip evidence, and uncertain has unresolved invocation evidence. Even a confirmed HTTP write cannot prove client receipt. |
| `edit_held`, `removal_held` | Pending start or pending output holds the edit check. Pending start or any unfinished output holds the removal check. |

The hold flags reflect the two checks used in the action policy and observation
change paths and in invalidation completion. Clearing a hold can leave
an uncertain start or a returned HTTP output with unconfirmed write.
Each may still require separate evidence. These flags cover stored start and
output obligations only. They confer no authority to edit, admit a call,
declare withdrawal complete or close an incident.

## Check whether publication returned for the same receiver

A returned publication and an open receiver in the main inventory can belong
to different requests on the same session. For an approved case with an
open receiver, use the optional [receiver report](../../operations/employee/action-receiver-inventory.sql)
to check the link. It requires existing read access to `MemberTransferAttempts`
in addition to the inventory tables. If unavailable, refer the case to the
authorized operator.

Follow [Collect a snapshot](#collect-a-snapshot) with the same verified
organization and original activation. Before `\q`, run the following in
that private psql session.

```text
\i operations/employee/action-receiver-inventory.sql
```

This read-only statement takes its own snapshot. The two reports can
observe different moments. Interpret all four fields together.

- `as_of` gives the statement time in UTC.
- `open_invoked_receivers` counts receiver callbacks that began and still
  have no recorded finish. Pending and uncertain outputs remain visible
  separately in the main inventory.
- `matched_receivers` counts the subset with a returned publication and a
  claimed, unfinished transfer for the same start, route and reply.
- `oldest_matched_invoked_at` gives the earliest recorded invocation time
  in that subset. The callback may have started earlier. Compare it with
  this report's `as_of`. It is null for zero matches.

No row means the original case could not be matched. Zero matches do not
clear a hold. A match can describe a callback still running or one whose
outcome is unknown after interruption. It proves neither a crash nor receipt
by the employee. Preserve the original decision and follow the escalation
steps below. Never replay the action or its reply to test delivery.

## Age a claimed transfer that has no completion record

For a case with an outstanding transfer, run the
[transfer inventory](../../operations/employee/action-transfer-inventory.sql)
in the same private psql session before `\q`. Keep the verified organization
and original activation, including after revocation. This requires the same
read permissions as the receiver inventory. If unavailable, escalate.

```text
\i operations/employee/action-transfer-inventory.sql
```

The seven fields share one snapshot. Compare times within this report.
Other reports can observe a different moment.

- `open_claimed_transfers` counts unfinished restricted action transfers
  claimed for this approval. It excludes reservations without a claim,
  ordinary messages and finished transfers.
- `oldest_claimed_at` is the earliest claim in that set. Subtract it from
  this statement's `as_of` (UTC) to estimate the oldest wait. A reservation
  can predate the claim. When that transfer finishes, the next oldest
  remaining claim sets the age. An empty set has a null date. Escalate
  if the displayed minimum is later than the snapshot. A single minimum
  cannot reveal clock discrepancies in every other row.
- `invoked_receivers` and `oldest_receiver_invoked_at` cover recorded
  invocations without a recorded return. `returned_receivers` and
  `oldest_receiver_returned_at` cover recorded returns, including explicit
  declines. Each date is the earliest in its own group. Subtracting them
  cannot measure callback duration.

Both groups require a returned publication for the same start,
publication reservation and reply. An open claim can have neither
date, even if a receiver returned before the publication did. No row means the original case could not be
matched. Zero claims leave the other removal checks in force.

A missing completion can persist after the receiver drains. Treat delivery
as unknown even when a return is recorded. Preserve the evidence and
escalate. Never replay the action or its reply, or mark removal complete
on the basis of a snapshot or elapsed time.

## Stop and escalate

- On missing target, missing schema, unknown writer version, timeout, or
  inconsistent history, preserve the case and escalate to the installation's
  recovery owner. On pending, invoked, uncertain or unconfirmed work, capture
  the snapshot and affected stage, case time, application version and schema.
  Include the age of the oldest outstanding record where available.
- Let the installed recovery worker continue under its existing configuration.
  Keep the original access decision in force. Never repeat the tool call,
  publication, callback or HTTP write to resolve ambiguous history. Avoid
  manual database modifications, forced settlement or deletion.
- Obtain the corresponding authoritative application result and audit
  confirmation before closing a withdrawal case. Completion requires the
  original revoked activation and its grant, closed registration, resolved
  response and transfer histories, and the required receiver and backend stop
  evidence. The recovery transaction records `InvalidationCompletedAt`,
  completion audit and queue completion together. A later snapshot can show
  that holds have cleared. An edit case requires a verified committed decision
  for the intended revision. Escalate missing confirmation even with no holds.
- Preserve unresolved records on upgrade or rollback. Mixed writers can leave
  coverage gaps. Treat a zero HTTP count before HTTP coverage as unknown
  and do not downgrade across retained HTTP or remote action history.
  See [changing versions](#changing-versions-while-requests-are-outstanding)
  before reverting a writer. Emergency recovery and client receipt require
  separate verification.

## Changing versions while requests are outstanding

Use the same checks for a hosted deployment and a self-managed installation.
A service rollback and a schema downgrade have different consequences.

1. **Before the change**, record the running application and schema versions
   for each writer and receiver. Capture the approved case snapshot above.
   Preserve original decision receipts, audit evidence, outstanding starts,
   write confirmations and transfer history. Keep a tested recovery point
   that also covers the owner's connection settings and session records.
2. **During the change**, keep restricted admission closed. Drain affected
   writers and retain compatible recovery workers. An ordinary response from
   an older writer can finish without proving that a restricted action
   returned. Never use that response or an empty pre-coverage count to
   release a pending action. If a writer cannot preserve the original
   identities and decisions, keep it out of this path.
3. **If the application must go back**, keep the additive schema. Verify
   that the target application honors the recorded owner choices and
   understands the retained history. If either check is inconclusive,
   keep admission closed and repair forward. Never retry the business call.
4. **After any interrupted or refused change**, check the actual applied
   migrations, both connection settings, and the original grant from a
   fresh connection. Compare the decision receipts, audit and outstanding
   work with the pre-change evidence before resuming. Investigate missing
   settings against the recovery point. Adding a missing column again
   creates default values and cannot recover the owner's choice.

### Before resuming from a restored database

Keep admission closed until the recovery owner can account for every start,
decision and outstanding receipt through the point when the writers stopped.
A [restored copy](../architecture/member-opening-history.md) can have a valid
audit chain and still be too old. For example, a request accepted after the
snapshot could look new to the restored worker. Replaying it could run the
action twice. Compare the recovered records with independent evidence of the
last committed work. Escalate any gap. Never retry a call to test a restore.

A [single-database dump](https://www.postgresql.org/docs/16/app-pgdump.html)
does not include cluster roles. Have the installation operator verify that
the required roles exist on the destination and that the report reader has
only its approved access. Check the effective permissions before using the
inventory, even when the database privileges were restored.

### Rehearse a change of worker version

The pull request check `recovery_versions` builds two disposable test
workers from source. To repeat it on Linux, use the candidate checkout,
its .NET SDK, Git, Python 3 and PostgreSQL 16 binaries as a regular user.
Use a fresh sibling directory for the pinned revision. The runner refuses
an existing modified checkout, including untracked and ignored files.

```sh
git worktree add --detach ../previous 45ceec5e29b020c868af1285edc4b509d73baad7
python3 -B tests/release/check_employee_versions.py --previous ../previous --postgres-bin /usr/lib/postgresql/16/bin
git worktree remove ../previous
```

Each direction gets a fresh private PostgreSQL cluster. The first worker
exits before its replacement starts. A pending action must still need
confirmation. A skipped action must complete its withdrawal exactly once.
Both outcomes must hold with an unclaimed task and after a held claim
expires. The check matches each launch to its source revision, compares
the queue and schedule across the migration, and verifies that the audit
chain retains every original event. Both directions must report success.

The third test uses a separate database and a pending action. The candidate
saves a checkpoint and releases its claim. The previous worker then claims
the same withdrawal. The test holds its confirmation write while the
candidate tries to save a late decision under the earlier claim. PostgreSQL
must show both writes waiting in the same chain before the test releases
the first write. Two consecutive saves cannot pass this check.

The previous worker must record that confirmation is still needed. The
test checks that the observation, progress and schedule rows still belong
to the transaction seen waiting. The late save must fail before the first
claim's original deadline, with the action still pending, one start counted,
no action output and the owner's audit history unchanged.
The runner requires a separate test result and matching process versions
for this case as well as the eight handover cases above.

Only forward migrations run. Returning to an older worker keeps the
candidate schema. This exercise does not certify a schema downgrade,
simultaneous mixed-version servers, installed clients or a deployed release.

### Rehearse a logical restore

The same command also runs six cases on the candidate version, using
`pg_dump` and [`pg_restore`](https://www.postgresql.org/docs/16/app-pgrestore.html)
from the PostgreSQL 16 binary directory. In four cases the employee withdraws
an approved request. In the other two the owner revokes that approval.
Both paths leave the request in the same state, `withdrawn`. Check the actor
and action in the request history, who revoked the grant, and the reason
recorded against the activation. The test takes each snapshot **after the
last start and removal**, once the original worker has exited and writes have stopped.
It discards the source cluster before restoring to a fresh private cluster.

If the supervisor stops during a case, look for the case name beside
`PrepareWithdrawalRestore` or `ResumeRestoredWithdrawal`. For example,
`pending` identifies an employee withdrawal awaiting confirmation.
A child failure can instead identify the worker step and source line.
These labels locate the failed check. They give no evidence that recovery completed.

Before recovery the test compares the original request, grant, start,
withdrawal, queue, schedule, handles, receiver confirmations, HTTP execution
records and audit history. It checks the audit chain again after recovery.
The original events and receiver confirmations must stay unchanged in every case.

- If the original worker did not confirm whether it ran the action, the
  removal must still need confirmation. No completion event may appear.
- If the worker recorded that it skipped the action, recovery must finish
  the removal and add exactly one completion event.

The employee withdrawal runs both ways with an outstanding claim on the recovery
queue. After the worker exits, the source database must still show time left
on the claim. The restored record must retain its ID and original deadline.
The transfer itself can take longer than the lease. The replacement waits
for PostgreSQL to reach the stored deadline if needed. Before taking over,
it checks that the expired claim can no longer save progress, record a
decision or complete the withdrawal. Each case requires a separate result
for those checks. No business action is retried. The restart and version
handover tests separately check that a worker cannot take over early.

This checks a stopped test installation with synthetic data. It cannot
detect writes missing from an older backup or prove safe recovery during
ongoing writes. Role provisioning and an owner revoking access during a
mixed-version rollout are outside this test.

### What a refusal protects

A multi-step downgrade can commit an earlier step before a later refusal.
The updated reverse step of `20261227134743_AddEncryptedConnections`
takes exclusive locks on both tables and checks current committed data
before removing either column. It refuses with `EncryptedConnectionHistory`
when a server requires protected connections, any retained session records
one, or the transaction does not use read committed isolation. A historical
session counts even after it ends. Do not clear these records to force a change.

When both flags contain only defaults, this step can complete. A following
step can still refuse with `MemberActionHttpHistory`. Never infer that the
entire schema is unchanged from that error. Older executables and previously
generated SQL lack the new protection. A script runner must stop on the first
error and keep each schema change and its migration history update in the
same transaction.

The [PostgreSQL rehearsal](../../tests/Korat.Persistence.Tests/MemberCombinedRollbackTests.cs)
checks earlier-format writes, owner decision receipts, request identity,
a pending HTTP output and both flag columns across this boundary. It also
checks concurrent changes and a stale snapshot. It does not run two
released application versions or verify audit restoration. Those remain
separate acceptance checks alongside the per-organization storage budget.
