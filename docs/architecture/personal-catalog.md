# Employee catalog

[Product #40](https://github.com/korat-ai/mcp-hub/issues/40) gives an employee
a direct Catalog destination on desktop and mobile. Search and results stay
on one screen. Opening details on a phone keeps the filter for the return
journey. The sidebar and mobile tabs retain the owner's pending work on
Overview. Publication review stays in Account → Team sharing.

## Which actions a person gets

| Row in /app/catalog | Data authority | Next step |
| --- | --- | --- |
| Owned HTTP service or asserted local service on a live publisher | The signed-in account's default Space and its Orleans grain | Copy setup instructions for that Space. The client must still authenticate and request the appropriate grant. |
| Owned local service on an unreachable publisher | Same Space, matching publisher identity and current presence | Show the owner's server detail page. |
| Approved team listing | Current SSO proof, assignment path, source revision, approval and recipient | Open a freshly verified summary showing the organization, Space, execution mode and approval time. There is no owner URL, management action or implied permission to use it. |

The shell calls `GET /api/catalog` without a Space, account or search term.
It is a full-scope, private, non-cacheable read. Personal content comes from
the Space grain. The service cross-checks the original default Space again
after the reads. A missing default returns 403 with `no_default_space`.
Keep a valid session in place and explain that the personal catalog is
unavailable. The organization
projection filters by the approved recipient before building any summary.
The server rechecks the same publication policy as Team sharing.

When organization sharing is disabled, personal setup still works. Without
an organization proof, the user can continue to SSO and return to Catalog.
A bearer identity never borrows the browser's organization proof.
A role change, withdrawal or source change is visible on the next read.
The page drops stale results on a failed refresh or account change. Plain
text search only filters returned service and Space names in memory.

## Checking a service request

The optional [employee review](member-connection.md#3-request-owner-review)
section uses its own browser API. The employee can refresh and withdraw
requests here even if personal setup is unavailable. The owner uses
**Access → Permissions**. Keep access to the review independent of a failure
to read existing grants. For an unavailable feature hide the section. For
a failed first read show recovery. Never treat a failed read as an empty
queue.

## Opening an approved listing

Only an explicit selection reads the [current publication](member-connection.md)
using its opaque ID. A fresh check is required even if the list is still on
screen. The details endpoint verifies the browser session and the original
assignment, source and candidate. Treat missing and unavailable entries the
same. Clear the old details and offer a return to refreshed results, keeping
the search term in memory. A similarly named service must never take the
place of the original selection. The approval time is the decision time,
displayed in the browser's time zone and chosen UI language.

If a fresh, complete catalog no longer contains the shared publication
selected from the results, clear that selection and ask the employee to
choose again. Even if the same ID reappears later, wait for an explicit
selection before fetching its details. A local filter or an interrupted
read does not establish that a publication has disappeared.

### Finding the right application

If two shared rows have the same visible service and Space names, the list
and inspector show a publication reference. Use the first eight hex digits
as on the app's review form, or the full reference when the prefix repeats
in the catalog. Keep the opaque publication ID as the selection key. When
the listing's names have changed since selection, offer fresh results.

After the listing check, refresh the same inbox used by **Your service
requests**. An earlier read cannot establish the next step for this visit.
Wait for an explicit refresh or decision already in progress to settle.
Keep the inspector free of instructions while the inbox is loading or
the result of an update is uncertain. Hide the previous inbox when a
catalog or listing read detects an account change. A user without a
personal Space can still review requests through the independent inbox.

**Requests for this service** displays only the current employee's sent
rows for this publication and revision. The reviewed timestamp, service
name, organization, Space and mode must also match. Preserve each request
ID even when several apps share a display name or a client has requested
multiple scopes. **View request** expands and focuses that exact disclosure
in the existing queue. Opening it sends no decision. A registration change
applies to the account, so it cannot identify the affected service. Keep
that notice separate. If a fresh read has no matching requests, explain how
to start a connection in a registered app and select the service. Withhold
that guidance while loading or after a failed read.

**How to request access** appears when the current inbox has no match,
the app registration is unchanged and the [listing response](member-connection.md)
includes the shared address for this installation. Check the exact browser
origin and the path `/mcp` before offering Copy. Keep the ordinary
instructions when the address is absent or unsuitable. The employee opens
a registered app, enters that address and checks the organization, Space,
service and publication reference before submitting. Opening the guide and
copying either the address or a configuration make no request to the server.

The ordinary guide leaves client setup to IT. With the
[optional profile](../operations/member-pilot.md#offer-settings-in-the-employee-catalog)
the guide can show one standalone Codex CLI 0.144.5 configuration. Use the
selected listing and fresh sent history together. Show setup on first use.
For a return, show comparison only for the exact unexpired approval, version,
public client, resource and scope with a current `returnToApp` hint. Check
again at copy time. Suppress settings for conflicting revisions, ambiguous
active requests or an unresolved withdrawal. Refresh the selected listing
after the employee refreshes sent requests, even if the inbox looks identical.
Keep the configuration out of reminders, URLs and persistent storage.

Opening a guide to submit a request starts a 30-minute return window. Keep only the
account, publication and reviewed revision IDs and an expiry time in tab
session storage. A second guide replaces the first. If storage is blocked,
the employee can still select a service manually. The reminder contains
no service name. Show it only after checking the current account and
catalog. **Return to service** checks them again, opens the exact publication,
verifies the reviewed revision and refreshes the inbox. Never follow a
replacement by name. A dismissed or expired hint conveys no access.
No application credentials, consent or sign-in state travel in the hint.

Only an unexpired approval with an explicit `returnToApp` hint directs the
employee to confirm in the same app. Check expiry at receipt and while
the page remains open. An approval on its own establishes the
owner's decision. A confirmation records a browser decision. Check the client
and the service independently for a connection and a completed read. The
[employee pilot](../operations/member-pilot.md) describes these checks.

## Returning from an app or an upgrade

An upgrade can end a session. Preserve the owner's decision, the original
deadline and the employee's request history. A lost client connection alone
does not change the request state. Use the fresh listing and inbox above to
decide what the employee can do next.

- **Resume in this app** belongs to one unexpired approval with
  `returnToApp`. Keep it beside the app and request references, including
  when two apps have the same name. To offer a copy action, require the
  installation's verified address to match the request resource exactly.
  Copy the listing address. Never construct a link from an app name,
  callback, or saved request. The employee can compare the original app
  settings in **View request**. Expiry or revalidation closes the disclosure.
- **Confirmation recorded** means the employee has already used that
  approval. Check the original app for a connection before taking further
  action. A different scope with `otherConfirmed` cannot replace it.
  These states do not offer another confirmation.
- **How to request again** is available when every matching request has
  expired or been withdrawn. Keep the earlier decisions visible. A new
  submission in the app requires a fresh owner decision.
- **Denial** stays in the history. If the employee's business need changes,
  a short note explains how to start a separate request in a registered
  app. Show it once, only when all matching requests are denied, withdrawn
  or expired, at least one was denied and every resource matches the
  verified address. The note offers no address, copy button or resume
  action. A pending request or live approval suppresses it.

When an open shortcut loses its original action, keep the instructions
closed. Offer **Review requests for this service** only if the verified
inbox still identifies the same request and settings. A recorded confirmation
can replace `returnToApp` on the same unexpired version. A withdrawal needs
a new version. Expiry needs the server's expired status and the original
deadline to have passed. A local clock tick alone closes the guide.
Unresolved withdrawal receipts and registration changes block this shortcut.
Keep the latest matching inbox decision for that visit, even if a temporary
error hid the listing. It can suppress old instructions but cannot supply
listing data. An older approval cannot replace a confirmation, withdrawal
or expiry. A retry can still check a server-reported expiry after the deadline.
Match the request by identity even when a newer request sorts first.
Remember a local submission on that open shortcut before the write starts.
If the response is lost, a later withdrawn row alone cannot release it.
On activation, check the current visit and reads again, keep the revision
pinned and focus the history heading. The ordinary listing rules then apply
to all matching requests. A verified local withdrawal keeps its existing
automatic return.

The listing and the inbox are two reads. If a label, mode or approval
timestamp disagrees for the same publication and revision, keep the full
inbox available and ask for a catalog refresh. Do not interpret the mismatch
as permission to start again. On open and copy, check the current account,
catalog, listing and request states even if a refresh has just started and
the previous controls are still visible. Opening either guide keeps the
selected revision fixed for this visit. A replacement needs a new selection.

The application checks the account, client, callback, resource, scope and
approval again during [confirmation](member-connection.md). Help never
launches a client, submits a form or alters a decision. Resuming an
approval does not write a new return reminder. The account-wide
registration warning suppresses copy actions across the listing because
the inbox does not identify which application changed. Older servers
without an address keep their existing text guidance.

## Verification and limits

Run the `OrganizationPublicationWebTests` class with a disposable PostgreSQL
instance and the frontend's `tests/routes/catalog.test.tsx`. Include two
same-named services in different Spaces. Approve the shared one for a
specific employee, verify the reviewer sees no listing, then withdraw and
refresh. The employee still sees their own setup. Assert there are no new
grants or agent clients. Repeat on mobile with keyboard navigation.

The route does not probe a remote service, create a client or start a tool
call. [Member consent and runtime access](https://github.com/korat-ai/mcp-hub/issues/21)
require a separate decision for the actual account, client and target
Space. Access must be rechecked at use even if a stale page remains open.
