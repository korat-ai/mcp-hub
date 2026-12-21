# Optional recurring directory imports

[The first capability for #19](https://github.com/korat-ai/mcp-hub/issues/19#issuecomment-7849098863)
covers managed scheduling of [approved SCIM exports](directory-import.md).
[Community](../organization-product.md#distribution) builds and runs without
a license file, private package or subscription service. Manual import
(`ApplyAsync`), verified suspension (`SuspendAsync`), local administration,
revocation, history, pending invalidations, export and recovery stay
independent of the subscription.

## Host contract

A trusted host supplies a configured importer, a stable installation ID,
a clock and two adapters to
[DirectoryAutomationJob](../../src/Korat.Persistence/DirectoryImport/DirectoryAutomationJob.cs).
Nothing starts by default. A subscription permits the job to run. It grants
no user, administrator or connector permissions and cannot approve account
links or removals.

`IDirectoryAutomationPolicy.Evaluate` reads a trusted local decision for
the installation and the importer's organization and connector.

- **SaaS.** Supply [HostedDirectoryAutomationPolicy](../../src/Korat.Persistence/DirectoryImport/DirectoryAutomationPolicy.cs)
  with the server's current `HostedDirectoryAgreement`. Refresh it outside
  the job. Both the agreement and its confirmation must be current. Approval
  ends at the earlier of `EndsAt` and `ConfirmedUntil`.
- **Offline.** The extension must verify evidence locally against pinned
  trust, scope, dates and revocations. Check the start time and bound
  `ValidUntil` by the next required refresh. Set `ValidFrom` to the later
  of the approval start and the evidence timestamp. Without an update, remote
  revocation may remain unknown until approval expires.

`IApprovedDirectoryExportSource.ReadAsync` returns one complete approved
export for that source or null when there is no work. Authenticate and
authorize the producer separately. Retain the operation ID and frozen
inputs across retries and restarts. Never redate cached pages.

Choose one mode per source. `RunOnceAsync` makes one attempt. `RunAsync`
starts immediately, reports each outcome and coalesces missed ticks.
The loop holds the job even between ticks. Calling `RunAsync` on a busy
job throws `InvalidOperationException`. The host coordinates replicas and
restarts. The library supplies no scheduling endpoint, provider connection
or entitlement issuer. Local administrators can [check directory freshness
and the last attempt](directory-status.md) in Team sharing.

Use the same host clock across the subscription policy, scheduler and
repository. On cancellation, stop waiting and reconcile any uncertain
write before resuming. A completed database operation can still report
success. Callers receive cancellation without raw adapter errors. The host
owns the observer and must keep it bounded and free of sensitive data.

## When a run can write

Only a matching `Enabled` decision with `ValidFrom <= now < ValidUntil`
permits work. Each adapter must supply the effective lower bound whenever
its agreement or confirmation has a start time.
The job checks before reading the export, after the read and immediately
before each [repository](../../src/Korat.Persistence/EfOrganizationDirectory.cs)
call to `SaveChangesAsync`, including conflict retries. This last check
is the cutoff. A submitted save may finish after expiry or revocation.
The check does not run per SQL statement.

| Outcome | Meaning and response |
| --- | --- |
| `Unavailable`, `NotIncluded`, `NotYetActive`, `Expired`, `Revoked` | Stop this attempt. Check scope and agreement status. The next tick checks again. Never switch to manual import automatically. |
| `Busy` | `RunOnceAsync` found another attempt or loop on this job. |
| `NoChanges` | No export was offered. Check the last snapshot's age. |
| `Completed` | A matching receipt returns its original policy revision without another write. A new operation ID can write a receipt even for an unchanged directory. |
| `InvalidExport`, `SourceUnavailable` | Check the approved input or source. After a confirmed write conflict an export can become invalid. The schedule can read a corrected snapshot on the next tick. Keep payloads, credentials and raw exceptions out of logs. |
| `WriteUnconfirmed` | The loop stops. As with interruption during a save, resolve the uncertain commit by retrying the same ID and intent under current approval before restarting. |

Declines, skipped runs and replays cannot refresh membership. For directory
members, sign-in and session resolution require
`ObservedAt <= now < ObservedAt + MaximumAge`. Renewal alone cannot restore
stale access. Obtain a fresh verified export. Keep mandatory identity checks
and local suspensions active.

## Upgrade, stop and recover

1. Verify a consistent backup in isolation. Retain a tested Community build
   compatible with the schema and policy format. Verify local administration
   and suspension before enabling scheduling. The first snapshot closes
   [local enrollment by invitation](../../src/Korat.Domain/Organizations/OrganizationDirectory.cs).
   Removing the job does not reopen it.
2. For an emergency stop, withdraw approval locally, cancel scheduling on
   every replica and drain in-flight work. Continue verified suspensions
   and manual revocation. Check receipts for uncertain writes. Keep pending
   invalidations until affected consumers have been fenced.
3. Roll back to the tested Community build with current data. Verify
   membership generations, suspensions, receipts and pending work. Never
   rewind policy revisions to remove the extension.
4. For data loss, restore a consistent backup with matching keys and audit
   history into isolation. Reconcile subsequent revocations and directory
   changes. Invalidate stale sessions before serving traffic. Keep affected
   access closed if continuity cannot be established.

## Acceptance checks

- Deny a different installation, organization or connector before reading.
  Expire approval during a read and on a conflict retry. Verify no new
  receipt, policy change or freshness extension from the denied attempt.
- Replay a committed import, stop the source, cross the freshness deadline
  and renew. Verify local administration still works and stale identities
  stay blocked until a fresh approved read.
- After automated writes, reopen with the previous compatible Community
  build. Inspect history and pending work, suspend a member and reconcile
  manually without an adapter. Repeat with an isolated backup restore.

Use the [disposable PostgreSQL setup](directory-import.md#reproduce-the-postgresql-checks)
with the filter `FullyQualifiedName~OrganizationDirectoryTests|FullyQualifiedName~Scim`.
Check for skipped tests. Verify each host and offline adapter separately.
Library tests alone cannot establish production scheduling, entitlement
delivery, invalidation delivery or full disaster recovery.
