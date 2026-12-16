# Retiring an employee approval after removal

When Marina removes Anna from a Space, the old assignment immediately
stops authorizing new work. If Anna never returns, the Hub still needs
to retire the original approval. Boris, the owner, Anna's personal Space
and her later approvals have separate grants.

This is the first part of [the withdrawal decision](https://github.com/korat-ai/mcp-hub/issues/21#issuecomment-7766968565).
Closing an assignment, retiring an approval and confirming that every
operation has stopped are three different events. The last one remains open.

## What happens on a recovery turn

1. The [owner transaction](../../src/Korat.Persistence/RecipientAssignmentInvalidation.cs)
   closes the original assignment and schedules each affected activation.
   It records the owner's action. Replaying it preserves existing work.
2. The [recovery worker](../../apps/Korat.Cloud/Maintenance/MemberInvalidationService.cs)
   takes one due activation. It is off by default and independent of new
   issuance, sign-in and scheduled expiry. No later invitation is required.
3. [Preparation](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.AssignmentRetirement.cs)
   checks the current claim against the database clock. A queue entry alone
   cannot retire a grant. The accepted and permanently closed assignment
   must match the employee, login, generation, binding, organization,
   publication, approved request, original activation, service and grant.
   An uncorroborated target stays pending without a call to a receiver.
4. A serializable transaction locks the request and the exact activation
   version in that order. It checks the closure, uses the later of its
   effective time and the observed worker time, and calls the shared
   [retirement logic](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Retirement.cs).
   The original authorization, its issued credentials, grant and activation
   retire together. The approved request remains a record of the original
   decision. The system action records `member-assignment` and
   `assignment_closed`. A competing withdrawal, expiry or reapproval
   retains its own reason and actor if it wins.
5. Before committing, the worker locks the organization schedule and work
   row, recomputes the next due time and rechecks the claim ID and deadline
   after waiting. A lost claim or failed audit rolls back the entire change.
   Serialization conflicts and deadlocks retry from a fresh snapshot up
   to three times. The audit mirror runs only after commit.
6. The [runner](../../apps/Korat.Cloud/Mcp/Space/MemberInvalidationRunner.cs)
   rereads the original target for cleanup. It holds no retirement
   transaction while waiting on another process.

## Which page runs next

The [queue](../../apps/Korat.Cloud/Mcp/Space/MemberInvalidationQueue.cs)
stores separate registry and backend positions. An assignment can have
a partially processed page before the grant retires. The enqueue trigger
retains that row. The transaction that first retires the grant now resets
both positions, upper bounds, phase and completion flags on that row.

- A worker that wins retirement keeps its claim and starts at the beginning.
- Another writer that wins releases any earlier claim and makes the original
  activation due. A delayed page cannot restore its stale position.
- A retry after commit finds a retired grant. It preserves any progress
  made since retirement. If the process stopped before its first page,
  the next worker can resume when the lease expires.

This change requires no schema migration. The restart guarantee applies to
transitions performed by updated writers. Existing retired approvals can
retain an older cursor, including during a mixed-version upgrade. Cleanup
revisits earlier entries on subsequent passes. The opt-in
[completion decision](member-invalidation-completion.md) independently
checks the entire history for the retired version,
including work before any saved cursor.

## Verification on synthetic data

With the [isolated test prerequisites](member-receiver-stop.md#reproduce-on-synthetic-data)
run the following from the repository root and verify zero skipped cases.

```sh
dotnet test tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj \
  --filter 'FullyQualifiedName~.OrganizationPublicationWebTests.AssignmentRetirement|FullyQualifiedName~.OrganizationPublicationWebTests.OwnerAssignmentClose|FullyQualifiedName~.OrganizationPublicationWebTests.RegisteredEntry|FullyQualifiedName~.OrganizationPublicationWebTests.RegisteredCrossHostResponse'
```

- [Registered entry](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RegisteredEntry.cs)
  uses separate owner and employee accounts. With both URL styles, test an
  empty refusal before retirement and an empty 401 on a fresh request
  afterward. [Source observations](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.OwnerRecoverySource.cs)
  cover a delayed read and continued use by other accounts.
- [Partial scans](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.AssignmentRetirement.cs)
  cover clock skew, stale claims and continuation after the first new page.
  [Rollback checks](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.AssignmentRetirementRollback.cs)
  cover a lease expiring during a lock wait and a rejected audit insert.
- [Competing writers](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.AssignmentRetirementOrder.cs)
  test both commit orders for expiry and reapproval with a saved cursor.
  [Simultaneous owner removal and employee withdrawal](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.AssignmentRetirementWithdrawal.cs)
  test both orders and one audit record. A conflict can require a fresh
  owner action. The fixture checks the absence of a partial owner change
  before retrying.

Retirement alone leaves `InvalidationCompletedAt` unset. The separate
decision verifies [opening history](member-opening-history.md) and all
individual obligations for this approval.
The two-server product flow, release restoration and client acceptance
remain separate checks.
