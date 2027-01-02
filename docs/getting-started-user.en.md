# Using Korat MCP Hub

[Русский](getting-started-user.ru.md) · [Español](getting-started-user.es.md)

## Sign in and choose your language

Open `<cloud-url>/app/signin` using the HTTPS address from your operator.
The available sign-in methods depend on the deployment. You can register
without a team invitation. To see listings shared with you, sign in through
your organization's SSO and accept the team's invitation.

Open the globe menu on the sign-in page or in the console header on desktop
or mobile. Choose **English**, **Русский**, **Español**, or **Use browser
language**. A manual choice belongs to this browser and leaves your account,
current page, and permissions as they are. Automatic mode recognizes regional
variants and falls back to English if none of your browser languages match.

## Find the right service

1. Open **Catalog**. Search by service or Space name, then select a result to
   see its details. When names match, check the Space name and which section
   contains the result.
2. Under **Your services**, **Space setup** leads to connection instructions
   for the Space you own. If a local service shows **Publisher offline**,
   restore its publisher runtime before trying the service.
3. Under **Shared with you**, open a result marked **Service listing**.
   This label stays visible after you confirm a request. The listing itself
   grants no tool access. Permissions depend on your account and app.
   Only the owner can connect
   a client to the whole Space. Your organization may allow requests for
   one service.
   If prompted, select **Continue with SSO**, then **Refresh catalog** to check
   for a listing. If a search has no matches, try another service or Space name.

Check **Organization**, Space and **Publication approved at**. This timestamp
shows when the service was approved for the catalog. Open your request to see
the decision for your app.
The Hub verifies the publication again when you open it. If someone has
withdrawn it, choose **Back to refreshed results**. A service with the
same name in your own Space is a separate result. If **Shared with you** is
missing, clear the search first. If the listing still does not appear,
ask the owner whether it was shared with your account.

If verification fails, the Hub hides the old list. Choose **Try again** to
check the same listing, or **Back to refreshed results** to reload the list.
If prompted, use **Continue with SSO** to verify your account.

## Ask the Space owner about one service

Open **How to request access** on the shared listing for the team address.
The address under **Your services** connects your own Space. For Codex,
expand **Codex CLI (work profile)**.

- **First connection.** If IT offers **Copy work settings** and you use
  Codex CLI 0.144.5, paste the whole block into an empty `config.toml` in a
  separate work directory (`CODEX_HOME`). The port applies to the whole
  configuration. In a terminal using that directory, run
  `codex mcp login work_catalog`.
- **Existing configuration or no copy option.** Use the profile supplied by
  IT. Run `codex mcp login <name>` with the original entry name.
- **After approval.** Return to the same entry and repeat the command.
  If you see **Copy settings for comparison**, compare the address, public
  client ID and port. Keep your existing settings. Confirm the original
  request in the app.

Leave personal settings untouched. If a value differs, the port is busy
or you need a work profile, contact IT before continuing.

If your organization has enabled the trial, start in the registered app and
sign in with your work account. Check the app, Space owner, organization,
service revision and requested permissions. When two listings have the same
name, compare the **Publication reference** on each one. Select one listing
and choose **Request access to this service**. If you can only save consent,
the owner will receive no request. Ask your app administrator to check the
registration before trying again.

Open the request to see the full **Publication reference**. The short code
on the form matches its first eight characters. If several publications
start with the same eight characters, the form shows the full code without
hyphens. Check the Space and service revision as well before deciding.

- As the employee, follow the receipt to **Catalog → Your service requests**.
  If the app times out, check there before trying again. Choose **Refresh
  requests** for the latest decision. Use **Withdraw request** to cancel a
  pending or approved request. You can do this without a personal Space.
- As the owner, open **Access → Permissions → Service access requests**.
  Check the employee, app, service and deadline. If a callback number appears,
  compare it with the employee's screen. Choose **Approve** or **Deny** and
  confirm.

If you start again in the same app with the same permissions and callback,
look under **Your active requests**. Each entry shows the original deadline
in UTC. The publication approval date tells you when the service was
reviewed. Check the request status to see whether its owner has replied.
You can send a new request only for a listing without an active request.
**Cancel this attempt** leaves earlier requests in place. To withdraw one,
use the catalog.

After withdrawing a request, select **Refresh requests** and expand the
original request. Under **Check after withdrawal**, the employee and owner
can see whether access was issued and whether Hub finished checking earlier
activity. If evidence is incomplete or the field is missing, completion is
unconfirmed. The result applies only to this request. The app may still
have responses it already received.

The employee connection pilot is off by default and applies to one reviewed
service and app on a separate installation. For a request in that pilot,
both accounts see that the employee needs to return to the app after approval.

1. In the catalog, open the approved service and select **View request**.
   Find the full **Request reference** and **Deadline** in UTC in the
   expanded details. The same publication can have several requests.
2. Start a fresh connection from the same app. Under **Your active requests**,
   match the full request reference and deadline. Check the permissions and
   callback number, if shown. Choose **Connect** only if the details match.
3. If confirmation is unavailable or the reference differs, stop. Ask your
   administrator to check the app registration, exact callback address
   including port and path, service address and permissions. Keep a working
   connection intact. Do not forward the sign-in link.

If the status changes while the service is open, choose **Review requests
for this service** when available. Match the request reference and deadline
before continuing. If you only see a warning, refresh your requests first.

