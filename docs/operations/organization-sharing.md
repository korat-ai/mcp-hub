# Team sharing pilot for PostgreSQL

This opt-in workflow covers organization enrollment and assignment to a Space
([#20](https://github.com/korat-ai/mcp-hub/issues/20) and [#21](https://github.com/korat-ai/mcp-hub/issues/21)).
The user who owns the personal Space stays its owner. Accepting an invitation
creates an assignment to that Space. The member still needs independent client
consent and tool authorization. OAuth and MCP access are owner-only by default.
The separate [employee connection pilot](member-pilot.md) can admit an
employee after owner approval and fresh confirmation in the registered app.

## Before enabling the pilot

1. Use an isolated HTTPS installation with PostgreSQL and one trusted OIDC
   issuer. Apply the directory migration and then `20261214071153_AddOrganizationSharing`
   with the regular migration process. Keep the feature off until all web nodes
   agree on the schema, issuer, synchronized time and Data Protection key ring.
2. Confirm the origin of **every** existing `KoratSso` link before opting in.
   Historical external logins identify the provider and subject without storing
   an issuer per row. If links came from different authorities, or their origin
   is unknown, leave sharing disabled. This pilot has no issuer migration.
3. Configure the existing `Sso:Issuer`, `Sso:ClientId` and `Sso:ClientSecret`
   through the installation's normal settings and secret store. The callback
   path is `/signin/korat/callback`. Set `Organizations:LinkedAccountsIssuer`
   to the verified HTTPS issuer, matching both the configured authority and the
   token's issuer exactly, including any trailing slash. Set `Organizations:Enabled`
   to `true` and restart the web nodes. Disable by default for general use.
4. The first committed change records the authority in `OrganizationSsoAuthority`.
   A different issuer cannot manage these assignments, even when its subject
   strings coincide. This guard covers sharing only. Do not rotate the site's
   issuer without a separate migration of personal sign-in and account links.

The API is absent on in-memory installations, with incomplete configuration
or while disabled. A normal browser session also needs a short-lived proof
issued at completion of a verified OIDC exchange. It is tied to the session,
user, login record, issuer and subject. An email address, a bearer token or a
linked account alone cannot satisfy this check. After ten minutes sign in
through SSO again. This window measures the local exchange. The identity
provider controls MFA and may reuse its existing session.

## Start from a signed-out browser

Open the registered app in a fresh profile. On the Hub sign-in page choose
**Sign in with a work account**. After sign-in, check the original app and
Space or service before approving anything. Repeat in a separate profile
for the other account. An existing saved consent may keep its original date.

If the verified address already belongs to a personal account, check the
account and provider before linking them. You can cancel. After confirming,
choose **Continue with your work account** and complete work sign-in again.
If prompted, recheck shared publications from the application page. Check
that the original application and personal Space are still yours. You have
not approved a service or sent the owner a request by linking accounts.

Use the latest tab. When the prompt expires, a server restarts, or an old
page cannot resume, reopen the connection from the original application.
If the link already succeeded, sign in with the work account. Do not create
another personal account. Deploy the matching web files and server together
on each replica. Allow unfinished prompts to restart during an upgrade.

The public `GET /api/auth/signin-options` returns only the Boolean
`workSignIn`. It describes this installation's team sharing setup. It does
not check the identity provider's availability or anyone's membership.
If the option is missing, check the setup above and reload the page.
The existing sign-in methods remain available while this check loads.

## Walk through one assignment

1. Use two separate browser profiles. In **Account → Team sharing**
   (`/app/account/sharing`), the recipient copies their account ID and shares
   it with the owner by a trusted channel. Verify the person's identity there.
   The identifier itself conveys no rights.
2. The owner enables sharing on a Space they own. Create a named organization
   or select one the owner administers locally. Only the current owner with
   local administrator rights can issue an invitation for this binding.
   On the active Space card, check **Space ID**, **Organization ID** and
   **Space binding ID**, even if you administer only one organization.
   When reviewing a publication in **Services → Review workflow**, match
   the binding ID to this card and **Recipient** to the accepted account.
   If a value is missing or differs, refresh and verify the assignment
   before continuing.
3. Invite the recipient by account ID. Pending invitations expire in seven
   days. The recipient can accept or decline each one individually. An
   invitation is bound to a specific account link. The first acceptance can
   enroll a local member. Once managed synchronization has started, the
   directory must already contain an eligible member.
4. Repeat for a second Space. Compare the full account ID and Space in the
   list and the confirmation dialog. Two people may share a profile name.
   Cancel once and check focus returns to the selected row. Revoke the first
   assignment and refresh both profiles. Only the second assignment should
   remain. Withdrawal wins even
   if the recipient accepts a pending invitation while the dialog is open.
   A closed invitation cannot be reused. Revocation leaves the organization
   member, other Spaces and personal ownership intact.
5. If an owner link or administrator role changes, an old binding can become
   inactive. After restoring the same owner's authority, close outstanding
   invitations, revoke assignments and turn sharing off. Enabling it again
   creates a new binding. Reissue invitations as needed.

## Choosing the right person

An active owner can see an optional profile name beside a colleague's
account ID in **Team sharing**. The name is editable. Use the verified ID
to distinguish people with the same name. A pending invitation, a binding
waiting for reset or an unavailable profile shows just the account ID.
When in doubt, cancel and check the ID with the colleague.

At first work registration, the browser sign-in handler prefers a usable
mapped display name and otherwise checks the standard OpenID Connect
`name` field. If neither field supplies a suitable name, the work profile
stays unnamed. The signed-in employee can still see
their own address in the account header and set a display name in
**Profile**. A later sign-in leaves that choice and existing Space titles
alone. Earlier titles may contain an address. Check them before sharing.
Display names have no role in matching accounts or authorizing access.

For both personal and work sign-ins, a new Space keeps the initial
displayable name in every language. Without one, it gets a neutral title
such as **Korat · 1234abcd**. The suffix is a random display aid. Two
Spaces can have the same title. Confirm the full ID on invitations and
the publication reference when selecting a service. Older [stored titles](../localization.md#personal-space-titles)
remain unchanged, including `default`.

The [overview](../../src/Korat.Persistence/EfOrganizationSharing.Overview.cs)
can return `sent[].recipientName` only for an accepted assignment. It checks
the original manager, binding, administration epoch, recipient login,
active account and membership generation in the same snapshot. A missing
or unsuitable label stays empty. Incoming invitations have no such label.
Revoke the selected invitation by its ID. If someone has joined again, the
replacement has its own ID and requires a new decision.

## Check one employee's directory membership

Open **Account → Team sharing → Employee access** as the local administrator.
Choose the organization and one employee, then **Check access**. For a current
import, **Directory membership** shows when the source was observed, the
exclusive validity deadline in UTC, the department path from root to leaf
and the directly assigned groups. Use **Show IDs** to distinguish matching
names. Entries with no label always show their internal ID. **Load more** continues long lists. A local pause
leaves the current source information visible. A department or group by
itself gives no access to a Space or service.

**No departments** or **No direct groups** means the latest accepted export
explicitly showed none. Local-only accounts, stale snapshots and directory
suspensions have no membership view. A removed employee is unavailable.
An older server may supply the current status alone. The updated screen
keeps that result read-only until a fresh check returns a full review.
Update servers before clients and refresh older tabs. With an old client
and server, the decision version does not cover a directory export. Refresh after an import
or a transfer. An open tab reads on demand and hides the details at expiry
using its clock. A new decision always rechecks the server.

## Pause one employee in one organization

Only a current local administrator can make this change. Open **Team sharing**
and find **Employee access**. Select the organization and choose the employee
from its invitations or paste their account ID. An invitation can help find an
account even if its original assignment no longer works. A pending invitation
alone does not establish membership.

1. Choose **Check access**. Verify both IDs, especially when names coincide.
   The check excludes administrators, the signed-in operator, removed members
   and accounts without a unique active SSO link matching the directory.
2. Read **Estimated impact on colleagues**. A person who published or
   reviewed a service can affect other employees. For example, three
   approved publications may serve just two people. Pending reviews are
   counted separately. The estimate cannot tell you who is online or
   whether someone used a service. If unavailable, you can still pause.
3. Confirm **Pause access** to stop the employee's access across this
   organization at the next membership check. Personal Spaces and other
   organizations stay independent. If the estimate changes when you
   confirm, review the new numbers. A warning on the updated card and
   in the dialog lets you confirm even if the estimate changes again.
   Changing employee, organization or membership version always requires
   a fresh decision. Cancel to discard this confirmation.
4. Check the returned status. After a lost response, check again before
   deciding what to do. A changed account, membership or operator role
   can require a new review. A pause and the directory's own status are
   separate. An import cannot clear the local pause.
5. Choose **Resume access** only when the employee should be eligible
   again. An imported employee also needs an active membership in a fresh
   snapshot. Close obsolete assignments and issue fresh invitations in
   each required Space as described below. The Space owner must retire
   any stale publications and arrange a new submission and review.

The pause and resume each advance the employee's membership generation.
Old assignments cannot come back to life, including invitations tied to an
earlier generation. A pause leaves the invitation history intact. Confirmation
does not certify physical session cleanup, drain in-flight deliveries or
free a client slot.

## When a colleague returns

**Accepted** records a past decision. In **Team sharing**, find the correct
Space and account ID. Read the membership check under that invitation and
its UTC time. Refresh the page before acting. A directory administrator can
also use **Refresh status** to read the same overview. These reads do not
import a new snapshot, send invitations, revoke assignments or call a service.

| Result at the check | Owner action |
| --- | --- |
| Membership confirmed | Keep the assignment. Each service and connected app still requires its own approval. |
| Unconfirmed or no check available | Refresh and verify the account and [directory freshness](../architecture/directory-status.md). An expired snapshot can temporarily hide the Space. A new observation with uninterrupted membership can restore the same assignment. |
| Previous assignment no longer valid | If the colleague should return, verify the account ID, revoke the old assignment, then invite the colleague again. The recipient must accept the new invitation. |

An open accepted invitation can prevent a new invitation for that account
and Space. Verify the selected row before confirming removal. A separate
service publication can also need withdrawal, reassignment and fresh review.
Rejoining the Space never reinstates an old service grant.

The optional `sent[].assignmentCheck` contains only `state` and `checkedAt`.
The server checks the original manager, login, binding and recorded administration
epoch. A pending or incoming invitation, or a binding awaiting reset, carries
no check. A matched profile may have no displayable name.

- `matched` requires the original account link and a current membership with
  the generation that accepted the invitation.
- `unconfirmed` includes unavailable, suspended and stale memberships, and
  returning accounts with ambiguous sign-in links. The private reason is omitted.
- `reinvite` requires the original linked account to have an active, newer
  membership and the original login to be its only SSO link. A new invitation
  needs an unambiguous account. An existing membership with its original
  login remains valid if a second link is added.

This observation uses the same database snapshot and clock as the overview.
It reports no live connection, notification delivery or client authorization.
Only a fresh server check can establish the assignment for a subsequent action.

Opening the page reads a subset of directory members. It keeps the caller's
own memberships, the relevant Space owners and accepted recipients for each
organization. For a first local invitation it also checks any existing
membership with the caller's sign-in subject in that organization. This
prevents offering an invitation that cannot be accepted. The overview can
omit unrelated records entirely. Directory validation and all writes still
use their own server checks.

See the [approved AD export profile](../architecture/directory-ldif.md) for the
synthetic directory path used in the [acceptance test](../../tests/Korat.Persistence.Tests/ScimDirectoryImportTests.SpaceAssignment.cs).

## API and failure handling

`GET /api/organization-sharing` returns a private, non-cacheable view scoped
to the authenticated account. POST actions below use that same prefix and
require the application's anti-forgery token. Send `accountId` as a stale-tab
guard and a new UUID `operationId` for each distinct action.

| POST path | Additional JSON fields |
|---|---|
| `/spaces/{spaceId}/enable` | Either `organizationName` for a new organization or `organizationId` for an existing one |
| `/spaces/{spaceId}/invite` | `organizationId`, `bindingId`, `recipientId` |
| `/spaces/{spaceId}/disable` | `organizationId`, `bindingId` |
| `/invitations/{id}/accept`, `/decline` or `/revoke` under the same invitation | No extra fields |
| `/organizations/{organizationId}/members/{memberId}/access/pause` or `/resume` under the same path | `version` from the reviewed status |

For employee access, first GET the path ending in `/access?accountId={accountId}`.
Its private response includes both account IDs, the organization ID and name,
an optional safe member name, an opaque version, `paused` and `directoryState`
(`local`, `current`, `stale` or `suspended`). Recheck this view before a decision
and after the write. The server checks the reviewed version independently.
Only local or current memberships are eligible for resume.

The initial employee read can include `publicationImpact` before a pause.
`approvedPublications` counts currently eligible approvals in this organization
that depend on the employee as publisher or reviewer. `otherRecipients` counts
the distinct people receiving those approvals. `pendingReviews` counts submitted
publications still eligible for a decision. An employee's own receipts and
personal catalog are outside all three counts. These aggregate counts confer
no visibility into private Spaces or individual services.

Treat a missing estimate as unknown. The first page alone computes it, with
a budget of three seconds, 512 candidate records and eight Space bindings.
If the read exceeds a limit, cannot establish directory freshness or times out,
the card omits the estimate entirely. Do not infer zero from a partial read.
The browser compares all three numbers and their availability on a fresh
first-page read before submitting. The estimate describes a database
snapshot taken during the read. A later or equal-count change can still
occur. The member version protects the employee decision independently.
Never include counts in a pause or resume command.

For a current imported employee the additive `directoryMembership` object
holds `observedAt`, `validUntil`, `departmentCount`, `groupCount`, `offset`
and the lists `departments` and `groups`. Each item has an internal `id`
and a nullable `name`. Groups are ordered by internal ID. For the next
page append `&directoryOffset=32`, then 64 and so on while the offset is
below the larger count. Both lists use the same offset and return at most
32 items each. Discard all pages on a scope or version change, a failed
read or expiry. Recheck from the beginning. Even an identical new export
advances this review version. An exact replay leaves it unchanged.

Each new pause or resume commits the directory policy, the employee's
membership, a `DirectoryReceipts` row with pending invalidation and one
`organization.member_access` audit event together. A matching retry requires
current authority and returns the original acknowledgement without another
transition. Check the current state even if the retry succeeds.

On 204 reload the view. On 401 or 403 renew the session or SSO proof. Check
the issuer configuration if this repeats. On 400 check the input and CSRF
state. On 404 or 409 refresh before deciding whether a new action is appropriate.
After an ambiguous network or server failure retry the original operation with
the same account, link, ID and body. A successful retry confirms the original
change even if someone has since revoked the assignment.

Each committed Space or invitation change stores one receipt in `OrganizationSharingChanges` in
the same serializable transaction. Concurrent transactions may be retried with
fresh authority checks. The separate required `organization.sharing` audit
event follows the commit. It includes the actor, Space, binding, action,
operation ID, applicable invitation ID and replay flag. A post-commit audit
failure can leave a receipt without an event. Reconcile by actor and operation
ID. Count receipts for mutations and deduplicate audit retries.

## Recovery and verification

Disabling the flag hides the surface while retaining data. To remove the
schema, first withdraw pending invitations, revoke assignments and detach
every binding with the compatible code. Stop writes and archive a recoverable
database backup including the issuer pin and change history. The down migration
refuses active bindings. After detachment it drops the pin, bindings, invitations,
receipts and organization display names. Directory rows and personal ownership
survive. Restore the matching database backup and application configuration to
recover previous sharing state. Reapplying the migration alone cannot do this.

Run the following from a development checkout with the repository SDK, client
dependencies and Testcontainers or an isolated PostgreSQL 16 admin connection
in `KORAT_TEST_POSTGRES`. The tests create and drop randomly named databases.

```sh
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~OrganizationSharingWebTests|FullyQualifiedName~OrganizationSsoProofTests'
(cd apps/Korat.App && npm test -- tests/routes/account-sharing.test.tsx)
```

These tests use a synthetic identity provider and a test host. They do not
verify a live provider, cross-node failover, external audit delivery or tool
access from a real client. Before enabling any member calls, require separate
publication approval, individual grants and fresh authorization at discovery,
invocation and delivery. A cached assignment is insufficient.
