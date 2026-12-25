# How a Space owner reads removal history

After Marina removes Anna from Payments, she can reopen the removal and see what happened to each approval issued under that assignment. Anna can receive a new invitation while the Hub is still checking the old one. Each removal keeps its original assignment ID. The existing worker makes the [completion decision](member-invalidation-completion.md).

## Owner and scope

Two authenticated GETs serve the account page. Both require `accountId`, `organizationId` and `spaceId`. Each accepts an optional opaque `after` cursor.

| Route under `/api/organization-sharing/removals` | Response |
| --- | --- |
| `/{bindingId}` | A page of removed assignments and cancelled invitations, with counts and the overall status for each. |
| `/{bindingId}/{assignmentId}` | The same complete summary for one removal and a page of its original issuances. |

Use the [sharing route's SSO proof and private, no-store response](../../apps/Korat.Cloud/Web/Spaces/OrganizationSharingEndpoints.cs). The account parameter guards stale tabs. For every page, verify the signed-in account and login, selected organization and Space, original active binding, sole current Space owner, current administrator generation and administration epoch in a consistent database read. Recheck time-limited proof before returning. A former owner, a new owner, another member and a manager with only reset privileges cannot read this history. A detached binding stays inaccessible after the Space is bound again. Scope the detail and cursor to the authorized selection. Use the same unavailable response for absent and inaccessible removals. A failed read must surface as a load failure.

## Which records count

Select closed invitations with a matching durable owner `revoke` receipt for the same binding, invitation and recipient. Both recipient decline and replacement of an expired invitation can also set `ClosedAt`. Report the effective closure from the invitation. It may be later than the action receipt when issuing hosts have different clocks. [Sharing writes](../../src/Korat.Persistence/EfOrganizationSharing.cs) and [invitation lifecycle](../../src/Korat.Persistence/EfOrganizationSharing.Invitations.cs)

For an accepted invitation, count each original activation once. Match its assignment and account to the original request, recipient login, generation and binding scope. Include previously retired approvals and multiple issuances for one service. A request awaiting activation contributes zero. Later request withdrawal changes the current request version. Client rotation, a new active grant or a new invitation can also change what appears in the live catalog. Using those live rows to select historical issuances would silently omit earlier work. Preserve the row and withhold labels when current display evidence is unavailable. Treat contradictory evidence about an issuance as incomplete. [Issuance](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Activation.cs) and [retirement](member-assignment-retirement.md)

Aggregate the full original set before paginating its detail. Count distinct services separately from issuances. Use a stable ordering with a unique tie-breaker on each route. The detail summary is recomputed against all issuances in that request's snapshot, so a pending item beyond the visible page still affects the result. Later reads may see a worker's new decision. [Pagination guidance](https://learn.microsoft.com/ef/core/querying/pagination)

| Summary status | Evidence |
| --- | --- |
| `cancelled` | The owner withdrew an unaccepted invitation. |
| `no_grants` | The owner closed an accepted assignment and its original issuance count is zero. |
| `incomplete` | A known history gap or inconsistent evidence affects an original issuance. |
| `pending` | One or more issuances await a final decision, with no known history gap. |
| `completed` | Every issuance in the nonempty set has a valid committed completion. Report the latest of those completion dates. |

Details show issue time, status, last check, optional completion date and a short reason. Keep the access closure, individual revocation and worker completion as distinct events. For member, service and client names, require a safe display label attributable to the original account and SSO link, the approved service revision in this Space, or the matching registered client version respectively. A changed definition, removed registration or unsafe name gets a localized generic label. Keep raw identifiers, URLs, login subjects, email addresses, response bodies and transport metadata off the screen and out of label fallbacks.

## What a worker can report

Schema 57 adds `MemberInvalidationObservations` for the latest nonterminal check per activation. Store the organization, actual database check timestamp and a bounded reason. A diagnosed history gap is `history`. An outstanding receipt is `confirmation`. A decision deadline is `timeout`. A check with no more precise conclusion is `checking`. Before the first check leave its time empty. Page reads, retries and cleanup-only passes create no observations.

Save an observation with the worker checkpoint only after verifying its original organization, activation and still-live claim under the checkpoint locks. A lost lease, cancelled operation or rolled-back save leaves the last committed observation intact. A pending observation can never authorize access or complete an issuance. A terminal row uses the activation's committed `InvalidationCompletedAt` and clears the displayed pending reason. The [completion transaction](member-invalidation-completion.md#commit-and-retries) remains the sole writer of that decision.

Keep a separate `HistoryIncomplete` flag when the worker establishes a gap. A later timeout can change the last reason while the gap remains. The first unresolved page can stop verification. Only a new complete decision can supersede an earlier gap. With the decision worker disabled there may be no observation at all. Enabling it still requires all of the [original retention and writer conditions](member-invalidation-completion.md).

## User journey

Before closing an assignment, compare the [recipient and Space](../operations/organization-sharing.md#choosing-the-right-person) in the list and confirmation dialog. Withdrawal of one [reviewed publication](../operations/reviewed-services.md) is a separate command with its own publication ID and pinned source version.

In [Account → Sharing](../../apps/Korat.App/src/account/SharingSpaceCard.tsx), a confirmed removal opens the history below the current assignments. Both lists use 20-row pages ordered by time and a unique key. The owner opens an assignment to see its original permissions. Fetch the summary and the visible detail page together, including on a return to a previous page. Appending details from older reads can display a pending row alongside a newer, completed summary. A refresh does not repeat the removal. Clear old rows when authority or scope changes.

After the server acknowledges the command with a direct 204, refresh the overview. Keep the original invitation ID in memory only for this view and its owner, organization, Space and binding. **Show result** opens the matching assignment under **Your selection**. If the list has not reached that record, read it through the scoped detail endpoint. Include it only once as more pages arrive. Recheck a failed lookup with a read. Never substitute the most recent entry, a name, an ordinal or a timestamp. Two records can have identical times and no visible name.

The marker identifies the owner’s choice. The summary cannot distinguish a first check from an ongoing check. Use “Final result pending” for both. In the details, show “No check result yet” for a pending issuance with no recorded observation. Show the last check time and reason once the worker records them. A disabled worker can leave this first state in place indefinitely.

“Hub finished checking access removal” refers to Hub’s checks of the original permissions. Say once in the expanded completed result that responses already sent may remain in the app. This result says nothing about what the employee saw or any later approval. Keep individual permission results separate from the overall status. Withhold the overall result if the completion date or issuance count is missing or the returned details contradict it. An empty or inconsistent completed page requires a fresh read.

The server counts an issuance only when the activation and request unambiguously link it to the closed assignment. Conflicting ownership makes the summary incomplete and hides the disputed details. A missing approval record for an otherwise attributable issuance preserves the row with unresolved status. A registration replacement invalidates its name even if the identifiers later match again.

## A second approval while a reply is still outstanding

In [the queued reply tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedRemoval.cs), the first write has already started. The next reply is waiting behind it. Compare the owner's list and detail with the original assignment and the worker's saved check while that write is held, after it returns or is interrupted, and again after a fresh approval.

- **Marina removed Anna from the Space.** The history retains the closed assignment and its original issuance. The pending detail shows the last committed check time and the reason for waiting. A new invitation and approval do not settle the old write. After a successful check, the completion time comes from that original activation. An interrupted write with no confirmation stays pending across retries.
- **Anna withdrew her request.** Membership stays in place. The owner's removal history stays empty. In [both request histories](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedRemovalAccounts.cs), match the withdrawn and newly approved requests by their distinct IDs for the same publication. Check the other employee's approval independently.
- **Marina revoked one approval.** The same membership and publication stay active. Both inboxes show the original request as withdrawn. Verify the actor in the audit log and the [owner command](member-connection.md#revoking-one-approval-as-owner) against the original version.

Run all three paths with direct and scheduled recovery, each with a finished and an interrupted write. The twelve cases use synthetic markers and signed-in test accounts. They verify the recorded decision, the withheld second marker, and delivery to the surviving and newly approved test receivers. What an installed employee app displays needs a separate check.

## Employee withdrawal

The existing service request inbox shows an optional `withdrawalCheck` on each
visible withdrawn request, including an approval revoked by its owner.
Read the original activation by unique request ID
in one batch in the inbox's repeatable-read transaction. Keep the existing
account, login, membership, registration and publication checks. For an
issuance, reconcile the original submission and the separate confirmation
against the same request. The two receipts must have distinct roles even
when they share a timestamp. A read never starts recovery. This projection
needs no new migration. On a database that has yet to apply
`AddMemberRemovalHistory`, preserve the inbox and omit the field. Recheck
availability once per snapshot containing visible withdrawals, including
after rollback. Missing storage on an already migrated database is an error.

| Value | Evidence for this request |
| --- | --- |
| `no_grants` | No activation consumed the request. An owner approval on its own issues no access. |
| `pending` | The original permission was revoked. Hub has no recorded completion or known gap yet. |
| `incomplete` | The activation, consent, grant or coverage cannot be reconciled, or a saved check reports missing history without a later completion. |
| `completed` | The matching revoked activation has a valid stored `InvalidationCompletedAt`. A worker observation, a closed session or a replacement approval alone cannot establish this. |

Both people can refresh and expand the original request. An absent field
means the result is unavailable. Keep prior responses in the app outside
this decision. Compare [both hosts and roles](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.WithdrawalCheck.cs)
with [the rendered request details](../../apps/Korat.App/tests/browser/catalog-search.mjs).

## Verification and rollout

The [migration](../../src/Korat.Persistence/Migrations/20261216115400_AddMemberRemovalHistory.cs) adds an empty observation table and lookup indexes. Plan for index creation on populated tables. A downgrade requires a read-committed transaction and an empty observation table under lock. Preserve a populated database and use a verified, compatible recovery procedure. The tests exercise [rollback under concurrent writes](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RemovalHistoryMigration.cs), [21 issuances in one assignment](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RemovalIssuances.Paging.cs) and [the sharing page](../../apps/Korat.App/tests/routes/account-sharing.test.tsx).

- Exercise both routes through the account session. Cover account switches, changed role or ownership, the same Space rebound to another organization, recipient decline, expiry, cancellation, no issuances and a returning employee. Check unavailable labels with independently changed account, service and client records.
- Put different states on opposite sides of a page boundary and issue twice for the same service. Compare every page's counts and status with the complete set of issued activations. Exercise the PostgreSQL worker through restart, lost claim, timeout, final decision and rollback. Verify a read or a disabled decision worker cannot manufacture a check.
- Upgrade a populated schema 56 with its triggers enabled. Preserve existing activations, completion dates and recovery jobs. Leave prior pending checks undated. Verify rollback on an empty observation table and preservation when it contains evidence, including a concurrent writer. Rehearse backup and restore with all original session and receipt history retained.
- Release the compatible server and UI together. Exercise refresh, failure and identity switches on desktop and mobile in RU, EN and ES. Production rollout still requires the separate schema 51 release, compatible hosts for 52–57, the two-server journey and a whole-branch review. A check of Hub history cannot establish receipt by the employee's device or termination of independent external work.
