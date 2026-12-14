# Connecting a member's client

[Issue #21](https://github.com/korat-ai/mcp-hub/issues/21) separates a
member's choice of client and service from the owner's permission to use it.
The [catalog](personal-catalog.md) in [#51](https://github.com/korat-ai/mcp-hub/pull/51)
supports selection. The [consent stage](https://github.com/korat-ai/mcp-hub/issues/21#issuecomment-7695174981)
records a decision in the browser. Only Space owners can obtain MCP credentials or
pass [Space MCP authentication](../../apps/Korat.Cloud/Web/Mcp/Space/SpaceMcpAuth.cs).
Keep member connections disabled until every serving replica enforces the
grant and delivery checks below.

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
3. Return only `accountId`, `id`, `name`, `spaceName`, `organizationName`,
   `mode`, `revision` and UTC `approvedAt`. The publication ID identifies the
   assignment of roles and audience. Its single approved `CandidateId` is the
   opaque `revision`. `SourceRevision` tracks the source and `Version` tracks
   concurrent edits. Keep the server locator and execution binding private.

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
A deleted and recreated application cannot inherit a decision. Updating the
registration, including re-seeding it on restart, may also change the version.
In that case a previously opened form must be replaced. Save the actor,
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

A confirmation ends at a browser receipt. The initiating OAuth client can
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
   running the new version. Keep production off pending steps 3 and 4.
3. To roll back, disable the switch on every replica and drain in-flight
   requests. Verify a previously rendered member form cannot commit and
   owner consent still works. Leave the additive schema and audit history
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

Bind any future authorization to the exact consent revision. Require a
current registration, login, membership generation, assignment and review
when redeeming a code, refreshing or reconnecting. Preserve signed Space,
scope and exact audience checks. A revoked client or suspended membership
cannot refresh. Keep issuance disabled until steps 3 and 4 are enforced.

## 3. Approve one service (proposed)

Offer **Request access** only for a currently eligible recipient with a
verified, consenting client and a working approval path. The
[policy](../../apps/Korat.Cloud/Mcp/Space/SharedServiceAccess.cs) can return
`Requestable` even without consent. That value alone cannot enable the action.
Show the owner the recipient, registered application, Space, service, approved
candidate, execution mode and requested scope. Require an explicit decision.

Revalidate the owner and original request in the decision transaction. Persist
the grant and `MemberGrantBinding` together with the consent revision, reviewed
publication and approved assignment paths. Record a safe audit event. Reject
stale or conflicting decisions. Never construct a missing binding during use.
Denial or expiry leaves execution closed.

## 4. Enforce through delivery (proposed)

On discovery, backend admission, dispatch, retry and delivery, rebuild the
decision from current authority. Preserve ordinary admission and stricter
tool rules. Filter before exposing names, counts or request options. Cover
tools, resources, templates, prompts, subscriptions and notifications,
including cached routes and existing streams. Deny on unknown authority.

Capture `DeliveryApproval` at dispatch. After each wait, recheck the same
grant, client, consent revision and reviewed publication before releasing
data. A replacement grant cannot receive a pending result. Discard cached
discovery and close affected sessions and subscriptions on revocation. Apply the
[revocation rules](access-lifecycle.md#revocation-and-races) even when
session invalidation is delayed. Revoke only affected bindings. Retain access
through an independently approved surviving path. A rejoin or recreated
assignment cannot restore the old path.

## Evidence by stage

Use an owner who publishes, a separate reviewer and an employee recipient.
Include an unrelated Space and two identically named services.

| Stage | Required observation |
| --- | --- |
| Selection | Exercise the catalog on desktop and mobile in EN, RU and ES. Check the signed-in endpoints against PostgreSQL. Verify the Space and candidate. Repeat after account switch, withdrawal, source replacement, assignment loss, suspension and rejoin. Check personal setup still works. |
| Decision | Submit the rendered form with real antiforgery and PostgreSQL. Switch accounts and sessions, withdraw or replace the selection, revoke an assignment, change roles and cross a deadline. Race two replicas with different choices and try to confirm after denial. Check saved decisions, audit records and absence of credentials and grants. |
| Owner compatibility | Exercise the shared and fixed URLs with the switch off and on. Verify the owner can still authorize and a member cannot use a fixed URL. Repeat the member POST after disabling the switch. |
| Future credentials | Use two accounts with the same registered app. Verify distinct consumers, rejected stale exchanges and refresh, and no new grant on consent. |
| Grant | Check denial, expiry, duplicate decisions and a changed candidate while approval is pending. Verify only the intended client and revision gain access. |
| Runtime | Record filtered discovery and a known synthetic read separately. Revoke during a pending read. Verify suppressed delivery, rejected subsequent use, invalidated cached routes and an unaffected owner call. Repeat with a surviving approved path. |

Test external browser navigation, SSO return, same-origin retry and language
changes with identical service names. A fixture that injects cookies cannot
prove the browser sends a strict cookie after an external redirect.
Record build, client and sanitized outcomes separately. Policy tests cannot
establish endpoint behavior. A protocol harness cannot certify Codex or ChatGPT.
