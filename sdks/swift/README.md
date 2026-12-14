# Swift foreground publisher

This package provides a typed tool handler and an explicit text-tool adapter on
top of the [official Swift MCP SDK](https://github.com/modelcontextprotocol/swift-sdk/tree/0.12.1).
It targets macOS 13 and iOS 16 or later. The package uses Swift tools 6.1.
The embedding app supplies one authenticated, already admitted transport per
session. This library does not enroll a device, obtain user consent, establish
the Hub stream, or keep an iOS process running in the background.

## Register an app operation

Add the local Swift package to the app target and add the MCP product from
the same swift-sdk dependency if the app imports MCP. Retain the returned
session for the lifetime of the transport. This example uses synthetic data.

```swift
import KoratPublisher
import MCP

struct Lookup: Decodable, Sendable { let runbook_id: String }
struct Article: Encodable, Sendable { let title: String }

func attach(to channel: any Transport) async throws -> PublisherSession {
    let definition = Tool(
        name: "get_runbook", description: "Read the synthetic rollback title",
        inputSchema: [
            "type": "object", "properties": ["runbook_id": ["type": "string"]],
            "required": ["runbook_id"], "additionalProperties": false
        ], annotations: .init(readOnlyHint: true))
    let action = try PublishedTool(definition: definition) { (input: Lookup) in
        guard input.runbook_id == "release-rollback" else { throw PublisherError.invalidInput }
        return Article(title: "Synthetic release rollback runbook")
    }
    let session = try PublisherSession(name: "runbooks", tools: [action])
    try await session.start(admittedTransport: channel)
    return session
}
```

For an existing MCP service, obtain an authenticated MCP `Client` from the host
and call `try await PublishedTool.select(["get_runbook"], from: upstream)`.
Pass those tools into a fresh session. Only explicitly selected tools with
text results and no declared output schema are supported in this adapter.
Rebuild the session on any reviewed definition or upstream identity change.
The host owns the upstream client. Do not share one authorized connection
between distinct people or customers.

## Lifetime and limits

Call `await session.stop()` on revocation, app backgrounding or loss of
the approved channel. Transport termination also cancels the session. A
closed session cannot restart. Cancellation is cooperative. An in-flight
external action may have already executed. Never replay it on disconnect.

The catalog is fixed at startup, with at most 64 tools and 32 pages of
upstream discovery. The default is four active handlers per session and no
waiting queue. Catalog, normalized arguments and serialized results are
bounded to 1 MiB each. The host must bound wire frames before decoding, apply
deadlines, validate the schema and enforce authorization at the actual service.
Both paths require an object with explicit properties. They check required and
unexpected top-level keys before invoking any handler. Dynamic keys are
unsupported. These checks do not provide complete JSON
Schema validation. The annotation alone cannot enforce read-only behavior.

## Reproduce from the repository root

```sh
cd sdks/swift
swift package resolve
swift test --disable-automatic-resolution
swift build --disable-automatic-resolution --triple arm64-apple-ios16.0 \
  --sdk "$(xcrun --sdk iphoneos --show-sdk-path)"
```

Tests use the same [read-only fixture](../conformance/runbooks-v1.json) as
the .NET package. Both a typed handler and an adapted upstream are exercised
through real Swift MCP client/server initialization, tool discovery and a call
over in-memory transports. Tests run on macOS arm64. An arm64 iOS library build
does not prove device, background, network, enrollment or live Hub compatibility.
