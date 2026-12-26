# Tool permissions within a grant

## What the catalogs carry today

In [#131](https://github.com/korat-ai/mcp-hub/issues/131), the .NET CLI and
Space-MCP catalogs share [ToolInfo](../../src/Korat.Mcp/AggregationContracts.cs).
They keep `title` and `annotations.title` separately and preserve each of
the four optional booleans below. A missing or wrongly typed field stays
unknown and is omitted on output. Explicit `false` and valid siblings survive.
Replacement rebuilds the entry from the new listing. The original machine
name still routes the call. Namespacing, source attribution, input schemas
and synthetic control and access tools retain their existing behavior.

The [MCP 2025-06-18 schema](https://modelcontextprotocol.io/specification/2025-06-18/schema#toolannotations)
describes these annotations as advisory. A service can misdescribe its
behavior. Grants still cover the server. The projected metadata adds no
permission settings or enforcement. Independent [publication
review](publication-review-policy.md) remains a separate decision.

Space-MCP and the local CLI both follow paginated listings. Neither projected
catalog is a complete approval record. For example, the client-facing
projection omits the upstream output schema. Collect review evidence before
the projection, at a point that can verify the whole listing and its scope.

### Pending calls in an employee session

An employee requests a runbook. While the request waits, the service changes
the output schema without changing the tool name. Both listings can look
identical in the app. With [#137](https://github.com/korat-ai/mcp-hub/issues/137)
the earlier request cannot move to the new definition. A fresh request can
use the new definition under the existing service-wide grant.

1. [Read every page](../../apps/Korat.Cloud/Mcp/Space/SpaceBackendSession.cs)
   within the existing limits of 100 pages, 10,000 tools and 8 MiB of
   reserialized responses. Pass [opaque cursors](https://modelcontextprotocol.io/specification/2025-06-18/server/utilities/pagination)
   through unchanged. Reject ambiguous pages, duplicate names and duplicate
   JSON keys. A complete empty list removes all operations. If initial
   discovery fails, the member receives a service-unavailable error until
   a complete list is available. A cached listing can outlive an idle
   disconnect while the binding remains valid.
2. [Compare entire tool objects](../../apps/Korat.Cloud/Mcp/Space/MemberToolDefinitions.cs)
   by original name before formatting. Include extensions, both schemas,
   titles and annotations. [JSON comparison](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsonelement.deepequals?view=net-10.0)
   ignores object property order and preserves array order. Each changed or
   returning name gets a fresh version, even after a change followed by a
   restore. Unchanged names keep their versions.
3. [Install the result](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.MemberTools.cs)
   only for the current read, backend and authorized member binding. The
   binding includes the activation, Space, service and grant. Check the
   consumer separately. A change notification supersedes a read in progress.
   Withhold member listings and calls until a complete refresh succeeds.
   Two notifications without an intervening complete read break continuity
   for every name. Ordinary idle reconnects can preserve identical definitions.
4. Both dispatch paths remember an opaque version before their first
   asynchronous permission check. [Orleans can interleave requests at waits](https://learn.microsoft.com/en-us/dotnet/orleans/grains/request-scheduling).
   Recheck the version before each handoff and before returning a result from
   the grain. Only selections without a worker witness retain the single
   retry after confirmed non-delivery.
   A withheld result cannot undo an operation already sent. Treat that
   outcome as uncertain. Never infer that an operation is safe to repeat.

The call path still holds these opaque versions in memory. [Member tool
observations](member-tool-observations.md) from [#141](https://github.com/korat-ai/mcp-hub/issues/141)
optionally record separate durable generations for review of employee grants
to anonymous HTTP sources. These generations have a stricter continuity
boundary across backend connections and HTTP notification streams.
[Restricted selection](employee-action-entry.md) requires the current
durable generation and the installed definition on this specific backend.
Neither comparison can tell what a person saw before dispatch, detect silent
server changes or attest to one upstream revision across pages. A service-wide
grant still covers new tools. The owner editor and coordinated delivery
remain in [#9](https://github.com/korat-ai/mcp-hub/issues/9).

The [reader](../../tests/Korat.Auth.Tests/SpaceMcp/MemberToolDefinitionTests.cs),
[queued call](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.ToolContinuity.cs)
and [reopen](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.ToolReopen.cs)
tests use synthetic in-memory sources. Check both the source's received
requests and the responses released to the caller.

### A verified action waiting for HTTP dispatch

With [#332](https://github.com/korat-ai/mcp-hub/issues/332), a complete employee
listing backed by the same live worker before and after discovery can carry
an additional, short-lived check. This requires the optional observer, a
covered anonymous HTTP execution and a recorded notification stream.

1. Both entry points select the original tool name, the local definition
   version and the live evidence together. Recheck the same publication,
   receiver registration and backend after waiting. A refresh, lost worker
   or replacement cannot supply new evidence for a pending call.
2. [Routing](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.cs) matches
   the session, connection, sender and HTTP service. A separate internal
   Orleans method carries the evidence beside the original request bytes.
   A missing route or incompatible receiver ends the attempt. The service
   never receives these fields. A mixed fleet with old senders cannot
   promise this check.
3. The [HTTP worker](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.ToolWorkers.cs)
   keeps the selection in its queue. After loading permission it checks
   the consumer, grant, activation and version, execution, live stream,
   change version and original action. It starts the HTTP send under the
   same lock used to record a change, then releases the lock before awaiting
   the response. A change from a sibling worker on this grant invalidates
   even an unchanged name. An independent grant keeps its own version.
4. If the source reports a change while the first call is running and a
   second waits behind it, the worker withholds the first result and skips
   the second send. Both failures keep their original request IDs while
   the return route is live. The aggregator checks the worker again before
   its final authority and catalog checks. No automatic retry follows.
   A lost return route can still time out. An already sent call can have
   effects even if its result is withheld.
5. A missing route or ambiguous receiver failure retires the backend. If
   a live worker reports a different version before a notification reaches
   the aggregator, the next catalog pass requests a fresh listing. A
   delayed reply cannot invalidate a newer publication. A timeout reading
   the worker withholds the response without asserting that a change occurred.

The send boundary is the start of the HTTP client operation. The Hub cannot
observe an unreported service change or recall a request already in flight.
On return, a sibling change after the last worker read can go unnoticed
while the final authority read is pending, unless the local observer also
receives the change. These separate reads do not form one atomic snapshot.
Service-wide grants still accept new requests under their existing policy
when discovery has no live evidence. It is unsafe to apply that fallback
to a future restricted grant. The [queue and publication tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.MemberToolDispatch.cs)
use isolated employee records, an in-memory delivery adapter and a fake
HTTP handler. They count sends separately from returned results.

### Reapproving a personal app

Marina revokes an app's access to Runbooks and approves it again. Even
with the same service definition, the new grant cannot authorize a call
already waiting under the old one. In [#139](https://github.com/korat-ai/mcp-hub/issues/139),
[admission](../../apps/Korat.Cloud/Gateways/Admission/SessionAdmission.cs)
checks the grant selected during discovery and returns the admitted grant
ID internally. The ID stays off the MCP wire.

The [Space aggregator](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.cs)
keeps that ID and the approved service definition digest with the tool
catalog across idle disconnects. It checks the active approval for the
session's Space, consumer and service before forwarding a call and releasing
its result. Only confirmed non-delivery permits one retry under the same
approval. A replacement requires fresh discovery. A late refresh or failed
reopen for the old grant cannot replace or evict the new connection.

The [sender](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.cs)
checks the decision before HTTP dispatch, backplane publication or a
local write. A queued local write checks again after waiting. Other
sessions can use the writer during that read. This check ends at handoff.
It does not make two repository reads atomic with a write or recall
work already handed to a remote machine.

In an in-memory check, hold one call before forwarding and another reply
after delivery. Replace the grant, then release both waits. Expect zero
deliveries for the queued call and no old result for the app. Verify that
a fresh call succeeds after rediscovery and a second service keeps working.
Withholding a reply cannot undo work already sent. This check covers
personal tool calls within one activation. It cannot establish per-tool
approval or verify a live client, transport or remote publisher.

### Discovery in the local .NET client

The [local client](../../apps/Korat.Cli/Mcp/Aggregation/BackendSession.cs)
requests the first page without a cursor. A nonempty `nextCursor` is opaque.
Even an empty page can point to more tools. The session replaces its list
only after the final page, under one discovery deadline (20 seconds by
default). It accepts up to 100 pages, 10,000 tools and 8 MiB total across the
reserialized UTF-8 response envelopes. This limit applies after decoding.
It does not limit raw transport buffering.

An invalid result, a repeated cursor or source tool name, a failed request
or an exceeded limit stops discovery. A failed first discovery keeps the
source out of the aggregate. A failed explicit refresh cannot replace an
earlier snapshot with a partial one. A successful empty listing clears it.
The discovery timer stops the local wait. It never cancels a write on the
shared connection. After a timeout the client removes the failed session
locally and requests closure without waiting for a stalled writer. It cannot
recall a request already sent to the service. The caller's lifetime token
continues to apply to the transport.

These [client checks](../../tests/Korat.Cli.Tests/ToolMetadataTests.cs) use
scripted in-memory responses. The client still needs a new discovery to
observe changes. Automatic refresh on `notifications/tools/list_changed`,
a stable source revision across pages and per-call authorization remain
separate work.

## Owner review and proposed decisions for [#9](https://github.com/korat-ai/mcp-hub/issues/9)

The first [employee permission view](employee-grant-review.md) verifies the
service-wide grant and execution context, even when the app is disconnected.
The detail card also shows the [list verification status and last complete
read time](employee-grant-review.md#what-the-owner-can-confirm).
A verified owner can now [compare two saved versions](employee-grant-review.md#comparing-actions)
in the read-only pilot. The [extended view](employee-grant-review.md#reading-both-titles)
shows the routing name, both display titles on each side, the reported
hints and how the catalog treats them today. A service-wide permission
still applies. An older server supplies a single display label per version.
The [MCP annotation contract](https://modelcontextprotocol.io/specification/2025-11-25/schema#toolannotations)
limits destructive and repeat-effect hints to modifying actions. Future
controls below would add explicit decisions and effective overrides.

In the proposed decision flow the Space owner opens **Access → Permissions**, selects the exact grant and
checks the Space, caller, client, server, approved revision and upstream
execution identity. Show the original tool name beside its display title.
Keep three values distinct in English, Russian and Spanish.

| Grant detail | Meaning |
| --- | --- |
| Upstream | Both titles and each hint as reported, including unknowns. Treat text as untrusted. |
| Effective | The hints the client receives after stricter local overrides. Mark each override. |
| Call permission | The owner's explicit allow or deny decision and whether it currently applies. Pending review blocks calls. |

Never label a tool safe. Titles are display text only. Keep an unchanged
hint or tighten it in the direction below. An unknown value may move only
in that direction. Never infer a value from another hint.

| Hint | Only permitted tightening |
| --- | --- |
| `readOnlyHint` | `false` |
| `destructiveHint` | `true` |
| `idempotentHint` | `false` |
| `openWorldHint` | `true` |

Destructive and idempotent hints describe writes. No hint authorizes a
call or retry. A member [requests access](member-connection.md) with their
own account and client and sees only eligible operations. Operating the
deployment or reviewing a publication conveys no grant-management rights.

### Decision model for an approved employee app

[The evaluator](../../apps/Korat.Cloud/Mcp/Space/MemberActionPolicy.cs) in
[#334](https://github.com/korat-ai/mcp-hub/issues/334) answers one question
after the caller verifies the service grant. Does the policy for this exact
app, service and grant cover the original action the employee selected?
It runs in memory, with no endpoint, database write or change to live grants.

For example, Anna and Boris can use the same release service. Its two actions
can even share a display title. Marina allows Anna to read a guide and
Boris to publish. Changing the publishing schema leaves Anna's reading
decision intact after a continuous, complete refresh. A read already waiting
for dispatch can still stop at the HTTP worker when the list changes.
A fresh read can use the surviving approval. Changing the read
schema invalidates Anna's decision, even if the name is unchanged. Removing
the action and then returning the original schema also requires a new decision.

| Input from the trusted caller | Result |
| --- | --- |
| No current service authority | Stop. A stored action choice cannot restore service access. |
| Policy missing, inconsistent or for another scope | Stop. Do not infer a default from a missing row. |
| Explicit service-wide policy | Defer to the existing service catalog and call checks. |
| Restricted, no selections | No action is eligible. |
| Restricted, current observation and an exact allowed name and generation | Eligible under the action rule. Normal authority and transport checks still apply. |
| Restricted, evidence missing, stale, interrupted or for a different service scope | Withhold the action until a complete observation is confirmed. |

Compile one ordinal lookup per policy revision. Reject the complete policy
if a key contains invalid Unicode, there are more than 10,000 selections
or the names together exceed 8 MiB in UTF-8. The snapshot still checks
the full JSON size separately. Match the server-resolved member pin, consumer, organization,
activation version, publication, source revision and execution identity.
Use the durable [tool generation](../../apps/Korat.Cloud/Mcp/Space/MemberToolSnapshot.cs)
for one original name. A whole-list ID changes when a different tool changes.
An action title or a safety hint cannot select a permission.

The [employee entry adapter](employee-action-entry.md) resolves the
current service scope and confirms the observation against its read head,
owner review lifetime and live witnesses.
These trusted inputs cannot come from the app. Run the same evaluation for
each listed action and each direct request. At every wait boundary, recheck
the exact original name from the request and the selection against fresh
authority, policy and evidence. Changing a policy revision ends the pending
selection even if the owner restores it before send. A fresh request uses
the new revision.

On **Access → Permissions** keep upstream hints, effective hints and permission
separate. Reserve the detailed reason for the authorized owner. Show an
employee only eligible actions, with the same outward response for an absent
and a hidden action. Use the following proposed labels in the existing card.

| English | Русский | Español |
| --- | --- | --- |
| Entire service | Весь сервис | Todo el servicio |
| Selected actions | Выбранные действия | Acciones seleccionadas |
| Review required | Требуется проверка | Requiere revisión |

[Model tests](../../tests/Korat.Auth.Tests/SpaceMcp/MemberActionPolicyTests.cs)
cover synthetic definitions and independent grants. The rule alone cannot
serialize a revocation with a remote send. The [storage contract for owner
decisions](member-action-storage.md) covers the isolated transaction and its
limits. The [internal employee reader](member-action-reader.md) defines
how to check a listing and a direct request against the same admission.
[Restricted issuance](member-action-enrollment.md) binds the owner's
approval to an empty initial selection in the original grant transaction.
[#344](employee-action-entry.md) applies the reader to employee listings
and both call entry points. [#346](member-action-start.md) orders a
queued HTTP start with changes to the owner's decision in isolation.
Coordinated response delivery, recovery, owner UI and rollback remain
prerequisites for live restricted access.

## Proposed decision and execution

1. Bind each observation and decision to the **grant ID actually admitted**
   by [SessionAdmission](../../apps/Korat.Cloud/Gateways/Admission/SessionAdmission.cs).
   Verify the Space, organization where applicable, consumer, server and
   approved definition. Preserve the member activation and its authority
   checks. The [personal grant repository](../../src/Korat.Persistence/EfMetadataRepository.cs)
   excludes member grants. Never substitute another active grant for the
   same pair, even after OAuth refresh or reconnect.
2. Build on the scoped [#141 observations](member-tool-observations.md) and
   extend their verified source coverage before applying decisions. Hide and
   deny new, changed, missing or stale entries until current evidence and a
   matching decision exist. The employee entry points now apply this rule
   within the verified anonymous HTTP coverage. Restricted business delivery
   remains closed.
3. Commit decisions with the expected observation and policy versions,
   current owner authority and an audit record. Reject stale edits. Keep
   arguments, results and credentials out of audit data.
4. Filter every `tools/list` and recheck `tools/call` before forwarding,
   including direct calls by name, already open sessions, backend reopen
   and retry. Revalidate the exact route and generation after waits and
   before releasing results. Revocation must take effect without waiting
   for cache eviction. Withholding a result cannot undo upstream work.
5. Require enforcement at a trusted boundary. A local catalog filter cannot
   constrain an [opaque relay](runtime-and-operations.md). Withhold restricted
   routes on transports that cannot enforce the decision.

## Future enforcement rollout and acceptance

Deploy compatible readers and enforcement to every serving replica before
enabling a scoped pilot. Keep existing server-wide grants unchanged outside
the pilot. On rollback disable restricted routes and retain decisions until
enforcement returns. Never fall back to server-wide access for those grants.

Exercise real stdio and HTTP sources with matching names in two Spaces
and two consumers. Check both lists and upstream call counts. Reject a
changed schema, stale approval and a revoked call during refresh or retry
while an unrelated grant still works. Repeat after reconnect and OAuth
rotation. Catalog tests alone cannot establish these guarantees.
