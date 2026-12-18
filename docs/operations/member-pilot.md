# Employee connection pilot

Use a separate, agreed HTTPS installation with disposable PostgreSQL, synthetic
accounts and one reviewed source named **Runbooks** that serves a synthetic
read-only runbook.
Keep the pilot disabled elsewhere. Use separate browser profiles for the Space
owner, reviewer and employee, and one pre-registered public test app. Follow the
[team sharing setup](organization-sharing.md#before-enabling-the-pilot) and
[reviewed listing exercise](reviewed-services.md#trial-with-three-separate-accounts)
to obtain a current publication for that employee.

## Prepare and enable

1. Back up the database and drain web writers. Apply the existing migrations
   through the build's latest migration in one migration job. Follow the
   [reviewed service upgrade notes](reviewed-services.md#upgrade-before-testing-this-build)
   and [HTTP worker history checks](reviewed-services.md#http-worker-stop-records).
   The pilot adds no migration. Upgrade all web writers and receiving peers
   before starting the pilot. Use a host environment other than `Development`
   or `Testing`.
2. Use persistent PostgreSQL via `ConnectionStrings:Korat` and a verified work
   SSO setup with `Sso:Issuer`, `Sso:ClientId`, `Sso:ClientSecret`,
   `Sso:AllowedClients` and `Organizations:LinkedAccountsIssuer`. Point
   `Korat:Cli:PublicOrigin` at the installation's HTTPS origin without a path,
   query, fragment or user information. Configure the persistent OpenIddict
   signing certificate with `OpenIddict:SigningKeyPath` or
   `OpenIddict:SigningKeyBase64`. Persist the Data Protection key ring with
   `Korat:DataProtectionKeyPath` or the clustered PostgreSQL key store. Share
   the same issuer, certificate and key ring across serving nodes.
3. Set the following startup configuration on each serving node and restart.
   Verify the regular PostgreSQL host starts the expiry and recovery workers
   and can record completion. Use the same values across the installation.

| Setting | Value |
| --- | --- |
| `Organizations:Enabled` | `true` for the isolated organization |
| `Organizations:MemberConsentEnabled` and `Organizations:MemberRequestsEnabled` | `true` |
| `Organizations:MemberExpiryEnabled` | `true` to schedule the expiry worker |
| `Organizations:MemberRecoveryEnabled` and `Organizations:MemberCompletionEnabled` | `true` for scheduled invalidation and its completion checks |
| `Organizations:MemberHttpCoverageEnabled` | `true` to record new member HTTP work |
| `Organizations:MemberPilot:OrganizationId` and `Organizations:MemberPilot:SourceRevision` | Nonzero GUIDs for the organization and the reviewed source revision |
| `Organizations:MemberPilot:SpaceId` and `Organizations:MemberPilot:ServerId` | Exact Space and MCP server IDs |
| `Organizations:MemberPilot:ClientId` | Exact configured `Korat:Cloud:SpaceMcpOAuth:ClientId` |
| `Organizations:MemberPilot:RedirectUri` | One literal entry in `Korat:Cloud:SpaceMcpOAuth:RedirectUris` with no user information or fragment |
| `Organizations:MemberPilot:Enabled` | `true` only after preparing the isolated installation. Defaults to off. |

For the approved source, use `serverId` and `sourceRevision` from the owner’s
source list under **Account → Team sharing → Services**. In the management
response for `GET /api/organization-sharing/services` these are in
`managed[].sources[]`. The request card’s **Reviewed revision** identifies
the reviewed publication candidate.

Use double underscores in environment variable names, for example
`Organizations__MemberPilot__Enabled`. Startup checks the pilot settings,
browser keys and exact migration history before seeding the app. Check the
[reviewed source requirements](reviewed-services.md#source-identity) separately.
The scope must match at confirmation and when resolving current access for
exchange or runtime. The existing publication, employee assignment and app
registration must also remain valid. Ordinary consent and request review can
still be available outside the configured pilot scope.

## Check existing owner connections before admitting employees

Repeat this check for each participating app and version on the isolated
installation. Start with an existing owner connection. A brand new account
cannot demonstrate how an older app will behave during the upgrade.

1. In **Access → Connected apps**, match the app and Space to the owner's
   connection. Check both identifiers when names coincide. The date belongs
   to the saved consent. The same row and date can survive a new approval.
   They cannot tell you whether the app can renew or use the connection.
   When prompted by the app, compare the full client ID and Space ID on
   the confirmation page with this entry. A fixed address can use a slug
   that differs from the Space ID. If the page shows an employee offer
   alongside the owner's Spaces, use the separate owner section for
   the owner's connection. Cancel if either ID differs or is unavailable.
2. Before enabling the pilot, check whether the original client supplied
   `redirect_uri`. Older clients with one registered callback could omit it.
   If the client omitted it or its behavior is unknown, start a fresh
   connection **from the app** on the upgraded build with the pilot off.
   Use the same owner account and Space. Complete the usual consent screen
   and confirm that the app retained the new connection. An ordinary renewal
   with the pilot off is insufficient for this case. Leave prior consents
   intact. Revocation can close the owner's other sessions for that app
   in the same Space.
3. With the pilot on, verify renewal in that app and repeat the owner's
   read of the [synthetic fixture](../../sdks/conformance/runbooks-v1.json).
   Record renewal and the matching read separately. If renewal is refused,
   repeat consent from the app and recheck both outcomes. If either remains
   unverified, hold the rollout for that app.

Record only the build, app version, fixture labels, whether the callback
was explicit, implicit or unknown, whether a new consent was requested,
and the two outcomes. Do not collect browser links, session data or tokens.

## Verify both roles and the MCP result

Before step 1, sign in as the employee and open **Catalog → Shared with
you**. Select the approved service with no previous request. On the
configured HTTPS site, open **How to request access**. Check the shared
address and the publication reference against the review form in the
registered app. If copying is unavailable, select the address manually.
Opening the guide alone must leave both inboxes empty.

Keep that tab available. After submission, return to its catalog within
30 minutes. If the card is still open, check the refreshed status.
Otherwise choose **Return to service** or find the listing manually if
the browser cannot keep the reminder. A withdrawn service published
again under the same name must require a new selection.

1. From the registered app start authorization for the shared `/mcp` address
   and `korat:mcp`. Use a code response in the query, the exact registered
   callback, fresh state and a canonical PKCE S256 challenge.
   Sign in as the employee. Select the reviewed service and request access.
   Confirm the receipt in **Catalog → Your service requests**. Check that
   the app received no code and that no member grant or session exists.
   Open the same service under **Shared with you**. In **Requests for this
   service**, match the app and deadline. Choose **View request** and check
   that it opens the pending request you just submitted.
2. Sign in separately as the owner. In **Access → Permissions → Service access
   requests**, check the employee, app, publication reference, reviewed revision
   and deadline. Approve the request. Both accounts should see the instruction
   for the employee to return to the app. Approval alone produces no code or
   session. The deadline remains 24 hours from submission.
   Reopen the employee's listing and check the instruction for that app.
   A different app with a pending request must still show its own status.
3. Restart the host with the same registration, database and keys. Start a new
   attempt from the same app with the exact callback, resource and scopes, and
   fresh state and S256 again. In **Your active requests**, check the original
   request and deadline, then choose **Connect** on the approved service.
   Verify that confirmation commits before the callback. Both accounts should
   see that confirmation was recorded. Verify code exchange in the app
   separately. Reopen the listing and check that the same request no longer
   asks the employee to confirm. If a callback is lost after confirmation, check the app and
   request status first. If the approval was used and the app has no connection,
   withdraw the request and send a new one.
4. Verify MCP discovery separately from a read. Expect
   `runbooks__get_runbook` from the **Runbooks** service. Call it with
   `runbook_id` set to `release-rollback` and compare the result with the
   [fixture](../../sdks/conformance/runbooks-v1.json). It has the title
   **Synthetic release rollback runbook** and marker
   `SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1`. Check that another source cannot be
   reached and that an independent owner connection still works.
5. Withdraw as the employee and verify the next call is refused. In a separate
   run, have the owner close the employee's assignment. Check that selective
   cleanup reaches its recorded outcome and that the owner can still use the
   service. With the pilot off, check a fresh attempt, an old confirmation
   form and an outstanding member code or refresh token. Expect the member
   exchange to be refused and the independent owner connection to keep working.
   Keep pending cleanup visible.

### If the owner still sees a pending removal

In **Account → Sharing**, check the removal history before turning off
sharing. Disabling it makes that history unavailable here. A new sharing
binding starts a new history. If the account needs a fresh work sign-in,
use the link on the history screen, then reopen the record for the same
Space. For a temporary read error, refresh the history. Neither action
requires a second removal.

Check the original removal in the owner's history. A server write that was
already approved can finish after access closes. If the database briefly
fails to record that return, the server can retry the same [confirmation](../architecture/member-response-history.md)
once within the original three seconds. It never repeats the read or resends
the document. If the record is still missing, leave the result pending.
Reconnecting the employee creates a separate history and cannot settle an
earlier response. A recorded return tells the owner that the server finished
writing. Client receipt needs separate evidence from the app.

### Check the employee's next action

Approval and confirmation have separate meanings. A recorded confirmation
does not establish that the app connected or the service returned a document.
For two approved requests with different scopes in the same app, confirm one
and check that the other shows an existing confirmation. There must be no
automatic replacement. When the first request is withdrawn, a still-current
second approval can offer its own confirmation. A different service, source
revision or client outside this pilot cannot offer the confirmation step.

For a [republished service](../architecture/member-publication-replacement.md),
withdraw only the original publication. Keep the Space invitation and the
colleague's publication. Review the replacement, have the employee request it
again and have the owner approve that request. Both inboxes should direct
the employee back to the app. Confirm there and check that the employee
receives a fresh connection while the colleague keeps the original one.
If a withdrawal record is missing, the withdrawn service stays unavailable.
While the prior grant still occupies the slot, the withdrawal flag alone
cannot authorize a replacement. Expiry and registration changes have their
own retirement rules.

If an older approved request has no original state and S256 proof, withdraw
it and send a new request from the app.

Startup preserves a semantically unchanged registration. Callback
strings must match exactly, regardless of order. An actual application
registration change, including a callback string change, requires a new
request. Reverting the change does not restore the old approval.

Use the targeted tests on disposable migrated PostgreSQL and an isolated
Core NATS broker. Require zero skips. See the [local test database setup](reviewed-services.md#recovery-after-selective-withdrawal)
and [receiver test setup](../architecture/member-receiver-stop.md#reproduce-on-synthetic-data).

```sh
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~OrganizationPublicationWebTests.MemberPilot|FullyQualifiedName~OrganizationPublicationWebTests.ClientRestart|FullyQualifiedName~OrganizationPublicationWebTests.PilotWeb|FullyQualifiedName~OrganizationPublicationWebTests.PilotWorker'
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~OrganizationPublicationWebTests.ResponseConfirmationRetry|FullyQualifiedName~OrganizationPublicationWebTests.InvalidationCompletionCombined'
(cd apps/Korat.App && npm test -- tests/routes/service-requests.test.tsx)
```

Record the build, app, discovery and read result separately without cookies,
authorization URLs, callback parameters or tokens. The web tests use
in-process hosts and synthetic routing. Evidence from the specific app and
an isolated installation requires a separate run.

### Submit an open form after its host stops

The [confirmation test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.PilotHandoff.cs)
opens a form on one HTTPS host and stops it before the employee submits
that same form to the surviving host. The owner removes the employee and
the replacement host shows an empty shared catalog and the original private
Space. After reinvitation and fresh approval, the employee confirms on the
replacement host. Verify that the old grant is retired exactly once and
the colleague retains the original active grant.

Both hosts use one test process, shared protection keys, a synthetic identity
provider and a disposable PostgreSQL database. The test stops at the callback
and leaves background removal pending. A separate deployment check must
establish that two Linux machines can serve reads from the same source.

### Check removal while an employee rejoins

In the [HTTPS test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.PilotWeb.cs),
two Kestrel hosts listen on separate loopback ports in one test process.
The owner removes the employee while a receiver is registered. The first
stop notification never reaches the receiver. After the owner host is replaced,
the next stop reaches the receiver but its confirmation fails before the
database write. Both cases must leave the original removal pending with
a check time and no completion event.

Invite the same employee again, publish the same service for the new assignment
and have the reviewer and owner approve the new publication and request.
After the employee confirms, finish the old removal. Check the original
timestamp in the owner's history on both hosts, a single completion event,
the employee's new permission and the colleague's original catalog entry.

This test uses a synthetic identity provider and a simulated notification
recipient. It advances the recovery worker one page at a time and explicitly
resubmits the original receipt.

The separate [background service test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.PilotWorker.cs)
lets the original receiver retry one transient storage failure. The replacement
host processes the queue automatically. With a stored receipt the owner sees
one completion. If both writes fail the owner sees a pending check and the
employee still has no access. The hosts and two Orleans silos run in one process
with a synthetic source that declines backend admission. In the deployed trial,
verify inter-server delivery, the scheduler and actual tool responses from one
shared service.

## Stop or roll back

Withdraw pilot requests or close the selected assignment through the app before
ending the exercise. Verify that further member calls are rejected. Disable
`Organizations:MemberPilot:Enabled` across all serving nodes and drain in-flight
work. Keep expiry, recovery, completion, the database and compatible receiving
peers available while invalidations are outstanding. If access must stop
immediately, block pilot client traffic while the compatible workers finish
cleanup. Turning the pilot off closes admission and issuance. The stored
requests and decisions need separate withdrawal and retention.

Before reverting any writer, verify recorded cleanup and owner continuity.
Preserve approvals, grants, revocations and HTTP execution history. Keep
the compatible schema and repair forward when the downgrade requires empty
history. Follow the [HTTP history rollback constraints](reviewed-services.md#http-worker-stop-records)
and [reviewed service reversal](reviewed-services.md#verification-and-reversal)
before any schema reversal.
