# Issuing an employee grant with no allowed actions

[Decision for #342](https://github.com/korat-ai/mcp-hub/issues/342#issuecomment-8086372238).
This is an internal path for isolated acceptance. The public request handler
still offers ordinary approval only. No switch, OAuth field, tool annotation
or MCP parameter selects restricted enrollment. Never expose it to traffic
until all readers, dispatchers and result paths enforce the decision.

## What the owner decides

Marina approves Anna's application for one service. For restricted enrollment
the **first committed grant has zero permitted actions**. An internal catalog
read can later provide evidence for Marina's choices. Until that happens,
Anna cannot select actions. Boris keeps his existing access to the service.

Enrollment fixes the widest access that a grant may ever have. The policy
records the owner's current selection. A restricted policy on a compatible
grant does not change how the grant was issued.

| Stored enrollment | Current policy | Internal employee decision |
| --- | --- | --- |
| Compatible | Explicit service-wide | Continue the usual service authorization only if the admission also permits compatibility. No observation needed. |
| Compatible or restricted | Restricted | Require the current [installed catalog](installed-action-catalog.md) and the approved generations. A compatible admission cannot widen this choice. |
| Restricted | Service-wide | Withhold access. The application and database reject this transition. |
| Missing, unreadable or mismatched approval or policy | Any | Withhold access. No lookup by name and no repair on read. |

A verified empty selection yields an empty list. With no confirmed catalog,
restricted reads are unavailable. Removing the last choice returns to zero.
Granting the entire service to a restricted app requires a new explicit
ordinary approval and grant. A newly issued restricted grant always starts
empty, even for the same employee, registration, consumer and service.

## Two transaction boundaries

1. **Owner approval.** The internal [approval method](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Requests.cs)
   authenticates the owner and pins the same registration, publication,
   request and version as an ordinary decision. On the locked pending row it
   sets `ActionEnrollment` before advancing the version. The audit event
   for approval includes the restriction. An audit failure rolls both
   changes back. No activation exists yet.
2. **Employee issuance.** [Staged activation](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Activation.cs)
   consumes the exact approval using `RequestId` and `ApprovedVersion`.
   The [migration](../../src/Korat.Persistence/Migrations/20261226070000_AddMemberActionEnrollment.cs)
   retains the existing grant initializer for compatible approvals only.
   After the initial save the [enrollment code](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionEnrollment.cs)
   checks the saved request, activation and grant. In the original
   serializable transaction it reconstructs the verified service binding,
   derives the pin and creates an empty V1 restricted policy with a fresh
   revision. The empty choice is a four-byte zero count. The service stamp
   comes from this binding before any discovery. The database checks its
   format. No worker or second connection participates in this step.

The [EF Core transaction](https://learn.microsoft.com/ef/core/saving/transactions)
includes both saves, the activation audit and the normal authorization
records. A [deferred PostgreSQL constraint trigger](https://www.postgresql.org/docs/16/sql-createtrigger.html)
on activation insertion checks the original approval, final linked grant,
empty policy, scope and absence of owner-edit receipts. This covers a grant
linked by update as well as by insert. Issuance uses the default deferred
timing. No intermediate commit or policy edit is permitted. On failure
discard the transaction. Another connection must see either no activation
or the complete new state.

If the [issuer](../../apps/Korat.Cloud/Web/Oauth/MemberAuthorizationIssuer.cs)
loses the commit acknowledgement, its fresh read can report visibility,
absence so far or an unknown outcome. None permits returning an unconfirmed
result or issuing a second grant. No automatic replay of consent.

## Later reads and changes

The [employee reader](member-action-reader.md) checks enrollment in each
database snapshot. The [owner store](member-action-storage.md) checks the
same issuance when reviewing, saving or confirming an earlier operation.
Keep the original receipt when the owner retries a successful save.
Confirming the receipt cannot reapply a choice that has since been removed.
The database also rejects an in-place change to service-wide access.
Withdrawal rotates the request version and invalidates live authority.
The consumed approval stays linked to the activation for history.
[#344](employee-action-entry.md) applies the stored approval and selection
to employee listings and direct calls while withholding restricted delivery.

## Upgrade and rollback

The database owns the enrollment column. Existing requests and ordinary
writers that omit it receive an explicit compatible value. The upgrade
preserves policy bytes, revisions, receipts and personal grants. With the
column absent, only a verified older migration sequence that includes
employee activation can continue ordinary issuance. A restricted approval
is unavailable on that schema. Neither the employee action reader nor the
owner store uses this compatibility check. The live pilot still requires
the exact migration history. A legacy writer that cannot supply an empty
restricted policy must fail the issuance transaction. Schema compatibility
does not make an older reader capable of enforcing restrictions.

Keep live restricted enrollment closed during mixed versions. Before
returning to any older serving software, stop issuance and affected routes
on **all** hosts, withdraw and drain affected access and sessions, and
verify isolation. The schema downgrade refuses to drop restricted decisions,
including withdrawn approvals. Retain the records and audit. Use a compatible
forward repair if a downgrade would discard history.

## Checks and remaining work

- [Storage](../../tests/Korat.Persistence.Tests/MemberActionEnrollmentMigrationTests.cs)
  checks upgrade, preserved ordinary behavior, legacy writers, rollback,
  incomplete issuance, immutable approvals and rejection of broader access.
- [Issuance](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.MemberEnrollment.cs)
  checks owner authority, audit failure, policy insertion failure and
  visibility from a separate connection. [Concurrent attempts](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.Activation.cs)
  and [lost replies](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.Issuer.cs)
  check that only one policy survives.
- [Two application hosts](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EnrolledActions.cs)
  share an isolated PostgreSQL database. They cover the first observation,
  selection, stale edits, clearing, reissue and another organization.
  A test interceptor changes the returned approval on the second read,
  omits it, returns an unknown value or presents a wider policy copy.
  The test verifies withholding, owner review and receipt handling, then
  confirms the original selection survives. Stored rows stay intact.
  The catalog and worker observations here are synthetic.

The tests model an older writer by omitting new fields and simulate
unacknowledged commits. They do not exercise a rolling upgrade of live
binaries. [#9](https://github.com/korat-ai/mcp-hub/issues/9) still needs
coordinated restricted dispatch and result ordering, retries and reconnects,
both transports, stricter annotations, the trilingual owner editor, an
operational rollback rehearsal and installed-client acceptance.
