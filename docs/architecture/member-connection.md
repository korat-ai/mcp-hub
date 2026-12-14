# Connecting a member's client

Design for [#21](https://github.com/korat-ai/mcp-hub/issues/21) and
[#40](https://github.com/korat-ai/mcp-hub/issues/40). At `b5f397a` the
[catalog](personal-catalog.md) lists reviewed services for the signed-in
recipient. [OAuth consent](../../apps/Korat.Cloud/Web/Oauth/KoratAuthorizeEndpoints.cs)
and [Space MCP authentication](../../apps/Korat.Cloud/Web/Mcp/Space/SpaceMcpAuth.cs)
require ownership. Keep that path intact. Ship selection independently.
Enable member connections only when **all** subsequent checks work together
on every serving replica.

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

## 2. Bind the employee's client (proposed)

**Next production change.** Add a member decision to the existing
`/connect/authorize` flow behind a disabled rollout gate. Start with the
client's validated OAuth request for `/mcp`. Offer current eligible listings
in the consent page. A prior catalog selection in the same session can
prefill a choice only if both publication ID and candidate still match.
Require explicit confirmation. Resolve the application from the validated
request and repeat step 1's policy.
Bind the attempt to that application, resource, SSO session, organization,
membership generation, assignment, Space and exact selection. Make it
short-lived and single-use. Show the actual application, account, Space and
service before consent. Reject mismatches on POST. Preserve antiforgery,
PKCE, redirect validation, exact audience, signed Space and scope checks.

Keep the owner and calling subject separate throughout ASP.NET Core and
Orleans. Derive the [consumer](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpConsumerIdentity.cs)
from application ID, **calling user** and Space. The same registration gives
the owner and employee different consumers. A returning employee may derive
the same consumer again. The existing permanent authorization lookup by
subject, application and Space cannot establish membership continuity.
Persist a member consent revision with expiry, bound to the verified login,
generation, application, Space and authorization. Verify the binding and
current eligibility on code exchange, refresh and reconnect. A different
application needs its own consent. A revoked client or suspended membership
cannot refresh. Keep member token issuance disabled until steps 3 and 4
are enforced.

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
| Consent | Use two accounts with the same registered app. Verify distinct consumers, rejected stale exchanges and refresh, and no new grant on consent. |
| Grant | Check denial, expiry, duplicate decisions and a changed candidate while approval is pending. Verify only the intended client and revision gain access. |
| Runtime | Record filtered discovery and a known synthetic read separately. Revoke during a pending read. Verify suppressed delivery, rejected subsequent use, invalidated cached routes and an unaffected owner call. Repeat with a surviving approved path. |

Record build, client and sanitized outcomes separately. Policy tests cannot
establish endpoint behavior. A protocol harness cannot certify Codex or ChatGPT.
