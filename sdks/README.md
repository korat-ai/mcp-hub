# Portable publisher SDK

[Issue #17](https://github.com/korat-ai/mcp-hub/issues/17) covers publisher
libraries and authorized application clients. Choose a publisher for the
process that owns the tool.

| Publisher | Host | Local build output |
|---|---|---|
| [.NET](dotnet/README.md) | .NET 10 | NuGet package |
| [TypeScript](typescript/README.md) | Node.js 22+ with ESM | npm archive |
| [Python](python/README.md) | Python 3.11+ | wheel |
| [Swift](swift/README.md) | iOS 16+ or macOS 13+, foreground | Swift package |
| [Kotlin](kotlin/README.md) | Android API 26+, foreground | Android library |

A publisher runs tools on behalf of a service. The SDK accepts tool requests
inside a session already admitted by its host. Application clients consume the
authorized MCP endpoint using standard MCP initialize, discovery and call
methods. Client sign-in, consent and access revocation use the Hub's existing
client flow. The publisher SDK has no client sign-in or enrollment functions.

## Publisher contract v1

The implementation version `1` describes this contract. The official MCP SDK
negotiates the protocol version independently. Choose one execution identity
per publisher. Supply either a handler with validated input or an initialized
client for an existing service. Keep credentials, authorization, raw message
limits and session admission with the host. Replace the publisher when the
identity, service revision or approved catalog changes.

Use the [Runbooks fixture](conformance/runbooks-v1.json) for both paths. The
publisher advertises `get_runbook`. The [employee-facing
name](../docs/architecture/member-connection.md) includes a service prefix
added outside these libraries. Compare the full tool definition and exact
result, including the marker and document. A read-only hint describes intent.
The service is responsible for what it actually does.

For Node and Python, a direct handler returning a JSON object supplies both
structured content and equivalent JSON text. The existing-service adapter
selects reviewed ordinary text tools and relays just the text. It does not add
structured content. Reject unreviewed changes when establishing a session.
The language guides document validation, cancellation and size limits. A
client timeout cannot establish that a remote operation stopped.

## Check the archives

From a clean checkout, run either command with the toolchain from the
corresponding guide. The Python check uses uv 0.11.2.

```sh
bash sdks/conformance/check-typescript.sh
bash sdks/conformance/check-python.sh
```

The first install needs access to public dependencies or a populated cache.
Each command tests both paths in memory and builds an archive. It then
installs the archive and locked dependencies offline in a temporary directory,
outside the checkout. The [TypeScript](conformance/consume.mts) and
[Python](conformance/consume.py) consumers use the public API to register a
handler, compare discovery, check a missing document and read the fixture.

These are local builds. The checks do not publish packages, register a
device, exercise a live Hub or demonstrate an application client's sign-in.
Mobile lifecycle tests, signed downloads, Go and Rust SDKs remain open.
