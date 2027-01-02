# Connecting a member's client

[Issue #21](https://github.com/korat-ai/mcp-hub/issues/21) separates a
member's choice of client and service from the owner's permission to use it.
The [catalog](personal-catalog.md) in [#51](https://github.com/korat-ai/mcp-hub/pull/51)
supports selection. The [consent stage](https://github.com/korat-ai/mcp-hub/issues/21#issuecomment-7695174981)
records a decision in the browser. The optional [owner review](#3-request-owner-review)
keeps that decision separate from activation. The default host allows
only Space owners to obtain MCP credentials and pass
[Space MCP authentication](../../apps/Korat.Cloud/Web/Mcp/Space/SpaceMcpAuth.cs).
The [employee connection pilot](../operations/member-pilot.md) enables the
member path on a separate, agreed installation for one reviewed synthetic
service and one registered application and callback.

## 1. Verify the selection

Keep the four-field shared list in `GET /api/catalog` unchanged. Opening a
shared row in `/app/catalog` triggers a fresh
`GET /api/organization-sharing/services/{id}/listing` with
`Cache-Control: private, no-store`. Use the opaque publication ID. Resolve
the target Space on the server independently of the employee's personal
default. Require the recipient's current organization SSO browser session.
Never combine a bearer identity with a browser proof.

Use the [catalog policy](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Overview.cs)
against one consistent PostgreSQL snapshot for this operation. A snapshot
can predate a concurrent withdrawal. Every later action needs a new read.

1. Validate the caller and resolve the active Space binding, owner, accepted
   assignment and directory through [publication scope](../../src/Korat.Persistence/EfOrganizationSharing.Publications.cs).
   Match the recipient's login, account and current membership generation.
2. Require an approved, live [publication](../../src/Korat.Persistence/PublicationRecords.cs).
   Rebuild [authority](../../apps/Korat.Cloud/Web/Spaces/PublicationAuthority.cs)
   for its exact server, source revision, definition digest, execution binding,
   publisher and independent reviewer. Reconcile the review and verify the
   recipient's current assignment through `SharedServiceAccess`.
3. By default return only `accountId`, `id`, `name`, `spaceName`, `organizationName`,
   `mode`, `revision` and UTC `approvedAt`. The publication ID identifies the
   assignment of roles and audience. Its single approved `CandidateId` is the
   opaque `revision`. `SourceRevision` tracks the source and `Version` tracks
   concurrent edits. Keep the server locator and execution binding private.
4. A listing GET with the single header `X-Korat-Request-Guide: 1` opts in
   to an optional `requestEndpoint` string. Require configured SSO, member
   consent and service requests. Use the configured bare HTTPS public
   origin with `/mcp` appended. Ignore the request host. Omit the field for
   an invalid configuration or an older client that expects eight fields.
   Keep the catalog, consent fingerprint and request record unchanged.
   Use the browser's canonical origin in `PublicOrigin`, with a lowercase
   hostname and no explicit default port. A trailing root slash is fine.
   The server preserves the configured spelling for authorization. The
   browser offers copying only for an exact same-origin HTTPS match.
5. A second single header, `X-Korat-Codex-Profile: 1`, asks for optional
   `codexWorkProfile` on that selected listing only. Both headers and an
   [explicit pilot setting](../operations/member-pilot.md#offer-settings-in-the-employee-catalog)
   are required. In the listing's repeatable-read transaction match the
   organization, Space, server, source revision, shared endpoint and current
   pre-registered public app. Verify the exact registered callback including
   its path, the allowed scope and the pilot's callback. A callback number
   in request history is an ordinal and cannot supply the port.
   For first use with no previous request return only `cliVersion`, `clientId`
   and `callbackPort`. For a single live, unused approval also require the
   current registration, employee login, consent proof, original intent and
   `returnToApp` hint. Include its `requestId` and `requestVersion` as a pair.
   Omit the extension on uncertainty. A profile never grants access and
   does not change the consent or exchange contract.

Return 404 for a missing or ineligible listing. Check the response account,
selected ID and request lifetime before display. Drop late or invalid data,
clear stale details on logout, offline or interrupted refresh and refresh
results after withdrawal or replacement. Never select a namesake automatically.

A missing listing can also mean the browser is now signed in as a different
recipient. On any selection failure, withhold the old results and owned setup
actions, including keyboard and mobile paths. For a transient error, allow
retry of that exact ID. For an expired or mismatched identity, offer a fresh
account check or organization sign-in. Discard interrupted reads, including
the first load. Never let an older response replace the catalog fetched
after reconnect.

Explain the approved execution mode in the chosen language. Preserve search
and keyboard focus on return. Suppress setup, **Connect** and **Request access**
for shared rows. The read creates no client, consent, request or grant.

## 2. Record the member's decision

### Browser contract

Use the existing [GET and form POST](../../apps/Korat.Cloud/Web/Oauth/KoratAuthorizeEndpoints.cs)
at `/connect/authorize`. OpenIddict validates the registered client, redirect,
response type and PKCE on both legs. Require exactly one canonical resource
and the `korat:mcp` scope, optionally with `offline_access`. Only the shared
`/mcp` resource can offer a member choice. The fixed `/mcp/{space}` URL and
the personal Space picker keep their ownership checks and OAuth behavior.

Require a live cookie session and the matching
[organization SSO proof](../../apps/Korat.Cloud/Web/Auth/OrganizationSsoProof.cs).
The proof expires ten minutes after SSO validation. A longer-lived account
session or a bearer credential cannot replace it. The browser can withhold the
`SameSite=Strict` proof on an external navigation. Offer a same-origin retry
without disclosing listings. If fresh proof is still missing, use the
[existing sign-in route](../../apps/Korat.Cloud/Web/Auth/Endpoints/SigninInitiationEndpoints.cs)
at `/signin/korat`. Preserve the cookie policy and local return URL rules.

Show the actual application and account. Preserve the unverified warning
for dynamically registered applications. Offer the employee only currently
reviewed publications for that identity. Show the organization, Space, service
and approval time for each option. Show the execution mode and a short
publication reference. Use full references when prefixes collide. Show the
requested resource and scopes separately from the effect of the decision.
Require an explicit choice even for one
result. A name, list position or previous catalog selection cannot identify
the approved publication. Explain in English, Russian and Spanish that the
owner must still approve access.

### First work sign-in for an existing personal account

A signed-out browser and a personal session without team proof can both
reach the work sign-in choice. Only a GET accepted by OpenIddict can issue
a short-lived navigation receipt. Its protection purpose includes the digest
of the exact local request. A changed request, a POST or a direct sign-in
cannot create that receipt. The work provider and the application continue
to use their existing validation paths.

After the verified email matches an existing account, keep the destination
protected in a [single-use Orleans activation](../../src/Korat.Grains/WorkAppReturnGrain.cs)
for at most ten minutes. Its loss requires a restart from the client. No
session or application permission depends on it. The prompt URL fragment
contains a fresh random identifier. The matching header, latest browser
attempt and protected pending link must agree. Confirming or cancelling
clears only that prompt's protected payload. Hosts with the older protocol
cannot process the new prompt. Deploy the frontend and backend together.

Explicit confirmation creates an account session. A second explicit work
sign-in supplies team proof. The continuation lives only in the current
view and is omitted from the prompt URL, browser storage and query cache.
When resuming, OpenIddict checks the request again. A same-origin recheck
can be necessary before the browser sends the strict proof cookie. The
employee must still choose a service and submit a separate decision.

### One attempt per member form

GET creates no decision or pending database row. A protected
`korat_member_attempt` covers **all** options in this form. It contains
a fresh attempt ID, the deadline and a digest binding the request,
registration, version and browser identity. Each `korat_publication`
value is separately protected for a different purpose. It binds the
publication ID and its approved fingerprint to the same attempt ID.
The attempt expires at the earlier of five minutes from issue and the
original SSO proof deadline. A fresh GET issues a new attempt.

On POST, validate antiforgery and recheck the original application, redirect,
state, PKCE, scopes and resource. Require the same account, SSO login and
browser session. A new session for the same person must start over. Reject
mixed or ambiguous submissions. Keep the owner's `korat_space` form separate.
Never copy a member payload or selection into an antiforgery retry URL.
If the session ended after GET, return a local 403 asking the employee to
start over in the client. A sign-in redirect would lose the original POST.

| Form action | Required outcome |
| --- | --- |
| `member_confirm` | Require one `korat_publication` from the protected set. Revalidate it, commit the decision and show a localized receipt stating that no connection or access was granted. The browser stays on the site. |
| `member_request` | On an eligible, separately protected form, commit the consent and one service request together. Link the employee to the catalog. No successful OAuth callback. |
| `member_activate` (employee pilot and isolated tests) | Confirm a single owner's approved version with a separately protected form. Return a code only after committing the complete decision. |
| `member_deny` | Accept cancellation without a selection. Commit a denial for the whole attempt before returning OAuth `access_denied`. Choosing another row cannot replay that form. |
| Invalid, stale or repeated submission | Do not save a new approval or fall back to owner authorization. Handle member validation failures locally with a 400, 403 or 409 and no stale listing data. Earlier OAuth validation can reject the request before the form handler runs. |

### Durable decision

Recheck the selected publication under the write transaction. Rebuild the
[recipient's authority](../../apps/Korat.Cloud/Web/Spaces/PublicationAuthority.cs)
using the live organization, Space binding, accepted assignment, membership
generation, publisher, reviewer, candidate and
[pinned source](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Sources.cs).
A successful catalog read in an earlier transaction cannot authorize the
write. Recheck deadlines after lock waits.

Use the attempt ID as the PostgreSQL primary key for each
[decision](../../src/Korat.Persistence/MemberConsentDecision.cs).
Commit the decision and its audit entry together. Concurrent confirmations
for different options and a race between confirmation and denial can commit
at most one decision across replicas. Keep the decision revision distinct
from the approved candidate and from the application registration. Check both
the public client ID and the internal application ID against the live row.
A deleted and recreated application cannot inherit a decision. Startup
preserves the version when the seeded registration is semantically unchanged.
Callback strings are compared exactly without regard to order. An actual
registration update invalidates the original form and requires a new request.
Save the actor,
login, registration ID and version, request digest and timestamps. Only an
approval carries the selected organization, Space, binding, assignment,
membership generation, publication, candidate and fingerprint. A denial
has no target.

Keep raw browser credentials, protected form values, OAuth state and PKCE
material out of the decision and audit log. The decision expires with the
attempt. The server rejects expired forms even if a tab stays open.
Unsubmitted forms need no cleanup. This stage adds no automatic purge of
decision rows. Keep them until all replicas reject the original forms,
including any clock skew. Set a retention policy for expired decisions and
audit history before wider use.

A receipt-only confirmation (`member_confirm`) ends at a browser receipt. The initiating OAuth client can
still be waiting for a callback. This path creates no OpenIddict
authorization, code, token, service session, owner request or grant.
The [DCR cleanup job](../../apps/Korat.Cloud/Maintenance/DcrRegistrationReaperService.cs)
can still remove a registration without a valid OAuth authorization.

### Operational logs

The [browser registration](../../apps/Korat.Cloud/Web/Oauth/BrowserAuthorizationRegistration.cs)
sets a warning floor for OpenIddict server and ASP.NET request-start logging.
Information-level events can include the entire form or URL. Do not override
these filters with provider-specific request logging. Remove query strings,
cookies and request bodies at the reverse proxy and from any additional
telemetry exporters. Check the actual sinks independently. The local
[provider test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ConsentLogging.cs)
covers the application's standard logging configuration. The
[Sentry callbacks](../../apps/Korat.Cloud/Observability/SentryScrub.cs)
discard authorization form data, cookies and query parameters on the
authorization route. The [serialization tests](../../tests/Korat.Auth.Tests/SentryScrubTests.cs)
also exercise referrers, structured tags and breadcrumbs. These callbacks
do not change the canonical audit details.

### Rollout and rollback

1. Leave `Organizations:MemberConsentEnabled` off by default. Apply the
   [additive migration](../../src/Korat.Persistence/Migrations/20261214102027_AddMemberConsentDecisions.cs)
   through the [existing migration step](../../apps/Korat.Cloud/Program.cs)
   before enabling the form. Use one designated migrator for a cluster.
   Keep existing owner authorizations and grants unchanged.
2. For a controlled test, use the same PostgreSQL database and Data Protection
   key ring across participating replicas. Require `Organizations:Enabled`,
   `Organizations:LinkedAccountsIssuer` matching `Sso:Issuer` and a working
   SSO scheme. Set `Organizations__MemberConsentEnabled=true` only on replicas
   running the compatible version on the isolated installation.
3. To roll back, disable the switch on every replica and drain in-flight
   requests. Verify a previously rendered member form cannot commit and
   owner consent still works. If the employee pilot ran here, follow the
   [pilot stop procedure](../operations/member-pilot.md#stop-or-roll-back)
   before disabling its prerequisites. Leave the additive schema and audit history
   in place. The down migration refuses to drop unexpired replay records.
   An empty table cannot rule out outstanding, unsubmitted forms. Wait for
   them to expire before re-enabling, even after a brief rollback.

### Before issuing member credentials

Keep the owner and calling subject separate throughout ASP.NET Core and
Orleans. Derive the [consumer](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpConsumerIdentity.cs)
from the public client ID, **calling user** and Space. The same registration
gives the owner and employee different consumers. The same employee can
derive the same consumer after rejoining. Neither this identifier nor a
permanent authorization lookup proves membership continuity.

Bind each authorization to the exact consent revision. Require a
current registration, login, membership generation, assignment and review
when redeeming a code, refreshing or reconnecting. Preserve signed Space,
scope and exact audience checks. A revoked client or suspended membership
cannot refresh. Keep issuance disabled until steps 3 and 4 are enforced.

## 3. Request owner review

[Issue #21](https://github.com/korat-ai/mcp-hub/issues/21#issuecomment-7696047217)
adds an optional decision for one employee, application and reviewed service.
The employee begins in the application at the shared `/mcp` resource. A GET
creates nothing. A catalog click cannot supply a verified OAuth context.
The form names the owner and displays the exact permissions. The owner's
other authorization flows stay separate.

Use `member_request` only for a pre-registered public client with an explicit
literal registered redirect. If multiple callbacks are registered, number
them from one within that registration version. Show the matching number in
the preview, employee row and owner review. Validate against the URI digest
on the server. The number is a visual aid. Never accept it from the browser.
An inferred callback, an ephemeral port that differs from the registration
or a dynamic registration can only produce a consent receipt. Dynamic clients
with no valid authorization can be reaped before the review ends.

The [workflow](../../apps/Korat.Cloud/Web/Oauth/MemberConsentWorkflow.cs)
uses a separate protection purpose and the original short deadline. Enabling
a switch cannot upgrade a receipt or an already opened confirmation form.
Cancellation denies the attempt and creates no request. On submission the
[transaction](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Consent.cs)
writes consent, request and chained audit events together. If the reply is lost,
refresh the employee queue before starting another attempt.

### Return from the same application

When the application times out, start a new authorization attempt. The
[validated GET](../../apps/Korat.Cloud/Web/Oauth/MemberConsentWorkflow.cs)
can show the status of earlier requests even after their original forms
expire. State, PKCE and the protected attempt remain specific to this visit.
The catalog URL takes no OAuth parameters.

1. Use the existing SSO and request gates on the shared address. Only
   the exact pre-registered public callback qualifies. Leave receipt-only
   clients and the separate owner form on their existing paths.
2. In the [catalog read transaction](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Overview.cs),
   verify the public registration, internal ID and version. Load requests
   for this employee and linked login, limited to visible publications,
   resource, callback digest and offline scope. Fetch the registration and
   candidates in batches in the same repeatable-read snapshot.
3. [Compare](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Requests.cs)
   the exact current authority, reviewed service, participant bindings and
   decision. A pending request or an unused approval can match only within its
   original 24 hours. Once the employee has confirmed it, the same request
   matches for as long as its access lasts. Reject ambiguity. Compare the
   deadline with the clock after the query completes, including when the clock
   moved backwards during a database wait. Before returning HTML, recheck
   directory freshness for all participants, SSO proof, attempt and the same
   deadlines. Discard the rendered page if the clock has regressed since the
   decision check. Reads do not expire, renew, consume or approve a request.
4. Show the publication reference, status and original UTC deadline. For a
   confirmed request, say that access lasts until it is revoked.
   For each matched row, show the full request ID from the verified match
   in the same hyphenated format as the employee's request history. A second
   request for the same publication has a different ID. Omit the request
   reference on unmatched choices. Keep it out of URLs, form values and
   selection keys. It serves only to identify the record on screen.
   Never issue a new-request selection key for a match. Offer **Connect**
   separately for an eligible, unused pilot approval. Leave choices unselected.
   When all publications match, omit the new-request selection instructions
   and send action. Cancel denies only the new attempt. Withdrawal remains an
   explicit operation in the catalog. A later visit reflects a concurrent
   decision.

This display is a snapshot. An open page can go stale. The existing
serializable submission and live uniqueness constraint remain authoritative
across replicas. Displayed status, links and form fields confer no access.
Revert the UI and lookup together, drain old attempts and preserve the
queue, browser replay evidence and audit history.

### Three distinct lifetimes

| Record | Clock and effect |
| --- | --- |
| Browser attempt | Up to five minutes and bounded by the original SSO proof. Only the original browser can submit it. |
| [MemberServiceRequest](../../src/Korat.Persistence/MemberServiceRequest.cs) | 24 hours from submission, including any approval. Normal logout or form expiry leaves review possible. Each read and decision requires the caller's own current SSO proof. |
| Activation | An internal transaction binds a fresh decision to one approval within the original 24 hours. The access it creates has no end date of its own and lasts until it is revoked. It never outlives the assignment. The browser, exchange and runtime require explicit pilot opt-in on the normal host. |

Pin the employee account and linked login, membership generations, organization,
Space, binding, assignment, owner identity and administration epoch. Also pin
the publication, candidate, source revision, definition digest, execution
binding, mode, publisher and reviewer roles. Store the public and internal
application IDs, version, exact resource, callback digest and whether
`offline_access` was requested alongside `korat:mcp`. Preserve a unique link
to the originating receipt. Do not copy browser secrets or the redirect URL.

The [owner review](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Requests.cs)
uses the owner's own authority to verify the recipient. Rebuild the current
publication on reads and writes. Loss of a required role, login, reviewed
profile or source closes the old path. Replacing a registration invalidates
its requests permanently, including deletion and recreation under the same
client ID. A database trigger marks affected rows. For a still-eligible
employee a short-lived flag explains the need to restart. It contains no old
registration or service data.

Only one pending or approved request can exist for a given publication,
client, resource, callback digest and scope set. Replays cannot extend the
deadline. A read projects overdue live rows as expired. A replacement
submission retires an overdue match and audits the transition in the same
transaction. An owner can approve or deny a pending row exactly once.
The employee can withdraw a pending or approved row. When withdrawal races
approval, accept the original reviewed version for that same row. This
cannot target a replacement or reverse a denial. Recheck time and authority
after locks and before commit. Audit failure rolls back all writes.

### Request API

Use a verified organization SSO browser session under
`/api/organization-sharing/service-requests`. Responses are private and
non-cacheable. Mixed bearer and browser identity is rejected. Neither route
requires a personal Space for the employee.

| Request | Response |
| --- | --- |
| GET | Current account, sent and received rows and a registration change hint. For approved rows in a pilot, `confirmation` is `returnToApp` for a fresh attempt, `confirmed` for a saved confirmation, `otherConfirmed` for an existing confirmation with other scopes, or `unavailable` when ineligible. A missing or null field gives no guidance. Omit stale or unrelated rows. Revalidate the account and selected row before a write. |
| POST `/{id}/approve` or `/{id}/deny` | Bound owner only. Require antiforgery, expected `accountId` and `version` in JSON. Return 204 on success. |
| POST `/{id}/withdraw` | Bound employee only. Same body and protections. A withdrawn approval stays withdrawn after sign-in. |
| POST `/{id}/revoke` | Bound Space owner only. Same protections, with the expected account and exact approved version. A successful 204 closes this approval. Check earlier work separately. |

Use 400 for malformed commands, 401 or 403 for sign-in problems, 404 for
absent or unavailable targets and 409 for a stale version, account or
expired decision. On conflict, rate limiting or an unknown outcome, read
again before retrying. The audit event `organization.member_service_request`
identifies the acting account, request, Space, publication, candidate and
bounded action. Preserve operator evidence for database invalidations.

### Revoking one approval as owner

In [#322](https://github.com/korat-ai/mcp-hub/issues/322) Marina can stop
Anna's app from using one service without removing Anna from the Space.
The received queue can include `canRevokeApproval: true` for a current,
approved request. The action stays hidden on an older server. Confirmation
in the employee's app can change without changing the approved version.
Refresh the exact choice before submitting. If its confirmation, scope,
registration, participants, displayed names or version changed, review
the new facts first. After submitting, match a receipt by the original
request, participants, registration, service revision, scope and timing.
Allow display names to change while waiting. After 204, require the
matching withdrawn row with a changed version before showing its result.
After 404 or 409, a fresh matching approval can clear the outstanding
attempt even if an older replica omits the action. Read again after an
uncertain response. Never resend the choice automatically.

The [decision](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Requests.cs)
requires the owner's own current SSO identity, current authority over
the publication and the original employee, registration and approved
request. The owner cannot act on the earlier pending version. The button
and the response field confer no authority. The decision covers any
confirmation of this exact approval, including a concurrent one.

In the serializable transaction, lock the same request touched during
[confirmation](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Activation.cs).
When confirmation commits first, retry a serialization conflict with a
fresh snapshot. Before rotating the request version, [retire](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Retirement.cs)
only its live issuance with reason `owner_revoked` and the owner's ID.
Keep an earlier retirement intact. If revocation commits first, the
employee cannot use that approval. Neither path closes membership or
another service's grant. An unissued approval has no cleanup to schedule.

Preserve the original decision, record `revoke` and the owner in request
audit and use the existing `withdrawn` status in both inboxes. The status
alone does not identify who closed the request. The [completion check](member-removal-history.md#employee-withdrawal)
belongs to the original request, even after reissue. No new migration or
permission to publish is involved. See the [operator check](../operations/member-pilot.md#revoke-one-approval-as-owner).

### Request rollout and reversal

1. Keep `Organizations:MemberRequestsEnabled` off by default. Follow the
   [consent prerequisites](#rollout-and-rollback), including shared keys,
   PostgreSQL, linked issuer and configured SSO. Drain writers and snapshot
   the database. Apply [20261214110338_AddMemberServiceRequests](../../src/Korat.Persistence/Migrations/20261214110338_AddMemberServiceRequests.cs)
   before deploying the new writers. It adds a table and a trigger on the
   OpenIddict application registry. Verify the trigger and migration history.
2. After all replicas run the reviewed version, opt into the
   [isolated exercise](../operations/reviewed-services.md#service-request-trial)
   with `Organizations__MemberConsentEnabled=true` and
   `Organizations__MemberRequestsEnabled=true`. A restart preserves requests
   for a semantically unchanged seeded registration. Changes to that
   registration invalidate the earlier request.
3. Disable requests on all replicas and drain writes for rollback. Existing
   authorizations and consent-only behavior remain available. Preserve request
   history and withdrawals. Schema downgrade rejects a nonempty table.
   Wait for old form attempts to expire before reenabling. Disabling the
   feature does not revoke a decision. Review validity, retention, queue
   sizing and backup restoration before broader use.

#### Upgrade to access without an end date

Apply [20270102125730_KeepMemberAccessUntilRevoked](../../src/Korat.Persistence/Migrations/20270102125730_KeepMemberAccessUntilRevoked.cs)
before the new version starts to issue access. It replaces one check
constraint so that an approved request can be withdrawn after its 24 hours.
It changes no rows. Running an older version on this schema is not supported.
Go forward with a fix instead.

The down migration refuses to run while the database holds access without an
end date or a withdrawal later than 24 hours after submission, including
records of access already revoked. It changes nothing in that case. Keep the
schema and the history in place.

### Internal activation and withdrawal

The [isolated consent host](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ConsentHost.cs)
can compose the [activation writer](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Activation.cs)
with OpenIddict. The normal host registers the member issuer only when the
[configured pilot](../operations/member-pilot.md) passes startup checks.
Owner approval and receipts grant no credentials. An eligible employee must
confirm from a fresh attempt in the original application before exchange.

1. Start one serializable PostgreSQL transaction on a fresh scoped context.
   Require a new attempt and a fresh request digest for this account and
   registered application, including after a denial. Verify both the original
   decision and the live employee, linked SSO login, exact callback, resource,
   scopes, approved version, service and assignment. The caller must provide
   a validated command. The browser checks below are mandatory.
2. Lock the approved request after the registration and publication. Touch
   its database row without changing the version on the employee's card.
   A concurrent withdrawal with an older snapshot must retry or fail,
   even if the new activation was invisible to its first read.
3. Preserve the original receipt. Stage a new consent revision, a permanent
   [consumption record](../../src/Korat.Persistence/MemberActivation.cs),
   the exact assignment path, one grant and the existing audit events.
   Use the public client ID to derive the consumer. Pin the internal
   application ID on the [OpenIddict authorization](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActivationAuthorization.cs)
   in the same EF context. The member kind and opaque activation ID identify
   this authorization. The owner lookup property is absent. The principal
   carries the Space. Only explicitly approved offline access is included.
4. Save, read the linked rows back, recheck authority and deadlines, then
   commit. Send audit mirrors only after success. A failed or uncertain commit
   must never return a code or cause an automatic second issuance. The
   standalone writer stages a principal. The issuer coordinates code creation.
5. [Withdrawal](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Retirement.cs)
   retires that activation, grant, authorization and associated token metadata
   in one transaction. Only the employee can also present the original
   reviewed version. A late withdrawal cannot affect a new request.
   A new submission retires an expired matching request. It is refused while
   access confirmed from the earlier request is live. A new activation
   can retire a conflicting expired path, invalidated registration or an
   exact assignment permanently closed before the replacement request.
   A live or ambiguous conflict blocks replacement. Preserve the spent
   request link after revocation. A revoked row with no
   `InvalidationCompletedAt` identifies outstanding cleanup for that activation.

An authorization ID is historical. Registry cleanup must not erase the
record of consumption. Before enabling issuance, require a live authorization
and application at every use, bind exchange and refresh to the same decision,
and implement precise session invalidation across replicas. Display spent
approvals in the inbox and picker. A lost callback must require withdrawal
and a new request. Never recover a missing binding from the queue.

### Expire access when the employee is away

Confirmed access has no end date. Its activation stores
`ExpiresAt` as `infinity`, as an unbounded assignment path already does in
`PathExpiresAt`. The 24-hour deadline of the request limits only its review
and confirmation. After that the owner can still revoke the approval and the
employee can withdraw the request at any time.

An activation that stores the deadline of its request ends with it. Nothing
extends it. A check accepts exactly these two values. Any other deadline is a
mismatch and closes access.

Check access at each use. The earlier of the activation deadline
and the employee assignment deadline ends access, including at equality.
A short access token can expire while the approval still permits renewal.
An app with `offline_access` can renew for 14 days after its last renewal.
After that, or without that scope after one hour, the access is still live but
the app needs a new request, since an approval is consumed only once.
The [background worker](../../apps/Korat.Cloud/Maintenance/MemberExpiryService.cs)
records expired activations even when no one returns to the catalog.

The worker is off by default. For an isolated PostgreSQL trial, enable
`Organizations__MemberExpiryEnabled=true` on one silo after applying
the existing member invalidation migration. It runs independently of the
consent and request flags. Leave employee issuance disabled. Disable this
setting and restart to stop further sweeps. Committed retirements and
pending invalidation work survive that change.

1. On the first tick after 30 seconds, capture the highest activation ID.
   Each [page](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Expiry.cs)
   inspects up to 64 keys in primary key order, including live and already
   retired rows. Wait one second between pages and 30 seconds after a pass.
   New keys behind the cursor or above the upper bound wait for another pass.
2. For each due row, open a separate serializable transaction. Lock the
   matching request and activation in that order. Recheck the organization,
   original version, assignment, employee, grant, service and deadline.
   Retry [serialization conflicts](https://www.postgresql.org/docs/16/transaction-iso.html)
   or a deadlock up to three times. Use a three-second
   [limit per lock wait](https://www.postgresql.org/docs/16/runtime-config-client.html#GUC-LOCK-TIMEOUT).
   Request cancellation after eight seconds per candidate or 15 per page.
3. Revoke the matching grant and authorization family. Keep the historical
   request and mark the activation expired. Record a single internal event
   as `member-expiry` with no human revoker. The existing trigger schedules
   invalidation for this organization and activation in the same commit.
   Send the audit mirror only after commit. A failed row rolls back and the
   next page advances past it. Retry it on the next pass.

The cursor is in memory. Restart scans from the beginning. Large histories
and repeated restarts can delay cleanup. Before promising a tenant deadline,
measure backlog, add indexed per-organization scheduling and rehearse its
migration and recovery. A queued invalidation still needs independent
confirmation that the receiver stopped. The sweep never marks it complete.

The [deadline tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.Expiry.cs)
use a finite stored assignment for the short-path case. Current publication
approval supplies an unbounded path. [Concurrency](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ExpiryRaces.cs),
[worker recovery](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ExpiryWorker.cs)
and [renewal](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ExpiryRenewal.cs)
run on synthetic data with migrated PostgreSQL. They do not establish
production timing or end-to-end client delivery.

### Confirm an approved publication in the isolated host

The pilot uses the same confirmation flow. [Returning employees](../../apps/Korat.Cloud/Web/Oauth/MemberConsentWorkflow.Activation.cs)
use a fresh GET and antiforgery POST at `/connect/authorize`. Require the shared
resource, a verified public registration with its literal callback, code response
in the query, nonblank state and a canonical S256 challenge. A separate form for
each eligible approval shows the client, employee, service, reference, expiry
and optional renewal. The other choices, cancellation and owner form stay
separate. There is no automatic selection. The activation attempt and
`korat_activation` use distinct Data Protection purposes. They share the
page's attempt ID, so confirming or cancelling spends the page. Bind the option to
the publication fingerprint, request ID and approved version. Reject mixed
selections and refuse to copy any protected fields into a retry URL.

Preserve the digest of the complete OAuth request. In addition, when the
browser supplies state and S256, store separate SHA-256 digests of each
value scoped to the account and internal registration in
[`MemberConsentProofs`](../../src/Korat.Persistence/MemberConsentProof.cs).
This also covers denials. A changed parameter or new form cannot make
either value fresh. Require evidence for the original request and repeat
the freshness check inside the serializable write. A receipt from before
this migration may be read and withdrawn, but cannot be activated. Keep
these rows with the decisions. Do not log any inputs or form values.

The [issuer](../../apps/Korat.Cloud/Web/Oauth/MemberAuthorizationIssuer.cs)
prepares the authorization code in the same scoped PostgreSQL transaction
as the new consent, grant, authorization and audit. Before commit, compare
the exact persisted reference and payload to OpenIddict's prepared code and
check the saved activation and deadlines. Require matching code creation and
expiry timestamps in the store. The code must still be valid after the last
database wait and again immediately before applying the redirect, even when
its lifetime is shorter than the form's. If it expires before commit, roll
back the entire attempt. If it expires after commit, preserve consumption
and suppress the callback. A separate response handler also checks the
committed code, client callback and state.
Treat any missing acknowledgement as indeterminate. A bounded second
connection checks whether the exact activation and code are visible for
diagnostics only. Never use that read to authorize a callback or replay
the transaction. A confirmed commit can survive a lost redirect.
An interrupted or repeated confirmation returns no OAuth response. Where
possible the local page directs the employee to check the app and catalog.
A spent approval never offers the connect action again.

[Fault tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.Issuer.cs)
include a deferred database failure, a missing commit handler, response loss
and a simulated loss of the commit acknowledgement. The
[two-host tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ConfirmationExchange.cs)
use independent TestServers with shared keys and PostgreSQL. They authorize
on A, exchange on B, rotate on A when requested and check withdrawal.
These are synthetic browser identities and normal, sequential exchanges.
They do not establish live SSO, network-failure recovery, runtime admission
or safe use through every client or replica.

### Check the live binding without a browser

The [internal reader](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.LiveBinding.cs)
answers one question. Does the saved approval still cover this employee,
application, Space and service? Pilot exchange and runtime admission require
the current binding, including the configured pilot scope. The browser gates
and owner checks stay in force.

1. Supply the activation and authorization IDs, account, internal application
   ID, public client ID, Space and target server. These are constraints on
   the lookup. A future caller must first authenticate its principal, verify
   the member kind, issuer, subject, presenter, signed audience, resource and
   scope, and compare the validated intent with the result. An ID by itself
   cannot establish identity.
2. Start a fresh read-only transaction at PostgreSQL
   [repeatable read](https://www.postgresql.org/docs/16/transaction-iso.html#XACT-REPEATABLE-READ).
   Join the activation, both receipts, approval, exact grant and current
   authorization. Check the exact type, properties, scopes and registration.
   Check short form deadlines at each decision time. Enforce the original
   request and assignment deadlines at use time. Never refresh a decision
   just because the employee or application is still known.
3. [Resolve the directory](../../src/Korat.Persistence/EfOrganizationSharing.Publications.cs)
   from the stored SSO issuer, active linked accounts and the specific
   assignment IDs for this publication. Recheck the original owner and
   administration epoch, membership generations, publisher, reviewer,
   candidate, execution identity and source revision. Display labels may
   change. Losing the browser cookie alone leaves this decision unchanged.
   Closing an assignment and inviting the employee again invalidates it.
4. Reconstruct only the saved direct account path. Run
   [the shared policy](../../apps/Korat.Cloud/Mcp/Space/SharedServiceAccess.cs)
   and require a matching grant. Recheck time and directory freshness after
   the final database wait. Missing or inconsistent evidence yields no
   binding. Operational errors and cancellation must stop the operation.
   Do not fall back to ownership, recreate a grant or retry with a different
   activation.

The result describes a consistent snapshot. It can already predate a
concurrent revocation. Never hold this transaction across an upstream
call. Take a fresh decision before each protected operation and after
each wait. Compare the entire result, including activation, assignment
path and execution binding. A matching consumer or service alone is
insufficient. The reader does not establish connectivity, admit a session,
verify an OAuth token or invalidate a running stream.

### Match a validated access principal to its service

[This internal step](https://github.com/korat-ai/mcp-hub/issues/21#issuecomment-7700240824)
binds a validated employee connection to its approved service. Tests use the
same app, employee and Space for two services to exercise isolation.
The configured pilot limits the connection to one reviewed source.

1. Supply the result of successful OpenIddict access token validation, the
   trusted installation issuer and the exact resource being requested. The
   [projection](../../apps/Korat.Cloud/Web/Spaces/MemberAccessEvidence.cs)
   accepts one unambiguous member identity for the shared address. It checks
   the OpenIddict 7.5 principal shape, including the issuer, signed audience,
   presenter, public application, subject, Space, scopes, activation marker,
   authorization, token entry and dates. A principal object or an authenticated
   flag alone cannot establish that validation took place. Review this
   contract when updating OpenIddict.
2. The [reader](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Access.cs)
   matches the access entry and approval in the same snapshot as the live
   binding. Use the restored token entry ID, distinct from the JWT ID. Keep
   the signed activation marker as an independent constraint on the
   authorization ID, which validation can restore from storage. The stored
   request determines the application FK and the exact target service. No
   client-supplied target, token payload or reference value is returned.
   The SQL predicate requires the canonical shape of the
   [reference digest stored by OpenIddict 7.5](https://github.com/openiddict/openiddict-core/blob/7.5.0/src/OpenIddict.Core/Managers/OpenIddictTokenManager.cs#L1041).
   This detects missing or malformed storage metadata. Authenticating the
   presented credential remains the validator's responsibility.
3. Require both the token and approval to remain usable through the last
   database wait. An access scope restricted to MCP may use an approval
   that also included offline access. An access token cannot add offline
   access to a narrower decision. The returned binding describes the original
   approval. It cannot authorize refresh. Resolve the credential again on
   the next use. A previously validated identity can outlive its grant.

[Protocol tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.AccessProtocol.cs)
exercise one synthetic employee with two approved services. TestServer
connects already committed principals to individual PKCE challenges.
OpenIddict performs the code exchanges, optional rotation and access
validation against PostgreSQL. The tests withdraw one approval before code
redemption or after exchange. They verify a fresh denial and a surviving
second connection, including renewal where requested. This fixture does
not expose an HTTP listener or use the product's consent endpoint for
issuance.

### Exchange a code and renew access in the isolated host

The [exchange tests](https://github.com/korat-ai/mcp-hub/issues/21#issuecomment-7702652780)
use two independent ASP.NET Core TestServers with one issuer, ephemeral keys
and one PostgreSQL database. They use reference tokens and zero refresh reuse
leeway. The pilot uses this exchange path with persistent keys and the
configured service scope.

1. OpenIddict validates the client, grant, callback, S256 and reuse rules.
   The [input reader](../../apps/Korat.Cloud/Web/Spaces/ExchangeInput.cs)
   accepts a single validated principal and a single original resource.
   The registered callback and challenge remain on the private refresh
   principal. Renewal needs no new browser verifier. Narrowing access to
   `korat:mcp` leaves the approved offline scope on the rotated refresh token.
2. Before redemption the [coordinator](../../apps/Korat.Cloud/Web/Oauth/MemberTokenExchange.cs)
   opens a serializable transaction on the OpenIddict store context.
   [Current authority](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Exchange.cs)
   includes the exact input, application and authorization. Lock that input
   for update and the related authority rows for shared reading through commit.
   A conflicting change or an uncertain result never restarts this request.
   Library rejection of an already redeemed token can still invalidate that
   family outside the transaction.
3. Members require the original activation, both receipts, proof for the
   approved callback and challenge, and the complete live binding. A valid
   OAuth row can outlive employment or an assignment. Check the directory's
   freshness limit for all four participants even across a database wait.
   Owners require a separate permanent Space authorization and current Space
   ownership. Confirm the exact resource or shared address, exclude member
   activations and preserve the owner's server-granted offline access.
   A failed member lookup never grants owner access.
   Owners may omit the callback on authorization when the client has exactly
   one registered address. Pin its digest to the private code and refresh
   principal only. The code request may omit the address again or repeat it.
   A different address or later ambiguity stops the exchange. Members must
   always specify their callback. Before rollout, account for old implicit
   owner grants that predate this proof. They need a fresh owner confirmation
   or a separate migration plan.
4. Before commit match the redeemed input, returned references, both saved
   output rows when offline, effective scopes, times and response. Before
   writing JSON open a separate read-only snapshot, repeat the decision,
   compare it with the committed result and recheck deadlines. If the outcome
   is uncertain, withhold the response. After a possible commit, attempt to
   retire only the new outputs by ID and verify the result independently.
   Cleanup can remain unknown. Report a refused renewal once without treating
   a policy change as evidence of theft.

The last check establishes a snapshot, not a guarantee about data already in
transit. A later revocation still requires runtime admission, session
invalidation and a fresh decision before delivering each service result.

The [two-host scenarios](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RenewalFlows.cs)
include a colleague using the same service and application, and an owner
using both shared and fixed URLs. After assignment closure, returning
employees need a new assignment, publication, owner approval and confirmation.
The obsolete request cannot be withdrawn by the new membership. Either
[recovery](member-assignment-retirement.md), expiry or a later confirmation
can retire the inaccessible grant for that exact closed assignment.
Old refresh tokens never attach to the replacement.

[Handoff tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ExchangeHandoff.cs)
observe the database from a second connection before and after commit. They
exercise the exact expiry boundary, assignment closure and a simulated lost
commit acknowledgement. The [rotation tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RenewalRotation.cs)
also cover concurrent refresh and ordinary replay. These are in-process
endpoints with synthetic accounts. Live clients and delivery remain separate.

## 4. Enforce one service through delivery in isolation

The [service entry tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceEntry.cs)
exercise the member policy in isolated hosts. The default composition
rejects employee credentials. The configured pilot admits only the matching
reviewed service. Per-tool entitlements remain a separate decision.

### How the registered web entry is tested

[Program](../../apps/Korat.Cloud/Program.cs) and the
[isolated hosts](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RegisteredHost.cs)
use the same [registration and routes](../../apps/Korat.Cloud/Web/SpaceWebEntry.cs),
[browser sign-in](../../apps/Korat.Cloud/Web/Auth/BrowserSignInRegistration.cs)
and [authorization server](../../apps/Korat.Cloud/Web/Oauth/SpaceAuthorizationRegistration.cs).
The application leaves employee issuance and service policies unregistered
by default. The [pilot configuration](../operations/member-pilot.md) installs
confirmation, exchange and both service policies together. It also requires
HTTP coverage, expiry, recovery and completion. The isolated protocol tests
can exercise the same policies with multiple synthetic services.

The [registered entry tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RegisteredEntry.cs)
use three in-process hosts with the same migrated PostgreSQL database, issuer,
temporary certificate, cookie protection and pre-registered client. The identity
provider is synthetic. The owner, employee and reviewer sign in separately.
Verify a pending request, approval without issuance, a fresh S256 confirmation,
exchange on another host, renewal and owner continuity. Test both ways of
ending access. The owner closes the employee's Space assignment, which
prevents admission even with an otherwise valid credential. Separately,
the employee withdraws one request, retiring its authorization. Both
preserve the employee's personal Space. The same employee credential
must fail on the host running the application default.
Repeat with dynamic registration enabled and disabled across the scenarios.

A header-only GET stops before a backend session. After admission, the handler
rejects a missing session or an unsupported response format. Verify both
responses, the mapped route and its limiter. A refusal must remain unchanged
when the response format changes. These GET cases allow no cluster calls
or relay sessions.

The [delayed read test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.OwnerRecoveryRead.cs)
also exercises the registered POST route in both owner URL modes. It uses
an in-process cluster double, a synthetic instruction and local receivers.
After a successful read, the test holds a second result while the owner
removes the employee. The employee receives an empty 404 even after the
result becomes available. The owner and a colleague can still read.
After recovery retires the grant, a fresh request with the old credential
receives an empty 401. Neither response carries the instruction.
This leaves live startup, distributed delivery, remote shutdown and
desktop client acceptance open.

The [source observation test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.OwnerRecoverySource.cs)
keeps the same registered route and checks discovery and execution separately.
Two unrelated entries are present in the test catalog. The employee sees
only the approved read with its exact schema. Discovery records no reads.
Each synthetic source accepts a specific request and records the target
server, backend session, ordinal and a fresh receipt. Compare the full
[instruction](../../sdks/conformance/runbooks-v1.json) and its receipt
against the observation for that session. In a disposable control, returning
the expected document without contacting the source must fail, as must a
different receipt on an otherwise valid response.

Hold the employee's second read at the source, close the assignment,
run recovery and release the result. Verify that the source issued it,
the employee got an empty refusal, and subsequent discovery, retrieval,
initialization and renewal cannot cause another read. Require fresh
successful results on the owner's connection, a colleague's connection
and the employee's personal Space. Identity provider, test client,
cluster lookup, session setup, transport and source remain in process.
This test cannot establish remote delivery, receiver shutdown or
completion of the recovery queue.

Run the focused cases with `dotnet test tests/Korat.Auth.Tests --filter FullyQualifiedName~RegisteredEntry`
using the test suite's isolated PostgreSQL setup.

### What one employee can use

1. Validate the shared address, issuer, audience, scope and reference token.
   A partial member marker, fixed Space URL or missing policy cannot select
   the owner path. The caller is the employee. Keep the Space owner distinct.
2. Resolve the access entry, assignment, grant and asserted source together
   in a fresh read-only snapshot. Two approvals for the same application,
   account and Space share a consumer ID. The
   [service pin](../../apps/Korat.Cloud/Mcp/Space/MemberServicePolicy.cs)
   also identifies the activation, authorization, client registration,
   service, grant and owner. Its comparison digest covers the binding,
   concrete assignment, grant approver and approval time. Fresh database
   reads supply the authority. Neither the digest nor a handle grants access.
3. Send the pin on a dedicated member initialization method. Keep credentials,
   token identifiers and the principal on the request side. The member
   session advertises tools only. Project the approved target before assigning
   names or opening a connection. Drop other services and request-access
   entries before listing or resolving tools. Do not offer resources, prompts,
   subscriptions, the guide or streaming to a member. The owner path retains
   its existing capabilities.
4. Pass [cooperative cancellation](https://learn.microsoft.com/dotnet/orleans/grains/cancellation-tokens)
   into the member grain and admission. On an abandoned initialization,
   interrupt the HTTP wait and request teardown for the exact handle and
   pin. A registration may install an entry even after cancellation.
   Compensate again on late completion and reject subsequent work.
   Recheck eligibility after asynchronous registration and admission, at
   catalog refresh, before sending or retrying a call and after a response.
   Bind the execution source and the grant to the opened session. Only
   confirmed non-delivery allows the existing retry. Keep ordinary grant
   queries separate and never create a pending request on member failure.
5. Before returning a handle or a buffered result, read the original access
   entry again, then compare the current grain binding and check the local
   deadline, including the earliest directory freshness limit of all four
   participants. A newer directory snapshot may advance this limit without
   changing the approved assignment. Drop the response on a failed check.
6. For a member response with a body, [admit the prepared output](member-delivery.md#final-http-response)
   against the original request and reserved handle after the binding lookup.
   This covers initialization, results and JSON-RPC errors. A rejected
   initialization must withhold the handle and conditionally retire it.
   An expired access token can leave the employee's approval valid for a later authorized
   request. A new approval cannot receive the earlier result. Record a
   successful tool delivery only after writing its response.

Each read ends before waiting on another service. These decisions do not
share a distributed transaction across the database, grain and HTTP write.
A withdrawal after admission can race handoff. Bytes already sent
and work already accepted upstream cannot be recalled. A token-specific
change during execution can suppress the HTTP response while the
underlying grant remains current.

### Open an approved service

During [initialization](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.cs),
reserve the employee handle and its [consumer registration](member-consumer-index.md)
in one transaction before starting the receiver. During
[admission](../../apps/Korat.Cloud/Gateways/Admission/SessionAdmission.cs),
reserve a fresh child session ID before looking up or waking a publisher
or opening the backend. Carry the same ID through open. Both writes
serialize with withdrawal. A later approval of the same service gets
separate records. Owner access does not use these reservations.

The [recovery reader](member-opening.md) reconstructs the original
target even when the registry and session table are empty. The isolated
runner uses that evidence to handle interrupted opens after a restart.
Apply the [opening migration](../operations/reviewed-services.md#opening-attempts)
before exercising the isolated employee path.

### Selective invalidation

On loss of the original approval the session stops serving, drops its
routes, queued notifications and pending reads and starts cleanup.
Conditional termination compares the full expected pin in the same
grain turn as the start of teardown. Terminating every session for the
consumer would also interrupt independently approved services.

The [queue](../../apps/Korat.Cloud/Mcp/Space/MemberInvalidationQueue.cs)
uses two PostgreSQL tables. A trigger records a pending revocation in the
same transaction as the activation change. The immutable request identifies
its organization. A schedule orders organizations by due time and ID.
Within one organization an index orders activations by due time and ID.

Closing an accepted Space assignment has a second scheduling path. The
existing credential immediately loses its recipient path. When enabled,
[recovery retires the original grant](member-assignment-retirement.md)
without waiting for a new request or an expiry scan. The current
approval captures one recipient assignment. A second publication, another
Space or a new invitation for the same account has its own identity.

The [owner action](../../src/Korat.Persistence/EfOrganizationSharing.cs)
stores the closure, action receipt and [pending work](../../src/Korat.Persistence/RecipientAssignmentInvalidation.cs)
in one serializable transaction. The effective closure time is at least
the acceptance time and the latest outstanding issuance on that assignment.
This preserves the ordering required for replacement when host clocks differ.
The action record retains the observed clock time. The writer locks approved
requests in ID order, including approvals without an activation. Concurrent
confirmation updates the request row, forcing an older snapshot to retry.
It then verifies all outstanding activations, schedules the organization
and inserts one work item per original activation. A missing or inconsistent
item aborts the change. A duplicate operation returns the original receipt.
Replaying the owner action preserves the claim and both scan positions.
The first actual retirement restarts both scans for that activation.
If a separate writer retired it, a stale worker cannot save its old page.
Subsequent pages keep their positions across retries and owner replays.

For example, service A is issued at 10:00:00. Another host issues
service B at 10:00:02. The owner then closes their shared assignment
at 10:00:01 on the first clock. The effective close is 10:00:02.
If A is requested again at 10:00:01 on a fresh assignment, its
[replacement check](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Retirement.cs)
can verify that order from two historical facts. The owner's action
on the original assignment must fall between A's issuance and the
new submission. Another issuance for the same employee and assignment
must account for the exact later boundary. Without both facts the
early replacement fails. All other approval and consent checks still
apply. The [two-service tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.OwnerTransactions.Clocks.cs)
exercise the successful case and remove each fact in turn.

The session and opening readers each verify the original identity in
their own database snapshot. A closed, accepted invitation must still
match its binding, employee login and generation, publication, request,
activation, consumer and grant. The recovery writer independently verifies
the original scope and claim in its retirement transaction.
Missing or conflicting evidence leaves the work pending.

1. Claim one due organization with [row locking and SKIP LOCKED](https://www.postgresql.org/docs/16/sql-select.html#SQL-FOR-UPDATE-SHARE).
   Give one activation a fresh claim ID and move its due time to the
   claim expiry. Recompute the organization's next turn with a floor of
   current database time. Commit before asking a session to shut down.
2. The [runner](../../apps/Korat.Cloud/Mcp/Space/MemberInvalidationRunner.cs)
   first checks for an outstanding assignment retirement. After that
   transaction it rereads the revoked pair or closed assignment, employee, owner, client, Space,
   organization and service. The queue grants no authority. Each turn
   processes one [page](../../apps/Korat.Cloud/Mcp/Space/MemberSessionInvalidation.cs)
   of up to 64 registry entries, persisted sessions or opening attempts.
   Alternate the registry with database work. Scan sessions before
   reservations. Allow ten seconds for a page and thirty for a claim
   by default. These budgets bound waiting. An operation may outlive a
   cancelled wait.
3. Save the attempted prefix under the same claim ID before expiry, using
   the database clock. Recompute the schedule again. A crash before save
   makes the page replayable after the claim expires. The older worker
   cannot replace its successor's progress. Cancellation by the caller
   abandons the checkpoint. The claim is a scheduling mechanism only.

The legacy in-memory registry assigns increasing positions within a generation. Its
continuation stores numbers and the generation, keeping live handles out
of the scheduling tables. Fix the last position at the start of each scan.
A generation change restarts the registry without resetting the database
cursor. A timeout or generation loss can yield the phase until the next
pass. The database scan uses its own upper bound and [keyset pagination](https://learn.microsoft.com/ef/core/querying/pagination)
by session ID in PostgreSQL order. [Interrupted opens](member-opening.md#resume-after-a-restart)
have a separate position once the session scan ends. This scan also closes
[durable employee registrations](member-consumer-index.md) for verified
openings, even after the in-memory registry disappears. New and late records
behind a cursor are eligible on the next pass. A finished pass waits one minute by default.
Even an empty scan cannot confirm that a remote session has stopped.

This scheduling policy assumes a moving database clock, bounded work and
short lock holds. It allows a second organization to progress despite an
older backlog. Tied timestamps do not guarantee strict round robin. The
[isolated database tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceFairness.cs)
exercise competing schedules. [Restart checks](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceRecovery.cs)
recreate workers around saved pages. [Competing workers](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceWorkers.cs)
check expiry after each row lock and a new approval of the same service.
Neither a locally terminal row nor
successful conditional teardown proves remote disposal. The optional
[completion transaction](member-invalidation-completion.md) rechecks the
whole retired activation in a new snapshot. It records the first verified
completion time and audit event, removes the work item and updates or
retires the organization schedule. When completion is off or any outcome
remains uncertain, the worker continues retrying.

### Resume pending work after a restart

The [hosted recovery service](../../apps/Korat.Cloud/Maintenance/MemberInvalidationService.cs)
is off by default. For an isolated test on a compatible PostgreSQL silo,
set `Organizations__MemberRecoveryEnabled=true` and restart. It can drain
work from earlier revocations when expiry scans, consent, requests and
issuance are all disabled. No employee action starts the service.

The first poll runs after five seconds. Each turn awaits one page in a
[fresh scope](https://learn.microsoft.com/en-us/dotnet/core/extensions/scoped-service)
and requests cancellation after twenty seconds. The worker waits 100 ms
after a saved page to let the queue select the next organization, or five
seconds when idle, after an error or on a lost claim. Shutdown interrupts
the wait. The next worker must respect any remaining lease and resume
from the last committed checkpoint. To stop polling, turn the setting off
and restart. Preserve the queue and its history.

[Composition tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RecoveryComposition.cs)
check real registrations with simulated Orleans calls.
[Recovery tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RecoveryWorker.cs)
interrupt a page, restart the host, deliver a late reply and preserve a
replacement. A [handoff test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RecoveryAfterExpiry.cs)
stops the expiry service, then starts recovery against the same PostgreSQL
database. A lost checkpoint can cause the same conditional operation to
be retried. A failed or late response leaves work pending.
See [external monitoring](../operations/telemetry.md#member-session-recovery).

### Before enabling member traffic

Keep the pilot off on shared and production installations.
Require compatible replicas and rejection of late opens by each receiving peer. Require
durable confirmation of closure or verified expiry enforced by the peer,
including failover tests with late opens and legacy sessions. Measure cost and latency of repeated
policy reads. Exercise the full registered initialization and routing path
and the real client independently. Apply the
[revocation rules](access-lifecycle.md#revocation-and-races) to any future
content and streaming support before advertising it.

The [delivery tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceDelivery.cs)
use test consent, token exchange and a migrated PostgreSQL database. They
invoke the C# handler with a pre-bound outer session. The [local backend
double](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.Fixture.cs)
answers initialization and discovery in memory. The normal catalog refresh
must parse the input schema and read-only hint before the first call.

The [portable example](../../sdks/conformance/runbooks-v1.json) defines
`get_runbook`. The employee sees `runbooks__get_runbook`. Both the backend
double and the HTTP test transport require exactly the example arguments
(`runbook_id` set to `release-rollback`). The [response checks](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.Runbooks.cs)
compare the title, marker and full document in structured content and
the JSON text block. These checks exclude the live application route,
an Orleans cluster, a published SDK process and a client application.

## Evidence by stage

Use an owner who publishes, a separate reviewer and an employee recipient.
Include an unrelated Space and two identically named services.

| Stage | Required observation |
| --- | --- |
| Selection | Exercise the catalog on desktop and mobile in EN, RU and ES. Check the signed-in endpoints against PostgreSQL. Verify the Space and candidate. Repeat after account switch, withdrawal, source replacement, assignment loss, suspension and rejoin. Check personal setup still works. |
| Decision | Submit the rendered form with real antiforgery and PostgreSQL. Switch accounts and sessions, withdraw or replace the selection, revoke an assignment, change roles and cross a deadline. Race two replicas with different choices and try to confirm after denial. Check saved decisions, audit records and absence of credentials and grants. |
| Service request | Race independent sends across two hosts and opposite owner decisions. Withdraw from a stale pending tab after approval. Advance time across a lock wait, fail the audit and restore a changed registration or publication. Verify current permissions remain unchanged and no request leaks to a namesake. |
| Owner compatibility | Exercise the shared and fixed URLs with the switch off and on. Verify the owner can still authorize and a member cannot use a fixed URL. Repeat the member POST after disabling the switch. |
| Confirmed callback | Exercise GET and POST with two accounts, namesakes, stale tabs, reused state or challenge, rollback and lost acknowledgement. Observe saved rows before headers, then exchange on another host. |
| Exchange and renewal | Verify distinct owner and employee consumers, denial on stale authority even with a warm cache, concurrent exchange and refresh, and no new grant on consent. |
| Internal grant | Against PostgreSQL, race two attempts and both orders of withdrawal. Read the authorization through a second provider. Exercise cancelled requests, expired paths, changed services, failed saves and failed commits. Verify rollback, owner isolation and migration reversal. |
| Live binding | Resolve from another scope with no browser proof. Vary one stored fact or expected identifier at a time. Compare two services for one application before and after withdrawal and re-grant. Confirm no credentials, sessions or storage changes. |
| Validated access | Exercise reference access, rotation with and without scope reduction, withdrawal before redemption, mismatched live entries and approval deadlines. Verify the second service remains usable. |
| Runtime | Record filtered discovery and a known synthetic read separately. Revoke during a pending read. Verify suppressed delivery, rejected subsequent use, invalidated cached routes and an unaffected owner call. Repeat with a surviving approved path. |

Test external browser navigation, SSO return, same-origin retry and language
changes with identical service names. A fixture that injects cookies cannot
prove the browser sends a strict cookie after an external redirect.
Record build, client and sanitized outcomes separately. Policy tests cannot
establish endpoint behavior. A protocol harness cannot certify Codex or ChatGPT.
