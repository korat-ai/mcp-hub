# .NET publisher SDK

The `Korat.Publisher` library targets .NET 10 and uses the official MCP C# SDK
for JSON-RPC and the MCP session lifecycle. It has no dependency on the Hub
server, Orleans or an identity provider.

Run the package check from the repository root with Python 3.10+ and the .NET
SDK pinned in `global.json`. The first restore needs access to NuGet or a
populated cache.

```sh
python3 -IB sdks/dotnet/conformance/check.py
```

This runs the tests and packs `Korat.Publisher` 0.2.0. A [standalone
consumer](conformance/Program.cs) restores the new package and its dependencies
from a local feed into an empty cache. It rejects a changed hint, then checks
discovery and both results against the [Runbooks fixture](../conformance/runbooks-v1.json).
All messages stay in memory. To keep a package for your own local feed, run

```sh
dotnet pack sdks/dotnet/Korat.Publisher/Korat.Publisher.csproj -c Release -o artifacts/publisher-sdk
```

These commands publish nothing to a registry or Hub. The package check targets
Linux and macOS. Windows, mobile and Native AOT are unverified.

## Publish a typed handler

See [RunbooksPublisher.cs](Runbooks.Example/RunbooksPublisher.cs) for a runnable
example exercised by the test suite. `PublisherBuilder.AddHandler<TRequest,
TResult>` takes a stable MCP `Tool` definition and a typed asynchronous
delegate. The delegate receives deserialized tool arguments and a cancellation
token. `Build` freezes the catalog. A string response becomes text content. A
JSON object response becomes structured content with an equivalent JSON text
fallback.

Declare the actual input schema and match its fields to your request DTO.
The SDK rejects unrecognized DTO properties, missing required constructor
arguments, incompatible types and explicit nulls on non-nullable properties.
Perform domain validation in the handler. General JSON Schema validation is
outside this slice. Tool annotations are advisory.

## Adapt an existing MCP service

Use the definitions saved by your review process for this service revision
and execution identity. Supply them independently of the current discovery
response. In the example `approvedToolJson` is a previously approved MCP tool
object and the host has already chosen the launch profile.

```csharp
using System.Text.Json;
using Korat.Publisher;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

var reviewed = JsonSerializer.Deserialize<Tool>(approvedToolJson, McpJsonUtilities.DefaultOptions)
    ?? throw new ArgumentException("A reviewed tool is required.");

await using var upstream = await McpClient.CreateAsync(
    new StdioClientTransport(new StdioClientTransportOptions
    {
        Name = "local-runbooks",
        Command = approvedExecutablePath,
        Arguments = approvedArguments,
    }),
    cancellationToken: stoppingToken);

var publisher = await ExistingMcpPublisher.CreateReviewedAsync(
    "runbooks", upstream, [reviewed], cancellationToken: stoppingToken);
```

The adapter snapshots the selected definitions before asking the service for
its tools. It checks the case-sensitive name, both titles, description, input
and optional output schemas and each of the four optional behavior hints.
Object property order may vary. Array order matters. A missing hint differs
from `false`. Selected definitions with non-null `_meta`, `icons` or `execution`
are unsupported, even for empty values.

An invalid review, including an empty or duplicate selection, raises
`ArgumentException`. A missing, ambiguous, unsupported or changed selection
in discovery fails the whole creation with a generic `InvalidOperationException`.
The caller can cancel discovery. No other tools are published.

This compares the typed MCP objects available to the adapter. The MCP SDK can
drop unknown fields, normalize nulls and supply defaults before comparison.
The host must check any required raw fields separately. A matching definition
cannot establish behavior or grant permission. Reusing the endpoint for a new
session does not repeat discovery. Recreate it when the approval, service or
execution identity changes.

The original `CreateAsync("runbooks", upstream, ["get_runbook"])` still
selects by name only. It accepts changes under the same name. Choose the
entry point explicitly and stop if a required review fails.

The adapter also accepts an initialized Streamable HTTP MCP client when the
host provides its authenticated transport. It performs bounded discovery and
builds a fixed catalog. Absent, ambiguous and task-required tools cause setup
to fail. A reconnect or an approved upstream revision change requires a new
client and discovery. Per-user credentials and upstream process lifetimes
belong to the host. Use separate upstream clients for separate execution
identities. Keep command lines, credentials and session context in host-owned
configuration. The adapter uses the supplied client and leaves its disposal
to the host.

The adapter forwards tool arguments and successful text or structured
results, with standard MCP content blocks preserved. Raw upstream exceptions
and upstream tool errors become generic MCP tool errors. Do not assume a
successful upstream result is scrubbed. An MCP notification requests
cancellation upstream. The upstream service controls whether execution stops.

## Attach an admitted session

Create a `PublisherMessageTransport` per admitted session, run
`publisher.RunAsync(transport, stoppingToken)`, and run the input and output
pumps concurrently. Each `TryReceive` call accepts one complete UTF-8
JSON-RPC message. Read replies using a single enumerator on
`ReadOutgoingAsync`. Dispose the transport on EOF, revocation, failed
delivery or connection teardown. Treat a false `TryReceive` as session
closure. A stdio host exchanges these same messages one per line and handles
newline framing. Bound the raw frame before buffering it. A tunnel host
enforces negotiated framing, sequence, payload, identity and authorization
before handing a message to the SDK.

The publisher contract version is `1`, exposed as the MCP implementation
version. MCP protocol versions are still negotiated by the MCP SDK.
The transport boundary is application-side MCP JSON. Hub NodeGateway
registration, transport encryption, credential enrollment, tenant checks and
audit belong to the hosting publisher. This SDK opens no listener and includes
no production gateway connector.

| Bound | SDK behavior |
|---|---|
| Session message | 256 KiB in either direction, 16 queued messages per direction. Invalid frames and full queues close the transport. |
| Catalog | At most 32 published tools and 128 KiB of serialized list result. Adapter discovery stops at 8 pages or 256 total tools, 128 KiB per decoded page and 15 seconds. |
| Tool arguments and result | 128 KiB each in serialized JSON. A larger body returns a generic tool error. |
| Tool execution | Four concurrent calls across an endpoint's sessions by default. A full endpoint returns a capacity error. The default deadline is 30 seconds. A timed-out local handler retains its slot until its task exits. |
| Session close or MCP cancellation | Pending local calls receive cancellation. Handlers should observe the token. It cannot forcibly stop a callback or an upstream process. |

The limits apply at this SDK boundary. A supplied upstream transport has
already decoded a response before the adapter measures it. Select a trusted
upstream and apply host-side limits for raw bytes, sessions and process
lifetime where needed.

The endpoint serves MCP lifecycle and tool discovery/calls. Resources,
prompts, sampling, elicitation, long-running MCP tasks, dynamic catalogs
and client authentication are outside this SDK slice. The synthetic tests
cover the SDK's in-memory message boundary, including cancellation,
disconnect, overload and error handling. A live Hub connection, a stdio
process, remote HTTP, consumer OAuth and Codex remain unverified.
