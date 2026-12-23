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
  returns the same account and times with a single `grant`. An unavailable
  grant, a different owner and a mismatched pair all produce 404.
- Each row contains the activation and grant IDs, the employee, app, organization,
  Space and service names and IDs, publication ID, verified execution binding,
  execution mode, issuance and expiry. For anonymous HTTP the execution binding
  identifies the service definition revision. For a local profile it identifies
  the registered execution revision. Neither implies an operating system login.
  The response omits login IDs, credentials, callback and source URLs, commands,
  arguments, tool definitions, observations and results.

## Consistency and audit

The [reader](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.EmployeeGrants.cs)
checks both sides of the grant link in one PostgreSQL repeatable-read transaction.
[Live binding verification](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.LiveBinding.cs)
checks the exact owner generation and administration epoch, identities, original
assignment, publication, reviewer, application version, consent receipts, active
authorization, grant and deadlines. Labels come from that verification.
There is no session lookup, discovery, tool execution or remote call to a worker.

For each Space with disclosed rows, the reader appends one
`organization.employee_grant_review` event to the existing audit chain in the
same transaction. It records the SSO actor and Space. The target is the
organization for a page or the activation for a detail. Details contain only
`organizationId` and the corresponding `activationIds`. An empty or denied read
discloses no rows and adds no such event. The event means the transaction
approved disclosure. It cannot prove delivery to the browser. The current
shared audit head can still serialize unrelated writers. Independent organization
storage and throughput testing remain separate work.

A concurrent audit write can invalidate the transaction. Retry the complete
read up to twice after a serialization conflict. A lock wait of three seconds
instead returns an empty 503. The owner can retry after the writer finishes.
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

The [action review](tool-permissions.md) still needs live evidence from the
original observer and HTTP worker, a bounded change summary and verification
on separate hosts. The [last complete listing time](member-tool-observations.md#last-complete-listing)
stays in storage until the owner can inspect the relevant actions. Persisted
observation status alone cannot establish freshness. Per-action decisions and
call enforcement are outside this read contract.
