# When an employee's access removal has finished

Marina removes Anna from a Space. New work under the old approval must stop
immediately. A response admitted earlier can still finish. Each removed
approval needs its own result, even if Anna is invited back before that
response returns. Boris's work must continue.

This is the server-side decision for [the employee pilot](https://github.com/korat-ai/mcp-hub/issues/21).
A completion timestamp describes work accounted for by this Hub. Clients can
keep data already received. The Hub cannot tell whether Anna read a reply,
whether a queued packet still exists or whether an external service stopped
work after accepting an HTTP request.

## Scope and prerequisites

- Completion is off by default. The [hosted service](../../apps/Korat.Cloud/Maintenance/MemberInvalidationService.cs)
  must be registered with `Organizations__MemberRecoveryEnabled=true`.
  An isolated compatible deployment also needs
  `Organizations__MemberCompletionEnabled=true` and a restart. Disabling
  completion leaves cleanup running and preserves all recorded results.
- This code adds no migration. Use schema 56 with compatible writers on every
  node. Set `Organizations__MemberHttpCoverageEnabled=true` at admission for a known
  zero or count all executions. Older activations without original coverage
  stay pending. Old admissions cannot gain coverage by changing configuration.
- Retain the original sessions and all related evidence together. The normal
  writers [admit an employee session and its receipt together](../../src/Korat.Persistence/EfMetadataRepository.SessionState.cs).
  They seal the receipt when the session ends and keep the session. The
  database does not independently prevent removal of a session. Deleting an
  admitted session without other surviving evidence can make its sealed
  receipt indistinguishable from a prevented admission. Do not enable this
  decision with session pruning, partial restores or incompatible writers.
  Before supporting those deployments, record an immutable admission outcome
  or enforce retention at the database boundary. Leave ambiguous history open.
- Keep the schema 51 rollout separate. Releases covering migrations 52–57
  still need host readiness, a coordinated upgrade, a verified backup and a
  restoration rehearsal. This change switches no deployment settings.

## Decision

1. The [runner](../../apps/Korat.Cloud/Mcp/Space/MemberInvalidationRunner.cs)
   handles [assignment retirement](member-assignment-retirement.md) first.
   Cleanup advances through the registry, session and opening pages. It can
   wait for peers outside the decision transaction.
2. At the end of a pass, start a **new serializable transaction**. The
   [writer](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.InvalidationCompletion.cs)
   verifies the unexpired claim, original organization, approval and grant.
   The grant and activation must have the same revocation time. Recheck
   the [original links and counts](member-opening-history.md), including
   sessions missing an opening and openings pointing at conflicting sessions.
3. A covered, exact zero needs no further page. Otherwise, the
   [verifier](../../apps/Korat.Cloud/Mcp/Space/MemberOpeningRecovery.Completion.cs)
   reuses the recovery readers in read-only mode in this transaction.
   Start at the first opening, regardless of saved cursors. Fetch at most
   64 entries plus one lookahead. Carry a parent's results across pages
   only within this snapshot. Check every child independently. An invalid
   identity or unknown outcome leaves the approval open.

| Scope | Evidence required |
| --- | --- |
| Every handle, including one with no sessions | Closed [registration](member-consumer-index.md), matching [receiver](member-receiver-stop.md) either prevented from starting or drained, all [response writes](member-response-history.md) returned and all [transfers](member-transfer-history.md) settled. Both counters must match the exact rows. A blocked receiver permits no response, transfer or admitted child. |
| Prevented session | Sealed receipt with no session, installation, HTTP count or execution. Each recorded transfer requires an admitted session. |
| Admitted session | Exact original binding, sealed receipt and terminal state with an end time and reason. Then require the matching transport evidence below. |
| HTTP | Covered zero with no executions, or an exact count of confirmed [executions](member-http-stop.md). |
| Local publisher | Confirmed [stop](member-publisher-stop.md) for the original installation. An admitted session with no stop record stays pending. |

Retirement serializes with opening and response admission. Registration
closure fences new transfers. Sealing a receipt fences transport registration.
The decision makes no peer calls and cannot insert missing receipts or
synthesize confirmations. A completed cleanup pass, an empty in-memory
registry and a timeout each provide insufficient evidence on their own.

## Commit and retries

After the full read, conditionally set `InvalidationCompletedAt` on that
retired version once. Use the database clock at the update, floored at
the effective revocation time. A worker with a fast or slow clock cannot
move this timestamp. Events recorded on separate clocks can still appear
out of order. Use the committed evidence to determine what has finished. Stage
`organization.member_invalidation_completed` for the original activation
under the system actor `member-recovery`. The [queue](../../apps/Korat.Cloud/Mcp/Space/MemberInvalidationQueue.cs)
locks the organization schedule and work item in that order. Check the
claim again using database time after those waits. Delete only that item.
Reschedule remaining work or remove the empty schedule. Commit all three
changes together, then mirror the audit event. Any rollback leaves the
original job eligible for retry. A lost commit reply cannot cause another
completion event for the same approval.

The decision has a separate three-second budget. An inconclusive read or
a deadline leaves the worker free to save its cleanup checkpoint. The
normal retry delay is one minute. A slower history can remain pending
indefinitely because each attempt needs a new consistent snapshot. Measure
that cost on representative data before wider use. The per-turn
[metric](../operations/telemetry.md#member-session-recovery) is aggregate.
A job's next due time is not a last-checked timestamp for the owner.

## Verification

Run the `OrganizationPublicationWebTests.InvalidationCompletion` prefix
with the existing isolated PostgreSQL test setup. These cases cover the
registered worker with both flag settings, concurrent completion, an
expired lease, audit failure at commit, two services, old approvals,
conflicting sessions, HTTP and local evidence, and first and last children
across a 64-row boundary. They also hold back the response, receiver,
registration or transfer independently and inject application and database
deadlines. The clock tests bracket the update with database observations
while the decision worker runs five minutes ahead or behind. A separate
case preserves a later effective revocation recorded by a different worker.

The [owner's history](member-removal-history.md) reads this decision and
the last saved observation. The full two-server pilot, real client
acceptance and large-history throughput remain separate checks.
