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
