# Binding an installed employee action catalog

[#340](https://github.com/korat-ai/mcp-hub/issues/340) follows the
[#339 internal reader](member-action-reader.md). See the
[agreed integration decision for #340](https://github.com/korat-ai/mcp-hub/issues/340#issuecomment-8085273188).
The employee reader can now use evidence from the catalog installed on an
admitted connection. Exercise the adapter with synthetic components before
opening live restricted enrollment. [#344](employee-action-entry.md) connects the
adapter to employee request entry points with business delivery withheld.

## From completion to installation

1. `SpaceBackendSession.ReadToolListingAsync` reads complete pages under
   one `MemberToolWatch` attempt. The existing observation capacity permit,
   bounded before/after HTTP worker stamps and single discovery retry when
   the notification stream first becomes ready remain in force.
   [Backend listing](../../apps/Korat.Cloud/Mcp/Space/SpaceBackendSession.cs)
2. `ObserveMemberToolStepAsync` commits the accepted observation with its
   snapshot, revision and generation set. Complete refreshes can preserve
   the earlier bytes when names or JSON properties reorder. Expired
   captures can force a savepoint rollback and rebuild, and a budget denial
   can retire the attempt. Compute SHA-256 over the final accepted
   `row.Snapshot` and release `MemberToolReading.SnapshotDigest` only after
   successful commit and final checks. A failed or unacknowledged completion
   supplies no confirmed evidence.
   [Observation transaction](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ToolObservations.cs)
3. `MemberToolWatch.CompleteCoreAsync` drops the snapshot object while
   retaining its digest. `CreateWitness` requires the same confirmed
   reading and matching worker stamps. `PublishTools` publishes the tool
   catalog, read identity and witness in one turn after the backend and
   grant checks. The installed witness carries the accepted digest and
   identity, with no additional copy of the definitions.
   [Watch](../../apps/Korat.Cloud/Mcp/Space/MemberToolWatch.cs),
   [witness](../../apps/Korat.Cloud/Mcp/Space/MemberToolWitness.cs),
   [publication](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.MemberTools.cs)

## Cold open and local activity

`InitializeCoreAsync` awaits the original delivery registration and checks
its `IsActive` before setting `_initialized`. `Registered` can complete
successfully after disposal of a superseded subscription. `OpenBackendAsync`
subscribes to notifications and uses `TryBindBackend` to insert the exact
backend into `_backendsBySessionId` before the handshake. Inbound responses
need that entry. `PublishTools` runs before `_backendsBySlug` receives the
backend. An installed witness becomes eligible only after both indexes
identify the live backend and the grant is published. The check cannot be
part of the first listing itself.
[Aggregator initialization and open](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.cs),
[delivery registration](../../apps/Korat.Cloud/Gateways/SessionRoutingTable.cs)

[BindMemberActionLive(MemberActionAdmission)](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.MemberActions.cs)
binds the [#339 callbacks](../../apps/Korat.Cloud/Web/Spaces/MemberActionReader.cs)
on the aggregator's own scheduler. Capture the original admission,
binding, receiver reservation, delivery registration, backend instance and
installed publication before the reader waits. Check the admitted pin,
consumer, handle, receiver ID, connection and backend session. Recheck
local activity and reference identity across waits. A replacement with
equal values or the same address cannot inherit this binding.

- `IsActive(admission)` requires the reader's actual admission to match
  the captured admission, including enrollment. It checks initialization,
  teardown, invalidation, the captured binding, receiver and active delivery,
  and the current backend. Missing observation evidence must still allow
  ordinary service-wide reads under their existing authority checks.
- `ReadLocal` checks the admission against the witness key and the captured
  publication against the current one. It uses `CurrentMemberToolWitness`
  and the digest carried by that witness. A pending read, dirty catalog,
  changed observer, missing digest or lost confirmation supplies no restricted
  evidence. It performs no remote check, reserialization or storage read.
- `ReadWorker` uses the original backend's `ReadWorkerStamp`, bound at open
  to the session, connection, activation and grant. Check the same local
  confirmation before and after the wait, even if the published object
  is still present. The reader bounds the two worker calls with one shared
  budget and propagates caller cancellation.
  [HTTP stamp check](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.ToolWorkers.cs)

## Interleaving and invalidation

The aggregator is `[Reentrant]`. Orleans executes grain turns serially
and can interleave calls across `await`. Keep local capture and inspection
synchronous on that scheduler. The existing owner witness RPC is for another
caller. The employee callbacks must never wait on the same activation.
[Orleans request scheduling](https://learn.microsoft.com/dotnet/orleans/grains/request-scheduling)

`SpaceBackendSession.OnInboundBytesAsync` marks the watch changed before
invoking `OnBackendNotification`. That callback clears the pending read and
installed witness and sets the dirty bit without awaiting a response.
`StartDirtyCatalogRefreshes` skips an opening backend and coalesces refreshes.
A notification during a refresh invalidates that attempt. An old completion
cannot publish over a replacement. `OnDeliveryAsync` rechecks the backend
identity after awaiting authority. Close, unregister and teardown can retire
the binding during any of the reader's waits.
[Notification and refresh](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.Content.cs),
[delivery and eviction](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.cs)

Notifications can still be queued or waiting on the delivery authority check.
The repeated HTTP stamps and two database snapshots in `ReadMemberActionsAsync`
check the worker, policy, observation and original capture deadlines. The
final local check covers changes already visible to this activation. A
remote change or revocation can intervene before a later send.

## Acceptance boundary

The [synthetic integration fixture](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.InstalledActions.Cold.cs)
uses isolated PostgreSQL and the production HTTP proxy worker with a
synthetic HTTP handler. The in-process probe calls `Proxy.EnqueueFrame` and
returns captured frames directly to `SpaceBackendSession.OnInboundBytesAsync`.
The probe substitutes the relay and grain callback transport. The
[cold catalog helper](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.InstalledActions.cs)
starts with the session index populated and the slug index empty. It runs
the real `RefreshCatalogAsync` through `PublishTools`, verifies that the
witness is ineligible, inserts the slug and verifies eligibility. Its
[fixture](../../tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.WitnessedDispatch.cs)
subscribes to backend notifications and supplies a synthetic delivery
registration. This models the production ordering and exercises the
installed catalog, including the notification path. The fixture does not
run `OpenBackendAsync` or a real Orleans silo and cannot establish readiness
or scheduling behavior in that environment.

Follow installation with list, direct selection and recheck. Cover reordered
definitions, changed actions, partial pages, commit failure, late replacement,
missing and expired evidence, notification during a wait, another session on
the same grant and an unaffected colleague. Check the employee projection,
upstream frames and captured diagnostics for private evidence and hidden
names. Log assertions cover the providers configured in the fixture.

These checks cover the internal reader and installed-catalog adapter.
[Restricted issuance](member-action-enrollment.md) starts with an empty
policy. [#9](https://github.com/korat-ai/mcp-hub/issues/9) still requires
live enrollment, coordinated restricted dispatch and result release, retry
and reconnect handling for restricted operations, other transports, owner
controls, upgrade and rollback evidence, and installed-client acceptance.
See the [employee entry boundary](employee-action-entry.md).
