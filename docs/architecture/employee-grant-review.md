# Reviewing employee service access

Part of [#143](https://github.com/korat-ai/mcp-hub/issues/143).
[Access → Permissions](../../apps/Korat.App/src/routes/grants.tsx) gives Marina a
separate list of permissions her employees' applications have in Spaces she owns.
Opening a row rechecks one activation and grant. Anna can have two applications
with the same display name. Revoking one and granting it again gives it a new
identity. A previous card cannot follow it to the replacement.

This page answers **who has permission to use the service**. A grant covers the
whole service. It says nothing about whether the application connected, used an
action or can reach the source now. The personal-grant query and the service
request inbox retain their own semantics. Approval without activation adds no row.

## Deployment boundary

The [startup registration](../../apps/Korat.Cloud/Web/SpaceWebEntry.cs) requires
employee entry and the existing `Organizations:MemberToolObservationsEnabled`
opt-in. Leave it off by default. Read the [retention limits of observation](member-tool-observations.md)
before enabling it. No new migration or rollout switch is required. A configured
[employee pilot](../../apps/Korat.Cloud/Web/Spaces/MemberEntryPilot.cs) still
selects exactly one organization, Space, server revision, public client and
callback. The multi-application fixtures exercise the underlying model without
expanding that deployment boundary.

The profile's optional `employeeGrantReviewEnabled` signals installation
availability. Every [review request](../../apps/Korat.Cloud/Web/Spaces/OrganizationSharingEndpoints.EmployeeGrants.cs)
requires a browser session, a fresh organization SSO proof, matching linked login
and a matching expected account. Bearer authorization is rejected. A disabled
feature returns 404 before asking for a login. A stale account returns 409.
Responses use `Cache-Control: private, no-store`.

## Read contract

- `GET /api/organization-sharing/employee-grants?accountId=…` returns
  `accountId`, `checkedAt`, `recheckAt`, `grants` and `next`. Pass a non-null
  continuation as `after`. Only the installation can decode it. It is bound to
  the account and linked login. The cursor carries no authority. The database
  orders activation IDs and checks at most four candidates after the cursor,
  looking ahead one row. Ineligible candidates can leave a short or empty page.
  Each page is a fresh read. Go back to the beginning to include new grants
  that sort before the cursor.
- `GET /api/organization-sharing/employee-grants/{activationId}?accountId=…&grantId=…`
  returns the same account and times with a single `grant` and its
  `actionList` summary. An unavailable
  grant, a different owner and a mismatched pair all produce 404.
- Each row contains the activation and grant IDs, the employee, app, organization,
  Space and service names and IDs, publication ID, verified execution binding,
  execution mode, issuance and expiry. For anonymous HTTP the execution binding
  identifies the service definition revision. For a local profile it identifies
  the registered execution revision. Neither implies an operating system login.
  The response omits login IDs, credentials, callback and source URLs, commands,
  arguments, tool names, definitions, raw observations and results.

## What the owner can confirm

The [detail card](../../apps/Korat.App/src/account/EmployeeGrantsSection.tsx)
separates `checkedAt` (the instant being verified) from
`actionList.lastCompletedAt` (the last complete read in UTC, or null).
Only the detail route reads the observation. It selects metadata without
loading the stored definitions. A missing summary from an earlier server
gives no confirmation. No status establishes that the client received an
answer or called an action.

| `actionList.status` | Meaning |
| --- | --- |
| `verified` | The same complete read and live stream were confirmed at the check. A valid completion time is required. |
| `observed` | A complete historical read exists without a notification stream. Older records can lack a completion time. |
| `unconfirmed` | Evidence is missing, changing or inconclusive. The time of a previous complete read can remain available for the same authorized grant. |
| `unsupported` | Local execution profiles have no supported verification path. The time is null. |

The [HTTP check](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.EmployeeLists.cs)
binds one activation and version, grant, publication, receiver, session,
connection, observer revision and snapshot to one running execution and
stream. Pending reads, gaps, a drained receiver, incomplete execution
history or a missing receipt prevent live confirmation. The browser supplies
only the grant and activation pair, never a selection of evidence.

For an eligible observation the server releases the first database transaction
before contacting Orleans. It reads the observer, then HTTP worker, then both
again in the same order. The four reads share a two-second deadline. The
matching stamps must span the instant between the first worker read and
second observer read. Each includes the live stream, execution, activation
version and change version. A change received on a sibling session invalidates
the version before delivery. A cold activation cannot recreate the proof.
There is no fallback to another connection, discovery or action execution.

## Consistency and audit

The [reader](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.EmployeeGrants.cs)
checks both sides of the grant link in a PostgreSQL repeatable-read transaction.
[Live binding verification](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.LiveBinding.cs)
checks the exact owner generation and administration epoch, identities, original
assignment, publication, reviewer, application version, consent receipts, active
authorization, grant and deadlines. Labels come from that verification.
After any remote check, even a timeout, a second transaction repeats the
authorization and metadata read. Both candidates must match, including the
completion time. Losing access withholds the entire card. A changed candidate
with an authorized grant yields `unconfirmed`. Inventory and details without
a live candidate need only one transaction.

For each Space with disclosed rows, the reader appends one
`organization.employee_grant_review` event to the existing audit chain in the
final transaction. It records the SSO actor and Space. The target is the
organization for a page or the activation for a detail. The event includes
`organizationId` and the corresponding `activationIds`. A detail adds only
`actionListStatus`. An empty or denied read
discloses no rows and adds no such event. The event means the transaction
approved disclosure. It cannot prove delivery to the browser. The current
shared audit head can still serialize unrelated writers. Independent organization
storage and throughput testing remain separate work.

Sign-out can commit without advancing the audit chain. After acquiring the
audit head, the reader takes nonblocking shared locks on the validated
session, user and linked login through commit. It holds none of these locks
while waiting for Orleans or the audit head. Concurrent committed changes
invalidate the repeatable-read snapshot. Up to two retries repeat the full
database checks. A remote check runs once at most. Its original instant
and deadline apply only if the fresh candidate still matches exactly.
A busy identity row, a three-second lock timeout or exhausted retries give
an empty 503. The owner can retry after the writer finishes.
Failures leave no partial page. The check belongs to the
snapshot time. A change committed later can require a fresh request.
The [browser](../../apps/Korat.App/src/account/employeeGrants.ts) keeps only
the mounted view and bounds it by the earliest grant, directory, session or SSO
deadline and one minute from the check. A slow response consumes that budget.
The card clears on expiry, failed verification or changed account. Returning
to the foreground revalidates it. There is no polling or push guarantee.

When the owner explicitly refreshes permissions, the browser also checks
the received requests for that same account. It hides stale hints during
the check. Manual permission refresh is unavailable while a decision is
being verified or saved. If returning to the tab starts an account check
before the decision is sent, wait for that check and verify the account,
request version and expiry again. Never retry the decision automatically.
An uncertain decision keeps its warning until the owner checks the request
inbox directly. The inbox never decides whether a grant is current.

## Remaining work

The [HTTP tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeListStatus.cs)
use independent web hosts and PostgreSQL with controlled Orleans replies.
The [component tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolWitness.cs)
exercise worker changes and cold activations on separate silos. A successful
end-to-end check against both live endpoints still needs verification.
[Action review](tool-permissions.md) also needs a bounded change summary.
Per-action decisions and call enforcement are outside this read contract.
