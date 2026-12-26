# Employee action choices at the MCP entry points

[Decision for #344](https://github.com/korat-ai/mcp-hub/issues/344#issuecomment-8087490006).
This step connects the [employee reader](member-action-reader.md) to the
existing employee request handlers. Restricted enrollment stays internal
under [#342](member-action-enrollment.md). There is no new operator setting
or client parameter. Business delivery remains disabled even for a
confirmed restricted selection.

## Admission and private discovery

The [HTTP dispatcher](../../apps/Korat.Cloud/Web/Mcp/Space/SpaceMcpDispatcher.cs)
checks the current member and session binding before dispatch. In the
aggregator, [MemberServicePolicy](../../apps/Korat.Cloud/Mcp/Space/MemberServicePolicy.Actions.cs)
opens a scoped reader using the server's admitted pin and consumer,
receiver reservation, synthetic connection and actual backend session.
The reader resolves enrollment from the exact activation, approved request
version and linked grant in the same database snapshot as the binding and
policy. Both local enrollment views are captured before the read and the
stored approval selects the applicable one. An ordinary route requires
compatible enrollment and an explicit current service-wide policy. A
restricted policy on a compatible approval still requires restricted
selection. A missing reader, approval or policy withholds access.

The handshake and complete upstream `tools/list` remain private. Cold
open installs the complete source catalog and any confirmed observation
witness before registering the backend by slug. The [installed adapter](installed-action-catalog.md)
checks eligibility only after the backend is present in both indexes.
The observer retains every definition, including actions hidden from the
employee. Personal sessions continue to use their existing catalog and
approval path.

## What the employee receives

`DispatchAsync` handles the employee `tools/list` through
[DispatchMemberAsync](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.Member.cs).
Each request reads the current policy. A pending discovery or replaced
publication cannot provide a restricted projection. An already dirty
listing may finish during the request on the original backend.
[AggregateCatalog](../../apps/Korat.Cloud/Mcp/Space/AggregateCatalog.cs)
checks the selected full definitions against the installed definitions
and resolves their original names ordinally through the same server's
namespaced tool routes. It clones the existing public nodes into a private
response, preserving the supported metadata and leaving the source catalog
intact. The result carries only the eligible `tools` array. Hidden names,
metadata, totals, cursors and private evidence stay out of the projection.
An unavailable list yields JSON-RPC `-32000` (`Server unavailable.`).
A verified empty restricted choice yields a successful empty array.

Both `DispatchAsync` and `DispatchToolCallAsync` converge at
[HandleToolCallAsync](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.cs).
Before the first service authority wait, capture the existing route's
opaque definition version and local registration, delivery, backend and
publication. Then resolve the name and select it again through the reader.
A preceding list grants no call permission. The internal ticket pins the
admission, original name and policy revision. A restricted ticket also
pins the selected generation, execution and witness.

| Outcome within an authorized employee session | JSON-RPC response |
| --- | --- |
| Unknown or hidden name, or failed action selection | `-32601` `unknown tool` |
| Restricted selection confirmed | `-32000` `Server unavailable.` |
| Ordinary selection confirmed | Continue existing service authorization and call flow |
| Service authority check denies the request before selection | `-32000` `Server unavailable.` |

Both call handlers preserve the caller's request ID. An unresolved action
supplies neither server nor tool attribution. Attribution comes after
selection. The observed-call path hashes the permitted original name for
telemetry. The ticket, denial reason and witness never appear in the
public envelope or upstream request. The HTTP dispatcher also retains its
existing session and authority checks, including HTTP 404 for a rejected
member binding. Missing names yield JSON-RPC `-32602` (`missing tool name`)
when the request reaches that validation.

A confirmed restricted call ends before `HandleToolRouteAsync`. The
ordinary and witnessed forwarding branches and automatic retry are
therefore unreachable for this selection. The boundary permits zero
business offers in either branch, including for a permitted action.

## Ordinary connection and continuity

The [idle reader](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionReopen.cs)
verifies the durable registration and receiver, binding, compatible
approval, service-wide policy and revision. It may permit a cached listing
or an attempt to reopen without a live backend. The reopened session must
acquire its own ticket. A confirmed non-delivery can likewise permit one
ordinary unwitnessed retry. The original scope, name, revision and
definition must survive. If an ordinary reopen installs a witness, the
first call must carry that session's evidence through the worker handoff
and the result checks. This also applies when another request finishes the
open during the initial service check. The idle caller still needs its own
reopen decision. No plain offer is allowed in its place. A previously
witnessed operation cannot move to a replacement session. A timeout or
uncertain delivery cannot authorize a retry.

The [request capture and recheck](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.ActionRequests.cs)
run on the aggregator's own scheduler. Orleans runs the turns of a
reentrant grain serially and interleaves requests at incomplete awaits.
Recheck captured reference identity and current definition after waits.
A restricted selection also requires the same installed publication.
Ordinary selections can retain an unchanged definition through a refresh.
A policy change followed by restoration creates a different revision.
[Orleans request scheduling](https://learn.microsoft.com/en-us/dotnet/orleans/grains/request-scheduling)

The [backend handoff](../../apps/Korat.Cloud/Mcp/Space/SpaceBackendSession.cs)
waits for the member's preceding frame, reads service authority and requires
an action recheck for the exact original name in the outgoing request.
Then it checks local identity and continuity synchronously before assigning
a frame sequence and offering the frame. After a reply, the aggregator
rechecks service authority, the sent action ticket and the definition
before releasing the result. Existing worker evidence checks still apply.

## Boundaries across hosts and release

The policy and enrollment are durable. Readers use fresh PostgreSQL
snapshots, with the restricted reader also checking the live worker and
local installed witness. The pending ticket and publication identity are
local to one activation. There is an interval between the last read and
an offer or a returned result. A decision can commit on another host in
that interval. A remote worker may change before its notification reaches
the aggregator. The HTTP response admission checks member authority before
writing buffered bytes. It currently carries no action ticket. These reads
and writes do not serialize a decision change with business dispatch or
response delivery across hosts. Withholding a result cannot recall work
already sent.

Keep live restricted enrollment and policy editing closed during an
upgrade with mixed serving versions. Older readers can interpret an
ordinary service grant without its action policy. Before rollback, stop
issuance and affected routes on every host, withdraw and drain affected
access and sessions, and verify isolation. Retain the decisions, enrollment,
receipts and audit. Never widen a restricted grant during rollback. See
[enrollment upgrade and rollback](member-action-enrollment.md#upgrade-and-rollback).

The isolated [public projection and direct call tests](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeCatalog.Public.cs),
[lifecycle checks](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeCatalog.Lifecycle.cs),
[idle read checks](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeCatalog.Reopen.cs)
and [ordinary and personal call fixtures](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.ActionPolicy.cs)
exercise synthetic definitions, PostgreSQL policy state, overlapping employees
and organizations, cold and idle state, changed and withdrawn authority,
reconnect and wait boundaries. Inspect the serialized envelopes and
captured diagnostics separately from ordinary and witnessed business offers.
Require the scenarios in CI. The fixtures substitute parts of the transport
and scheduling and establish no installed-client acceptance or live fleet
ordering.

[Worker admission](member-action-start.md) orders a restricted HTTP
attempt with owner changes in isolated tests. The employee entry stays
closed to restricted offers. [#9](https://github.com/korat-ai/mcp-hub/issues/9)
retains recovery, activation and coordinated result release through the
HTTP response boundary, other transport coverage, stricter hint classifications, the
owner editor in English, Russian and Spanish, upgrade and rollback rehearsal
and acceptance with installed clients.
