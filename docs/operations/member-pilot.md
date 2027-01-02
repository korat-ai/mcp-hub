# Employee connection pilot

Use a separate, agreed HTTPS installation with disposable PostgreSQL, synthetic
accounts and one reviewed source named **Runbooks** that serves a synthetic
read-only runbook.
Keep the pilot disabled elsewhere. Use one public test app and separate
browser profiles for the Space owner, reviewer and each employee.

The guide describes the shared pre-release branch. Builds from `main` include
team sharing and access requests but cannot connect an employee's app.

- [Connect a team](#connect-a-team-on-a-running-hub) is the path for owners,
  reviewers and employees. It uses only the product.
- [Prepare an installation limited to one service](#prepare-an-installation-limited-to-one-service)
  is separate work for the installation operator. In the current build the
  last step of the team path is available only there.

## Connect a team on a running Hub

Sign-in, team sharing, access requests and the public app are set up once for
the whole installation. After that, creating an organization and connecting
people should need no restart, file change or help from the operator.

### Four separate decisions

An employee gets access only after four decisions, in this order, and one
automatic step by the app. Each decision is recorded separately and none of
them implies the next.

| Step | Who | Where | What it leaves open |
| --- | --- | --- | --- |
| Approve the publication | Reviewer | **Account → Team sharing → Services** | Lists one service version for one employee. Nobody has asked for access yet. |
| Request access | Employee | Consent form opened from the registered app | Waits for the owner. The app receives no code. |
| Approve the request | Space owner | **Access → Permissions → Service access requests** | Allows this request to be confirmed. The app still has no access. |
| Confirm | The same employee | A new attempt from the same app | Records the confirmation and sends the app a one-time code. The app cannot read yet. |
| Exchange the code | The app, automatically | In the app, right after the confirmation | Gives the app access. Hub's confirmation record does not show that this succeeded. A read needs its own check. |

Each employee has a separate publication, request and confirmation.

- **The request** waits 24 hours from its own submission. The owner has to
  approve it and the employee has to confirm it within that time. The
  approval does not extend it. Two requests sent at different times have
  different deadlines.
- **The access** has no end date. Once confirmed, it lasts until the owner or
  the employee revokes it. It also ends when the publication is withdrawn, the
  service or the app registration changes, the assignment is closed or the
  employee leaves the organization.
- **The app's connection** is separate from the access. Without
  `offline_access` it lasts about an hour. With it, the app can renew the
  connection without signing in every hour. The consent form says which one
  applies before the employee sends the request. The owner sees the same
  under **App connection** in the request and in the decision dialog. See
  [when the app was not used for a long time](#when-the-app-was-not-used-for-a-long-time)
  and [one running app per work profile](#run-one-codex-per-work-profile).

### Follow the path from a new organization

For two employees you need at least three people. When the owner publishes,
the two employees can review each other's publications. Nobody can review a
publication meant for themselves. A single employee also needs a separate
reviewer. The steps are the same.

1. **Everyone** signs in with a work account. Each colleague copies their
   account ID in **Account → Team sharing** and gives it to the owner.
2. **The owner** opens the same page, chooses the Space, creates the
   organization and invites each colleague. The colleagues accept. See
   [the assignment walkthrough](organization-sharing.md#walk-through-one-assignment).
3. **The owner** adds the service to that Space. Use an anonymous HTTPS
   source. A local server also needs a record from the installation operator.
   See [source identity](reviewed-services.md#source-identity).
4. **The owner** assigns the publisher, reviewer and recipient for each
   employee. The publisher submits and **the reviewer** approves. See
   [the review steps](reviewed-services.md#trial-with-three-separate-accounts).
5. **Each employee** opens the service in **Catalog → Shared with you**,
   follows **How to request access** and sends a request from the app.
6. **The owner** checks and approves each request separately.
7. **Each employee** returns to the same app with the same settings and
   confirms their own request. Once the app reports that it is connected,
   they check a read.

Steps 1 to 6 work in the current build on a running Hub. Step 7 works only
for the one service version named in the
[settings read at startup](#check-the-proposed-settings-before-enabling-entry).
Another employee can join that same service without a restart. A request for
another service or organization can be approved, but the app cannot confirm
it. Opening step 7 to every team is tracked in
[#630](https://github.com/korat-ai/mcp-hub/issues/630).

Do not move those settings to another team while the first one is connected.
That ends the first team's access.

### If a request expired or was withdrawn

An expired, withdrawn or denied request cannot be reopened. This does not
change the approved publication, so no second review is needed while it is
listed in the employee's catalog. If it is no longer listed, it needs a new
review first.

1. In **Catalog → Your service requests**, match the request reference and
   check its status. After a withdrawal, also read **Check after withdrawal**.
2. Start again from the same app with the same address, callback and scopes.
   Select the same publication and submit a new request.
3. The owner compares the new reference and approves the new request. An
   earlier approval does not carry over.
4. Return to the app and confirm within 24 hours of the new submission.

Only the affected employee repeats these steps. The colleague keeps their
own request, access and connection.

### When the app was not used for a long time

An app that requested `offline_access` renews its connection by itself while
it is in use. After about 14 days without use the connection ends. The access
is still there, but one approval can be confirmed only once, so the app cannot
pick it up again. An app that did not request `offline_access` is in the same
position about an hour after it connected.

1. Try a read in the app first. If it works, change nothing.
2. If the app asks to connect again, start from the same app with the same
   settings and sign in. The form says that the approval has already been used.
3. Withdraw that request in **Catalog → Your service requests**, but only when
   the app can no longer connect. Withdrawing ends the access of a working app
   at once, and a used approval does not mean that its connection is lost.
4. Send a new request from the app. The owner approves it and the employee
   confirms it.

### Run one Codex per work profile

This applies when the app renews its connection. Two Codex windows that use
the same `CODEX_HOME` share one saved sign-in. Each renewal replaces the
saved key, and a second window may still hold the old one. When it presents
that key, Hub cannot tell it from a stolen one and ends the connection for
both windows. The access is still there, but a new connection needs a new
request and the owner's approval.

Close Codex before starting it again with the same work profile. Personal
profiles use their own directory and are not affected. Without renewal a
second window does not end the connection, which still lasts about an hour.

### Check that a second team leaves the first one connected

This is a requirement for the version that includes
[#630](https://github.com/korat-ai/mcp-hub/issues/630). The current build
cannot pass it, because the second team stops at step 7. Use synthetic
accounts and one Hub process for the whole check. Give each organization its
own owner, reviewer and employees, with nobody in both. An employee who
belongs to both would correctly see the services offered to them in each.

1. Record when the Hub process started. Connect the owner and two employees
   of the first team. Each reads the
   [synthetic runbook](../../sdks/conformance/runbooks-v1.json) in their own app.
2. Take a second organization through all seven steps. After each step,
   repeat the three reads in the apps that are already open. Nobody in the
   first team should have to sign in or confirm again.
3. Check that the first team's requests and deadlines are unchanged. Each
   owner sees only their own requests. Each employee sees only their own
   organization's service in the catalog and in the consent form.
4. Revoke one employee in the first team. Their next read must fail. The
   colleague, the owner and the second team keep reading without
   reconnecting.
5. Confirm that the Hub process is still the one from step 1. A replaced
   process makes the result invalid, even if every read succeeded.

Record reads from the installed app separately from automated tests.

## Prepare an installation limited to one service

This is work for the installation operator. It connects employees to one
reviewed service version. It is not a way to add another team.

### Prepare the installation with employee entry off

1. For a fresh installation, select a separate empty PostgreSQL database.
   Leave the previous database intact. Use a host environment other than
   `Development` or `Testing` with `Organizations:MemberPilot:Enabled=false`.
   Before migration, configure `ConnectionStrings:Korat` and a verified work
   SSO setup with `Sso:Issuer`, `Sso:ClientId`, `Sso:ClientSecret`,
   `Sso:AllowedClients` and `Organizations:LinkedAccountsIssuer`. Point
   `Korat:Cli:PublicOrigin` at the installation's HTTPS origin without a path,
   query, fragment or user information. Configure the persistent OpenIddict
   signing certificate with `OpenIddict:SigningKeyPath` or
   `OpenIddict:SigningKeyBase64`. Persist the Data Protection key ring with
   `Korat:DataProtectionKeyPath` or the clustered PostgreSQL key store. Share
   the same issuer, certificate and key ring across serving nodes.
2. For an in-place upgrade, first back up the database and drain web writers.
   **For both a fresh installation and an upgrade**, run one migration job
   against the selected database using the same image with the `migrate`
   argument. Wait for it to succeed before starting the web application.
   A regular clustered start can skip migrations. The job also requires the
   signing certificate and public origin. Follow the [reviewed service upgrade notes](reviewed-services.md#upgrade-before-testing-this-build)
   and [HTTP worker history checks](reviewed-services.md#http-worker-stop-records).
   The pilot adds no migration. Upgrade all web writers and receiving peers
   before starting the pilot.
3. Follow the [team sharing setup](organization-sharing.md#before-enabling-the-pilot).
   Keep employee entry off. Configure the public app's
   `Korat:Cloud:SpaceMcpOAuth:ClientId` and exact return addresses in
   `Korat:Cloud:SpaceMcpOAuth:RedirectUris`. For Codex CLI, [calculate the
   callback](#prepare-a-codex-cli-work-profile-offline) from the agreed HTTPS
   origin with `/mcp` and the chosen port. Start the regular web application.
   The migration job exits before app registration. An empty return address
   list skips registration even on a regular start.
4. Verify work sign-in. The owner and a separate reviewer can now
   [prepare an approved publication](reviewed-services.md#trial-with-three-separate-accounts)
   for each employee. No placeholder IDs are needed for employee entry while
   it is off. Check the settings below before anyone requests access. The
   24 hours of a request would otherwise pass while the setup is corrected.

### Check the proposed settings before enabling entry

Use the same values across the installation. Keep the final switch off
until the following checks pass.

| Setting | Value |
| --- | --- |
| `Organizations:Enabled` | `true` for the isolated organization |
| `Organizations:MemberConsentEnabled` and `Organizations:MemberRequestsEnabled` | `true` |
| `Organizations:MemberExpiryEnabled` | `true` to schedule the expiry worker |
| `Organizations:MemberRecoveryEnabled` and `Organizations:MemberCompletionEnabled` | `true` for scheduled invalidation and its completion checks |
| `Organizations:MemberHttpCoverageEnabled` | `true` to record new member HTTP work |
| `Organizations:MemberPilot:OrganizationId` and `Organizations:MemberPilot:SourceRevision` | Nonzero GUIDs for the organization and the **Source version** from the matching Space |
| `Organizations:MemberPilot:SpaceId` and `Organizations:MemberPilot:ServerId` | Exact Space and MCP server IDs |
| `Organizations:MemberPilot:ClientId` | Exact configured `Korat:Cloud:SpaceMcpOAuth:ClientId` |
| `Organizations:MemberPilot:RedirectUri` | One literal entry in `Korat:Cloud:SpaceMcpOAuth:RedirectUris` with no user information or fragment |
| `Organizations:MemberPilot:Enabled` | `true` only after preparing the isolated installation. Defaults to off. |

Match the approved publication to its source before enabling the pilot.
The owner should do this before anyone requests access.

1. In **Account → Team sharing**, find the intended Space by its Space ID.
   As the Space owner, open **Services** and choose **Refresh services**.
   In **Review workflow**, check the **Space binding ID**, **Publication ID**
   and recipient on the approved card.
2. On that card, check **Server ID** and **Source version** against the
   intended source. Use those values for `ServerId` and `SourceRevision`.
   For a local service, also check **Profile version**.
3. For the two-employee check, repeat for the other recipient. Expect two
   different publication IDs for the same Space binding, server and version.
   Stop if required values are missing or disagree. Service names can repeat.

On older installations without **Server ID** on the card, use the owner's
response to `GET /api/organization-sharing/services`. Match `managed[].bindingId`
to the Space binding. In that entry's `sources`, find the unique
`sourceRevision` matching the approved card and check its mode and local
profile version. Use the `serverId` from that same entry. Stop if the match
is missing or ambiguous.

If the app cannot confirm an approved request, match its **Publication
reference** to the **Publication ID** in **Review workflow**. The request’s
**Reviewed revision** identifies the publication candidate. Putting it in
`Organizations:MemberPilot:SourceRevision` can let startup succeed while
neither employee can confirm. Also check the app registration and exact
return address. The unavailable message alone does not identify the cause.

For the two-employee check, verify both approvals and the registered app
in [one database snapshot](../../operations/employee/pilot-setup.sql).
An approval can be withdrawn between two separate checks. Use two distinct
employees and their individual publication IDs from the owner's review.
Both must share the same binding, source version and app settings.
The check also requires the public app's registration to support the
authorization and token endpoints, the authorization code grant, the code
response type and the `korat:mcp` scope. A matching return address alone
does not establish this. The query checks the registration for an initial
connection. It does not sign anyone in or require refresh support.

With existing read-only access, open a fresh private session from the
repository root using `PSQL_HISTORY=/dev/null psql -X -v ON_ERROR_STOP=1`.
Confirm the target database. Run one line at a time, entering one value
without quotes at each prompt. Keep the session and its inputs private.

```psql
\prompt 'Organization ID: ' organization_id
\prompt 'Space ID: ' space_id
\prompt 'Server ID: ' server_id
\prompt 'Source version: ' source_revision
\prompt 'First publication ID: ' first_publication
\prompt 'First recipient account ID: ' first_recipient
\prompt 'Second publication ID: ' second_publication
\prompt 'Second recipient account ID: ' second_recipient
\prompt 'Public client ID: ' client_id
\prompt 'Registered return address: ' redirect_uri
\set publication_id :first_publication ',' :second_publication
\set recipient_id :first_recipient ',' :second_recipient
\i operations/employee/pilot-setup.sql
```

Expect one row with `setup_matches = t`. Stop on any other result or error.
Recheck both publication and recipient pairs, the source version and app.
Repeat the check after any change to the setup.
This one-time comparison cannot establish live eligibility, app ownership,
local execution profile validity or a successful connection.

For a single employee, replace the four employee prompts and both
`\set` lines with these two prompts. Keep the same scope and app prompts
and the final `\i` line. A single match does not confirm the pair.

```psql
\prompt 'Publication ID: ' publication_id
\prompt 'Recipient account ID: ' recipient_id
```

### Check both employees from a script

An interactive query can return `f` with a successful psql exit code.
Before enabling entry on a fresh installation, an operator can run the
[read-only check](../../operations/employee/check_pilot_setup.py) with
Python 3.11+ and psql 16 on PATH. Verify the target cluster independently
and select the initialized database using your existing read-only libpq
connection settings. Database OIDs are unique only within that cluster.

Use a private input stream. Take the expected **new database OID** from
the entry for the newly created database in the completed first-install
journal. Stop if that entry is unavailable. Reading the expected value
from the connection under test would defeat this check.

Supply the OID followed by the ten values from the two-employee prompts
above, in order. Use one nonempty UTF-8 line per value with an LF after
each line, including the last. Use decimal digits for the OID and
hyphenated UUIDs for the organization, revision, publications and recipients.
Keep the two publication and recipient pairs distinct. Use the exact client
and return address from the proposed profile. Supply plain values without
labels, quotes or credentials. Do not put the input in a workflow dispatch,
command arguments, logs or the repository. In the example, `private_input`
points to a local file readable only by the operator.

```sh
python3 -IB operations/employee/check_pilot_setup.py < "$private_input"
```

Require exit code zero and exactly one output line, `setup_matches=t`.
On any other result, stop and use the private interactive check above to
review the inputs. The command checks the database OID before reading the
two approvals and the app registration in one snapshot. It does not change
settings, prove that the profile is loaded or establish a working sign-in.

### Collect the requests while entry is off

Requests and owner approvals work before the pilot is enabled. Confirmation
does not. For the two-employee check, collect both approvals first. For a
single employee, either follow the same steps once or enable the pilot and
start with [Verify both roles](#verify-both-roles-and-the-mcp-result).

1. Finish the publication, source and app registration checks above.
   Agree when the pilot will be enabled. Each employee must be able to
   confirm before their own deadline.
2. Each employee opens their own registered app, selects the reviewed service
   and requests access. Keep that app and its settings for the confirmation.
3. In **Service access requests**, the owner matches the employee, app,
   publication reference and deadline of each request and approves both
   separately. Each employee should see **Approved** with no instruction to
   return to the app.
4. Right before enabling, check that both requests are still approved and
   that both deadlines leave enough time. If one has
   [expired or was withdrawn](#if-a-request-expired-or-was-withdrawn),
   replace only that request.

### Enable on the prepared installation

Use the approved restart procedure for the **same image and database**.
If the release process only offers a fresh install, stop. Repeating it
would lose the reviewed setup. Keep the app registration, issuer and keys
unchanged. Apply the checked settings with `Organizations:MemberPilot:Enabled=true`
across serving nodes. Verify the expiry and recovery workers start and can
record completion. Check the owner's publications and any approved requests
again before anyone signs in from the app.

Enabling the pilot approves nothing, gives no app access and does not show
that a read works. Employees with an approved request now see the instruction
to return to the app. Each one goes back to the same app with the same
settings and confirms their own request. Nothing needs to be installed again.

Use double underscores in environment variable names, for example
`Organizations__MemberPilot__Enabled`. Startup checks the pilot settings,
browser keys and exact migration history before seeding the app. Check the
[reviewed source requirements](reviewed-services.md#source-identity) separately.
The scope must match at confirmation and when resolving current access for
exchange or runtime. The existing publication, employee assignment and app
registration must also remain valid. Ordinary consent and request review can
still be available outside the configured pilot scope.

## Check the installed client before sign-in

On a Mac with Python 3.11+, `sandbox-exec` and **Codex CLI 0.144.5** on
`PATH`, IT can check the client from the repository root. Use a system
installation outside `/Users`, such as the Homebrew cask. The client
process cannot read files under `/Users` during the check. No work
profile or login is needed.

```sh
python3 -IB operations/employee/codex_http_check.py
```

The check starts the installed [Codex app-server](https://learn.chatgpt.com/docs/app-server)
in a temporary directory with a separate configuration and an ephemeral
thread. It sends no prompt. The CLI connects over
[Streamable HTTP](https://modelcontextprotocol.io/specification/2025-06-18/basic/transports)
to one temporary source on the loopback interface. The fixture accepts
only the [synthetic document](../../sdks/conformance/runbooks-v1.json).
There is no remote URL argument. The source has no login or token service.

Expect a zero exit status and a short JSON report. Check these results in order.

1. `discoveryBeforeRead` confirms the client listed only
   `runbooks__get_runbook` with the expected input schema and read-only
   hint. No document was read during listing.
2. `textAndStructuredMatch` and `receiptMatched` confirm the complete
   document in both representations and the unique source receipt. The
   successful response leaves out `isError` on the wire.
3. `requestsMatched` confirms each call reached the local source with
   its own temporary request tag. `nextCallUnavailable` checks that the
   same client received an explicit tool error without the previous
   document. Expect two calls and one successful read. The error is a
   programmed fixture response. The tags stay in the local check.

On failure check the CLI version and local prerequisites before trying the
work setup. A timeout leaves the result inconclusive. The automated tests
cover the fixture and response checks. Run the command above separately
for evidence from an installed CLI.

Keep this result separate from the employee pilot. It cannot establish
desktop app behavior, work sign-in, an actual shared read or withdrawal.
Run the live acceptance below with distinct accounts and check that a
newly refused employee call causes **no** new read at the source.

## Prepare a Codex CLI work profile offline

For an employee using **Codex CLI 0.144.5**, prepare a separate work
configuration before registering the app. The
[callback implementation in that version](https://github.com/openai/codex/blob/rust-v0.144.5/codex-rs/rmcp-client/src/perform_oauth_login.rs#L419-L552)
uses a suffix derived from the server URL. Check other versions and desktop
apps separately. The callback number on a request identifies a registration
entry. Choose the actual local port separately.

From the repository root with Python 3.11+, calculate the full address.
Replace the sample values with the CLI version, the exact shared address
from the listing and an available port on the employee's machine.

```sh
python3 -IB operations/employee/codex_profile.py callback \
  --codex-version 0.144.5 --endpoint https://team.example.test/mcp --port 45127
```

For this example the result is `http://127.0.0.1:45127/callback/UsePy6Zzu6rj`.
Check the complete string against both `Korat:Cloud:SpaceMcpOAuth:RedirectUris`
and `Organizations:MemberPilot:RedirectUri`, and the public client ID against
both client ID settings above. Keep the registration stable across requests.
A registration change invalidates prior approvals. Supply the address from
the actual registration for the second step.

```sh
python3 -IB operations/employee/codex_profile.py profile \
  --codex-version 0.144.5 --endpoint https://team.example.test/mcp --port 45127 \
  --client-id public-example \
  --registered-callback http://127.0.0.1:45127/callback/UsePy6Zzu6rj
```

The utility checks the supplied strings locally and prints TOML only on a
match. It cannot inspect a registration, check port availability or change
client settings. Use canonical lowercase HTTPS DNS names or IPv4 addresses
with the exact `/mcp` path. Omit the default HTTPS port. Use a loopback port
from 1024 to 65535. Supply only a public ID, never a client secret.

To compare a catalog copy before the request or after approval, use the **same
original values from IT** both times. The optional `compare` command takes
the same options as `profile`. Feed it only the standalone public snippet
using standard input. Never supply a personal configuration, credentials
or an entire working profile. For example, if `catalog-copy.toml` contains
only the copied snippet:

```sh
python3 -IB operations/employee/codex_profile.py compare \
  --codex-version 0.144.5 --endpoint https://team.example.test/mcp --port 45127 \
  --client-id public-example \
  --registered-callback http://127.0.0.1:45127/callback/UsePy6Zzu6rj < catalog-copy.toml
```

Exit code 0 means the snippet matches the expected text, allowing LF or
CRLF and an optional final line break. The check prints no settings. On a
difference, stop and check with IT. A matching URL alone cannot establish
that the application, callback port and scopes match. Keep using the original
work configuration after approval. This comparison cannot check the installed
configuration, live registration, approval or access.

Give the employee a dedicated work configuration with this single entry.
Keep `mcp_oauth_callback_port` at the top level as it affects the entire
configuration. Leave personal settings untouched. Keep the default callback
URL and let resource discovery supply the shared resource once. Do not add
identity scopes, a callback override or another resource parameter.
If the port is busy or the address differs, resolve this with IT before
starting a request.

**Open the work profile.** Ask IT for the directory containing the prepared
`config.toml`. In a macOS or Linux terminal, replace `$HOME/Work Codex` in
both commands with its absolute path. Keep the double quotes. Use the
full path instead of `~` inside quotes. Each command selects the work
directory only for that invocation.

```sh
env CODEX_HOME="$HOME/Work Codex" codex mcp get work_catalog
```

Check that the entry is enabled and shows the exact shared URL from IT.
If it is missing, disabled or different, stop and ask IT to check the profile.
Even a matching URL cannot confirm the client ID, callback or permissions.
Keep the output private.

Once IT has verified the profile, start
[sign-in](https://developers.openai.com/codex/mcp/) and follow the browser
prompt with your work account.

```sh
env CODEX_HOME="$HOME/Work Codex" codex mcp login work_catalog
```

Keep [one Codex running](#run-one-codex-per-work-profile) with this directory.

After approval, repeat the login command with the same directory. Reuse
your `env CODEX_HOME=…` prefix when starting Codex CLI for the
[two-role check](#verify-both-roles-and-the-mcp-result) below. Verify
sign-in, the available tools and a successful read separately.

**Testing several profiles on one Mac.** When preparing sign-in with
Codex CLI 0.144.5 `app-server`, start one attempt at a time. Separate
profiles for this pilot use the same registered callback port. In a local
test, the client still reported the port busy after a timeout. If this
happens, exit only the isolated test process dedicated to the expired
attempt. Retry with the same profile and registered callback. Keep working
connections open. If you cannot identify that process or the error persists,
ask IT for help.

## Offer settings in the employee catalog

For an existing eligible pilot, opt in at startup with
`Organizations__MemberPilot__CodexCliVersion=0.144.5`. First use the offline
steps above to confirm the exact public client, address and registered
callback on this installation. Keep the registration unchanged while requests
are in flight. The setting alone cannot enable the pilot or register a client.

1. As the eligible employee, choose the reviewed service in **Catalog** →
   **Shared with you**. Open **How to request access** and expand the Codex
   instructions. Before the first request, compare the copied configuration
   with the offline output. Use only a separate, empty work configuration.
2. While the request is pending, expect no configuration. After approval,
   refresh sent requests. The return guide offers a copy to compare with
   the original. Continue from the same work configuration. Stop and check
   with IT if the values differ. After confirmation or withdrawal the
   comparison must disappear.
3. Older tabs still use the ordinary guide. Reload to request the new option.
   If the version, application or callback cannot be verified, follow the
   ordinary IT instructions. To disable the option restore the previous
   setting and restart. Refresh open listings. This does not withdraw
   requests, revoke access or erase copies the employee already made.

## Check owner access on the pilot build

For stage 7, the owner may connect the app again after an upgrade or a
rollback. The pilot can start with a new connection. Renewal of a connection
from a previous release is outside this acceptance check.

1. Start the connection from the registered app. Sign in as the Space owner.
   Match the full client ID and Space ID to the intended app and Space.
   A fixed address can use a slug that differs from the Space ID. If the page
   also shows an employee offer, use the separate owner section. In a long
   list, use the arrow keys to choose a Space, then Tab to the decision.
   Check both the client ID and Space ID beside the buttons, even for
   a fixed Space. If you change the selection, confirm that the Space ID
   updates and the client ID stays the same. Cancel if either ID is missing
   or differs from the expected value.
2. Complete the usual consent flow. Establish the owner's independent access
   to the reviewed service and read the
   [synthetic fixture](../../sdks/conformance/runbooks-v1.json).
   Compare the result with the fixture and keep this connection for the
   selective removal check below.
3. For the two-employee exercise, complete the steps below through the
   first successful read for each employee in a separate client profile.
   Use the same registered app and service for all three readers. Remove
   only the first employee's assignment. Confirm that the next read fails
   for that employee. Repeat the owner's and second employee's reads on
   the same build without reconnecting either client. On a two-node Hub,
   also check that both nodes observe the removal.

If the app prompts for consent after an upgrade, start from the app and
choose the intended account and Space again. Older clients with one
registered callback could omit `redirect_uri`. A new connection is also
appropriate when that behavior is unknown. Reconnecting does not require
revoking consent. Revocation can close other sessions for this app and Space.

**Access → Connected apps** shows the date of the saved consent. The same
row and date can survive a new approval. Verify use with a read. Record only
the build, app version, fixture labels and outcome. Omit links, session data
and tokens.

## Verify both roles and the MCP result

If the employee already has an approved request from
[the preparation](#collect-the-requests-while-entry-is-off), match its
reference and deadline and continue with step 3. Once the pilot is on, every
further employee of the same service follows these steps on the running Hub.
None of them needs a restart.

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
   session. The deadline to confirm remains 24 hours from submission.
   Reopen the employee's listing. Match the app ID and request reference.
   Open **Resume in this app** and copy the configured shared address.
   Check the original callback number (if shown), resource and scopes in **View
   request**. Both inboxes must still show the same approval and deadline.
   Another app with a pending request keeps its own status, even if its name
   matches. In separate cases, change the registration or return a listing
   address different from the approved resource. Each must hide the copy
   action for that approval. Keep the original registration for step 3.
3. On the running Hub, start a new attempt from the same app with the same
   registration, the exact callback, resource and scopes, and fresh state and
   S256 again. In **Your active requests**, compare the full
   **Request reference** and deadline with **View request** in the catalog.
   Choose **Connect** on the approved service only if both match.
   Verify that confirmation commits before the callback. Both accounts should
   see that confirmation was recorded. Verify code exchange in the app
   separately. Reload **Catalog** and find the confirmation under **Your
   service requests**. Open **View service**, even if the service is filtered
   out. Check that **View request** has focus for the same application and
   reference. It should take you back to that request. In place of the
   deadline, both accounts should now see that access lasts until it is revoked.
   The confirmed request must offer no resume or copy action. In a separate
   case, withdraw it in another tab before opening **View service**. Check
   that the old shortcut shows a notice and leaves the instructions closed.
   Choose **Review requests for this service** and check that focus moves
   to the history with the original withdrawal. Repeat with a different
   app registration or publication revision. In those cases the notice
   must offer no shortcut, even if another service has the same name.

   **Check for a connection attempt.** Refresh the same request in the
   employee's sent requests and the owner's inbox. In the employee catalog,
   also open the selected service. Confirmation and code exchange alone
   must leave the attempt message absent. Once Hub records a matching
   [opening](../architecture/member-opening-history.md#what-the-two-people-can-see-before-withdrawal),
   both people should see that Hub recorded a connection attempt. A previous
   attempt under the same approval can still be visible after an upgrade.
   The message cannot identify an app instance or establish a successful
   read. If it is missing, the outcome is unknown. On withdrawal, refresh
   again. Check the withdrawal result separately. A new approval starts
   without the previous attempt.

   If a callback is lost after confirmation or a session ends during an
   upgrade, try a permitted read in the original app. After an interruption
   reconnect with the same settings. Keep a working connection intact.
   Only the app can show whether it received the response. If the approval was
   consumed and the app cannot reconnect, the employee can withdraw that
   specific request. After a fresh check, **How to request again** appears
   when all requests for this listing have expired or been withdrawn.
   Submit from the app and check that the new pending request has a new
   reference and requires an owner decision. Return from the app again.
   The publication reference stays the same. The form must show only the
   new request reference for that service. Check that the withdrawn record
   keeps its original reference in the employee's history.
   Use a separate test identity for this recovery check so the
   original connected employee can continue to step 4.

   **After an employee withdraws a request.** In the employee's catalog
   and the owner's service access requests, refresh and expand the same
   original reference. Check **Withdrawn** and **Check after withdrawal**.
   Repeat once before confirmation and once after access has been issued.
   The first should show no issued access. For the second, compare with
   the [saved Hub decision](../architecture/member-removal-history.md#employee-withdrawal).
   A later approval has its own reference. Record any result in the app
   separately. Keep missing or incomplete checks open.

   **After a denial.** With a separate employee, decline a pending request.
   Verify that the listing keeps the denial and explains how to start again
   if the business need changes. It should offer no address or resume action
   for the declined request. Start a fresh connection in the same registered
   app. Select the same service and submit a new request. Check both inboxes
   for a different reference and the original denial. The hint should disappear
   while the new request is pending. Approve only the new request and confirm
   that the employee still needs to return to the app to complete it.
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

### Revoke one approval as owner

Run this separately from removing the employee from the Space. Use a
build with [owner revocation](../architecture/member-connection.md#revoking-one-approval-as-owner)
and synthetic accounts.

1. As Marina, open **Access → Permissions → Service access requests**.
   Expand Anna's approved request. Match the full request and publication
   references, employee, application registration, service and scopes.
   Keep Boris connected to the same service.
2. Choose **Revoke approval**. Check the details and cancel once. Verify
   both approvals are still present. Repeat and confirm only Anna's
   original request. If the outcome is unclear, refresh the requests
   before taking any further action.
3. In both inboxes find that exact request. **Withdrawn** records the
   decision. **Check after withdrawal** separately reports the status of
   earlier work. A response already received can remain in the app.
   Check that the original connection cannot start another read. Check
   fresh responses for Boris and Marina without reconnecting.
4. Anna stays in the Space and can submit a new request. Verify that a
   new decision and confirmation are required. Check the earlier result
   by its own reference. Repeat with an unused approval and verify that
   the original form can no longer confirm it.

The [server tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.OwnerRevocation.cs)
and [queued response scenarios](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedRemoval.cs)
exercise isolated fixtures. Record the separate installed-app results
before accepting the pilot.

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
dotnet test tests/Korat.Auth.Tests --filter 'FullyQualifiedName~OrganizationPublicationWebTests.ResponseConfirmation|FullyQualifiedName~OrganizationPublicationWebTests.ConcurrentResponseConfirmations|FullyQualifiedName~OrganizationPublicationWebTests.InvalidationCompletionCombined'
(cd apps/Korat.App && npm test -- tests/routes/service-requests.test.tsx)
```

Record the build, app, discovery and read result separately without cookies,
authorization URLs, callback parameters or tokens. The web tests use
in-process hosts and synthetic routing. Evidence from the specific app and
an isolated installation requires a separate run.

### Optional: check that an approval survives a restart

This is a separate exercise for the installation operator, for example before
a service upgrade. Connecting an employee does not need it.

Use a separate test employee with an approved, unconfirmed request. Restart
the host with the same registration, database and keys. Both inboxes should
still show the same request reference, approval and deadline. The employee
can then confirm from the same app. Colleagues who were already connected
should read again without a new request or approval, possibly after their app
reconnects.

The [registration test](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ClientRestart.cs)
covers the approval with an unchanged and a changed app registration. Record
the result from the installed apps separately.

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
