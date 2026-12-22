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
behavior. Grants still cover the server. This change adds no permission
settings, persistent review or enforcement. Independent [publication
review](publication-review-policy.md) remains a separate decision.

Space-MCP and the local CLI both follow paginated listings. Neither projected
catalog is a complete approval record. For example, the client-facing
projection omits the upstream output schema. Collect review evidence before
the projection, at a point that can verify the whole listing and its scope.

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

## Proposed review for [#9](https://github.com/korat-ai/mcp-hub/issues/9)

The Space owner opens **Access → Permissions**, selects the exact grant and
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

## Proposed decision and execution

1. Bind each observation and decision to the **grant ID actually admitted**
   by [SessionAdmission](../../apps/Korat.Cloud/Gateways/Admission/SessionAdmission.cs).
   Verify the Space, organization where applicable, consumer, server and
   approved definition. Preserve the member activation and its authority
   checks. The [personal grant repository](../../src/Korat.Persistence/EfMetadataRepository.cs)
   excludes member grants. Never substitute another active grant for the
   same pair, even after OAuth refresh or reconnect.
2. Publish a versioned observation only after reading every page under that
   identity. Reject incomplete results, repeated cursors and duplicate names.
   Compare original names, descriptions, input and output schemas, titles
   and hints before catalog formatting. Track each tool's generation across
   changes, removal and return. Hide and deny new, changed, missing or stale
   entries until current evidence and a matching decision exist. Invalidate
   on a change notification and discard late refreshes from older versions.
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

## Rollout and acceptance

Deploy compatible readers and enforcement to every serving replica before
enabling a scoped pilot. Keep existing server-wide grants unchanged outside
the pilot. On rollback disable restricted routes and retain decisions until
enforcement returns. Never fall back to server-wide access for those grants.

Exercise real stdio and HTTP sources with matching names in two Spaces
and two consumers. Check both lists and upstream call counts. Reject a
changed schema, stale approval and a revoked call during refresh or retry
while an unrelated grant still works. Repeat after reconnect and OAuth
rotation. Catalog tests alone cannot establish these guarantees.
