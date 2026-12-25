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

### Opening a received request

In the owner inbox, **Check permission** on a current approval starts one
fresh read. Listing the inbox makes no per-request reads. An approval alone
does not establish that a permission exists. The check is hidden when a
confirmation hint explicitly points to another decision or says this one
cannot yet be used.

`GET /api/organization-sharing/employee-grants/by-request/{requestId}?accountId=…`
returns the detail contract plus the original `requestId`. The reader resolves
the activation from its stored request reference, then verifies the current
grant and owner using the same transactions, deadlines and audit rules as
opening a detail from the inventory. A missing, superseded or inaccessible
permission returns 404. A new approval for the same employee, service and
application cannot satisfy the old request. No display name participates in
selection.

The card shows the request reference and application registration together.
The browser checks the account, request, employee, registration, publication,
mode and deadline before showing the result. An action comparison uses the
resolved activation and grant IDs. Returning from it checks both IDs again.
This read grants no rights and provides no evidence that the employee
connected or ran an action.

## Comparing actions

In [#185](https://github.com/korat-ai/mcp-hub/issues/185), **View actions** opens a
separate read-only view from a verified grant. An owner can identify the Space,
service, employee, client, grant and execution binding even when display names
match. Access still covers the service. No action can be run from this view.

`GET /api/organization-sharing/employee-grants/{activationId}/actions?accountId=…&grantId=…`
returns a freshly checked detail plus a nullable `comparison`. Request subsequent
pages with `after` set to the preceding `next`. Inventory and the ordinary
detail keep their previous contracts.

- Every request repeats the detail authorization and witness checks below.
  Only the final matching database snapshot loads both saved lists for this
  observation. One incomplete read, an unavailable witness or unreadable
  history withholds the entire comparison. The first page can then show
  the checked permission and a null comparison. A valid empty comparison
  has an empty array and a total of zero.
- A page contains `offset`, `totalCount`, `hasBaseline`, `rows` and `next`.
  The selected view determines the page size. Suppressed names occupy
  positions. The last page has a null continuation. The server measures the entire escaped JSON
  response before staging the audit. More than 96 KiB fails with an empty 503.
  See the [display fields and limits](member-tool-comparison.md#owner-display).
- The [reader](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.EmployeeActions.cs)
  binds the protected position to the owner, login, session, exact grant,
  observed execution, change version, read attempt and both stored versions
  including their bytes. A cursor has no authority to select a version.
  Invalid input returns 400. A changed observation on continuation gives
  409 with no page. A withdrawn grant gives 404. An expired identity follows
  the ordinary entry checks. No page is appended to older data.
- Refresh or returning to the tab restarts at page one. The browser drops
  old rows before waiting and on expiry, failed reads or an account change.
  It can display a successful check up to its deadline. There is no push
  invalidation. A mixed-version server without the route gives no comparison.
- [HTTP tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActions.cs)
  exercise the owner flow with synthetic identities, PostgreSQL and controlled
  worker replies. [UI tests](../../apps/Korat.App/tests/routes/employee-grants.test.tsx)
  check delayed replies and the difference between an absent action and an
  absent comparison version.

### Reading both titles

The [owner screen](../../apps/Korat.App/src/account/EmployeeGrantsSection.tsx)
sends `X-Korat-Action-View: 2` and `X-Korat-Action-Fields: 1` on the comparison
GET and search POST, including refresh and continuation. The owner can
compare both service titles even when only the annotation changed.
Removed rows refer to the previous list.

| Action headers | Comparison projection | Display | Positions per page |
| --- | --- | --- | --- |
| Neither | Omitted | `title` is a single display label of unspecified origin. | 20 |
| View 2 only | `separateTitles` | `title` and `annotationTitle` are independent nullable fields. | 10 |
| View 2 and Fields 1 | `fieldChanges` | Both titles and eligible input and output changes. | 10 |

Both extended views mark every available comparison, including one with
zero rows, with the selected `projection`, `hintPolicy: "asReported"` and
`callScope: "service"`. These describe the current catalog and grant.
There are no decisions on individual actions. The four source flags retain
explicit false and unknown values. The catalog passes through valid flags
and omits unknown ones. This check cannot confirm delivery to a client or
an action call. A null comparison makes no claims about the view.

An older server can ignore one or both headers. The browser accepts either
earlier view on a fresh first page and explains search using the available
titles and routing name. It rejects partial markers, mixed shapes and a
switch of view during a search or continuation. After an invalid response
the browser clears the applied filter and continuation as well as the draft.
Reconnecting or checking the same account again must never repeat a discarded
search. A fresh unfiltered first page can establish the view again.
The server returns 400 for duplicate or unsupported values, Fields without
View 2 or a cursor protected for a different view. Each view uses a distinct
cursor purpose even when the page sizes match. See the
[title contract tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionTitles.cs)
and [paging tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionTitlesPaging.cs).

### Inspecting field changes

In [#318](https://github.com/korat-ai/mcp-hub/issues/318), Marina can tell a
new required input from a removed output on Anna's billing action. Only use
this pilot with services whose field names can be disclosed to the Space
owner. An ordinary identifier can itself contain sensitive information.

The `fieldChanges` projection enriches only rows selected for the response
after filtering and paging. A `changed` row with a visible action name and
an eligible baseline includes `inputFields` for `inputSchema` and
`outputFields` for `outputSchema`, each only when its change label is present.
Other rows omit these keys, including rows with suppressed action names.
The [summary and limits](member-tool-comparison.md#input-and-output-fields)
distinguish unavailable detail, omitted names and other schema changes.
Field names never affect search, ordering, counts or permission.

The summaries share the existing 96 KiB response budget, authorization,
review deadline and audit event. No additional read from the service is
needed. The browser clears the details with the page on recheck, expiry,
failed validation or account change. See the
[owner endpoint tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionFields.cs).

### Finding an action

In [#219](https://github.com/korat-ai/mcp-hub/issues/219), the owner can
search by the displayed name or by a title in either saved version. A match
on an older title can therefore find a renamed title or a removed action.
The [projection](../../apps/Korat.Cloud/Web/Spaces/EmployeeActionComparisonDto.cs)
applies the display restrictions first. Hidden names, hidden titles, detailed
descriptions, schemas, extension data and hints cannot produce matches.
The search uses literal substring matching with `OrdinalIgnoreCase`, in
the same order as the comparison. It scans the complete bounded union
on each request and retains only the requested page. With view 2 the
search includes both displayed titles on both versions. A match on several
fields still counts once. Legacy searches keep the single displayed label.

`POST /api/organization-sharing/employee-grants/{activationId}/actions/search?accountId=…&grantId=…`
performs a read with the same rollout flag, identity and grant checks,
live evidence, response budget and audit as the comparison above. The
normal antiforgery header is required. The JSON body is limited to 8 KiB.
It accepts `query` (1–256 UTF-16 code units after trimming), an optional
`after` string from the prior result (or null), and the changes filter below.
Plain search requires `query`. The cursor is bound to the submitted mode,
exact trimmed query (including its absence) and the comparison. Change
either filter or return to the unfiltered view by starting from the first page.

For plain text search, `totalCount` counts matches and
`unfilteredTotalCount` counts all comparison positions. A zero match count
with a positive unfiltered count means nothing matched. Two zero counts
mean an empty comparison. A null comparison means evidence is unavailable.
On a stale continuation the browser hides previous results and offers a
fresh first page. Clearing both filters uses the ordinary GET.

Typing changes only a draft. Submit or press Enter to apply it. Paging
uses the last submitted filter and keeps any unsent draft separate. The
browser keeps both in memory for this account and grant. It does not put
search text into addresses, query cache keys or browser storage. The audit
records the existing comparison outcome. Keep request bodies out of logs
and external tracing, including any customer-operated reverse proxy.
The [search tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionSearch.cs)
check this contract with synthetic observations and real database reads.

### Showing only changes

In [#286](https://github.com/korat-ai/mcp-hub/issues/286), **Only changes**
uses the same POST with `changesOnly: true`. The field must be true or absent.
Reject false, null, other types, unknown fields and duplicate fields.
Only this mode permits an omitted `query`. A supplied query must still be
a nonblank string within the existing limit. Ordinary POST search and GET
retain their response shape and behavior.

Compare the full bounded union before filtering and paging. Include only
`added`, `changed` and `removed`, in the existing order, even when the name
is suppressed. An optional text query narrows these rows using only the
displayed action name and titles. Suppressed names and titles cannot match it.
`same` and `sameAfterGap` remain in the full view. This filter does not
establish a return, change time, uninterrupted access or an action call.

An available filtered `comparison` must echo `changesOnly: true` and include
`totalCount` for matches and `unfilteredTotalCount` for the entire union.
It keeps the selected view's page size and the 96 KiB whole-response limit,
including the added field, escaping, grant and continuation. It does not
reduce the cost of reading and comparing the saved versions.

| Evidence | Meaning in this mode |
| --- | --- |
| `hasBaseline: false` | No previous saved version. Return zero rows and matches, `next: null`, and the unfiltered count. Explain that comparison is unavailable even when the current list is empty. |
| Known empty baseline | Every entry in the current list counts as an addition. |
| Baseline present and unfiltered count zero | Both saved lists are empty. |
| Baseline present, positive unfiltered count and zero matches | No changes match the applied filters. |
| Null comparison | Evidence is unavailable. Hide previous rows. |

Omit the option on initial review without a baseline. If a filtered refresh
loses its baseline, keep the applied mode visible and explain the missing
version. A changed continuation still requires a fresh first page. Reject
old or malformed responses without the matching mode echo, valid counts
and permitted row statuses. A failed read cannot fall back to the full list.

Toggling the mode immediately restarts at page one with the last submitted
query. Paging leaves unsent edits in the input. Clearing text keeps the
selected mode. Reset both on account or grant changes. Keep the permission
scope and match count visible while displaying results.
Every page and explicit refresh repeats authorization and evidence checks.

The [browser component tests](../../apps/Korat.App/tests/routes/employee-grants.test.tsx)
cover missing baselines, stale responses and paging with unsent edits.
The server tests check which definitions count as changes, including
suppressed names and equal definitions after a gap.

## What the owner can confirm

The [detail card](../../apps/Korat.App/src/account/EmployeeGrantsSection.tsx)
separates `checkedAt` (the instant being verified) from
`actionList.lastCompletedAt` (the last complete read in UTC, or null).
The detail route reads observation metadata without loading the definitions.
The separate comparison route checks the same metadata first. A missing summary from an earlier server
gives no confirmation. No status establishes that the client received an
answer or called an action.

| `actionList.status` | Meaning |
| --- | --- |
| `verified` | The same complete read and live stream were confirmed at the check. A valid completion time is required. |
| `observed` | A complete historical read exists without a notification stream. Older records can lack a completion time. |
| `unconfirmed` | Evidence is missing, changing or inconclusive. The time of a previous complete read can remain available for the same authorized grant. |
| `refreshRequired` | The saved list is outside the organization's review period or its capture time cannot be established. The time and comparison are null. The permission remains visible. The app must supply a fresh complete list. |
| `unsupported` | Local execution profiles have no supported verification path. The time is null. |

An [optional organization limit](member-tool-observations.md#optional-review-lifetime)
ages the two versions separately. If only the previous one expires, the
current list can still be verified. The reader excludes the prior payload
before decoding, searching, counting or paging. There is no baseline. A
changes-only view cannot establish that nothing changed. The cursor binds
the effective time window as well as the slots so a continuation of the old
comparison gets 409 even if both IDs remain unchanged in storage.

The earliest applicable deadline caps `recheckAt`, including for a
historical card. The server checks again across live validation and the
audit commit. If a response outlives the check, it can return an empty
retryable 503. The review event may already be committed. It proves a
server decision, never delivery. The browser accounts for elapsed request
time and hides the results at expiry. A fresh read can show the current
list alone or the reason a new complete listing is required.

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
with an authorized grant normally yields `unconfirmed`. An expired review
can instead require a new listing or a retry. Inventory and details without
a live candidate need only one transaction.

For each Space with disclosed rows, the reader appends one
`organization.employee_grant_review` event to the existing audit chain in the
final transaction. It records the SSO actor and Space. The target is the
organization for a page or the activation for a detail. The event includes
`organizationId` and the corresponding `activationIds`. A detail adds only
`actionListStatus`. An actions request adds `comparisonStatus` with value
`available` or `unavailable`. No source fields, positions or cursors enter this
event. An empty or denied inventory read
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
deadline, the review limit of the eligible versions and one minute from the
check. A slow response consumes that budget. Search state shares the original
deadline even while the next page is pending. On a 401, 403 or 404 the browser
discards the search and continuation. A manual refresh starts from the
unfiltered first page and repeats the permission check.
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
A history of returns remains open under [#143](https://github.com/korat-ai/mcp-hub/issues/143).
Physical retention and organization capacity limits are tracked in
[#288](https://github.com/korat-ai/mcp-hub/issues/288).
[Per-action decisions](tool-permissions.md) and call enforcement under
[#9](https://github.com/korat-ai/mcp-hub/issues/9) are outside this read contract.
The changes filter adds no storage, dispatch, approval, permission, schema
or rollout change.