Both accounts can see that confirmation was recorded. A second request with
different permissions cannot automatically replace an existing confirmation
for the same app and service. In the app, check that the expected tool
appears, then try an approved read and check its result. If it works,
you don’t need another request. If the connection dropped, reconnect with
the same settings. Only if the app can’t reconnect, for example because it
never received confirmation or wasn’t used for a long time, withdraw that
specific request and submit a new one from the app. The Space owner must
approve it.

The request and its approval wait 24 hours from submission. Confirm access in
the app within that time. Confirmed access has no end date. It lasts until you
or the owner revokes it, or until the service, your place in the team or the
app registration changes. A server restart with the same registration keeps
the original request and your access. If the app registration changes, send a
new request from the app.

The app's own connection is shorter than the access. The form says how long
it lasts before you send the request. The owner sees the same in the request
under **App connection**.

- Without renewal the connection lasts about an hour.
- With renewal the app stays connected without signing in every hour. After
  about two weeks without use the connection ends. Keep one Codex window open
  per work profile. A second window with the same profile can end the
  connection for both.

## Share a listing for review

Where team sharing is enabled, open **Account → Team sharing**. The Space
owner with organization administrator rights invites colleagues by account ID.
Each colleague accepts in their own account.

1. In **Services**, choose **Assign roles** and select an eligible service.
   Use different accounts for **Publisher**, **Reviewer**, and **Recipient**.
   The owner can be the publisher.
2. The publisher selects **Submit for review**. The designated reviewer
   checks the Space, service version, and people, then selects **Approve** or
   **Reject**. Approval adds the summary to the recipient's catalog.
3. The owner, an authorized publisher, or the reviewer who approved the
   listing can select **Withdraw**. This closes the role assignment and removes
   the summary from the recipient's catalog. The recipient can select
   **Refresh catalog** to see the change.

If you leave **Services** before the decision returns, reopen it in the same
tab. Wait for the list to refresh. If the result is uncertain, check the
service version and people before you choose **Retry action**. **Dismiss
retry** closes the reminder and refreshes the list. It cannot undo a saved
decision.

## Connect a client to your Space

1. On **MCP servers**, copy the URL from **Connect an MCP client to this Space**.
   For a personal connection, use your Hub address ending in `/mcp`, for
   example `https://hub.korat.ai/mcp`.

   ```text
   https://<cloud-host>/mcp
   ```

   Add it to Codex or another client as a remote **Streamable HTTP** server
   with OAuth. For a TOML example, open **Setup details for Codex and other
   clients**. A client limited to stdio cannot connect directly.
2. Start OAuth in the client. In the browser, choose one Space. On **Authorize
   access**, check the application and Space before choosing **Allow** or
   **Deny**. For another Space, add a new entry with a different name in
   your MCP settings and authorize it separately.
3. Each server needs separate permission. If the Space is empty, add a server
   first. In the client, use `request-access__<server>` when offered. After the
   owner approves, invoke a known read-only tool and check its result.

To connect to a specific Space, select **Use a URL specific to this Space**
in the setup details and copy the generated `https://<cloud-host>/mcp/<space>`
URL. As the owner, you can also find this URL under **Space connection
instructions** for an eligible entry in **Your services**. Existing connections
can keep their URLs.

## Review and revoke access

- In **Overview → Pending access requests**, open the request. Check the client
  and server, then choose **Allow access** or **Deny**. If the overview shows
  **Compare commands**, compare the previous and current command and arguments
  in the request details. Check the new program on the publisher's machine before
  approving it again.
- In **Access → Permissions**, choose **Revoke** for the specific client and
  server. This blocks new sessions and closes sessions using that permission.
- In **Access → Connected apps**, choose **Revoke** and confirm with
  **Revoke access** to disconnect the application's OAuth access to the Space
  and close its sessions. To remove a catalog listing, use **Withdraw** in
  **Team sharing → Services**.

## Manage your account

Open **Account** from the profile icon in the header. Use **Profile** to
update your display name and check linked sign-in providers.

- In **Security**, select **Revoke** next to another browser session and
  confirm with **Revoke session**. To confirm an email change, follow the
  verification link sent to the new address.
- In **CLI Tokens**, select **Revoke** and confirm with **Revoke token**.
  This action applies only to the selected Hub-issued token listed here.

## Set up a local publisher

Use these commands on the machine that will publish the local MCP server.
For a personal connection, add the Hub URL ending in `/mcp` to the remote
MCP client and choose a Space at sign-in.

Replace `<cloud-url>` with the Hub HTTPS address. Replace
`<server launch command>` with the command that starts your MCP server,
keeping the outer quotes.

```bash
korat login --cloud <cloud-url>
```

The CLI opens a page where you approve it: at the Hub, or at your sign-in
provider if the Hub uses one.

- **Approved at the Hub.** `korat logout` removes the credential and revokes
  it. You can also revoke it under **Account → CLI tokens**. It ends after 90
  days without use and after one year in any case.
- **Approved at a provider.** `korat logout` removes the local copy only. The
  access token can remain valid until it expires. Manage the sign-in session
  at the provider.

```bash
korat mcp add my-server --command "<server launch command>"
korat up
```

`korat up` runs the publisher in the foreground. An installed CLI can use
`korat service install` to run it in the background. If both run, `korat up`
serves the apps, and the service takes over again after `korat up` has ended.
Check availability with these commands.

```bash
korat status
korat runtimes
korat mcp list --ids
```

To run the Hub itself from source, see [Getting started](getting-started.md).
