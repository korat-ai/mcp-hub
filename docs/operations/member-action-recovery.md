# Member action recovery inventory

Use this procedure for an approved support case concerning one employee's
original activation. SaaS support and self-hosted operators follow the same
procedure using their existing authorized database access. Restrict the
result to personnel authorized for that organization and case.
For growth across all approvals in one organization, use the
[action history size report](member-action-history-size.md).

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
  Full mixed-version and rollback trials, retention policy, emergency recovery
  and client-side receipt verification remain separate work.
