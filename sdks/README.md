# Portable publisher SDK

[Issue #17](https://github.com/korat-ai/mcp-hub/issues/17) covers publisher
libraries and authorized application clients. Choose a publisher for the
process that owns the tool.

| Publisher | Host | Local build output |
|---|---|---|
| [.NET](dotnet/README.md) | .NET 10 | NuGet package |
| [TypeScript](typescript/README.md) | Node.js 22+ with ESM | npm archive |
| [Python](python/README.md) | Python 3.11+ | wheel |
| [Go](go/README.md) | Go 1.25+ | versioned module zip |
| [Rust](rust/README.md) | Rust 1.88+ | Cargo crate |
| [Swift](swift/README.md) | iOS 16+ or macOS 13+, foreground | Swift package · [Check an iPhone app built from the ZIP](conformance/ios/README.md) |
| [Kotlin](kotlin/README.md) | Android API 26+, foreground | Android library |

If your Hub operator offers [publisher SDK downloads](../docs/sdk-downloads.md),
use node setup to select a staged version, then verify the package before
adding it to your app. The table lists build targets. Availability and tested
platforms depend on the release.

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

For Node, Python, Go and Rust, a direct handler returning a JSON object supplies both
structured content and equivalent JSON text. The existing-service adapter
selects reviewed ordinary text tools and relays just the text. It does not add
structured content. Reject unreviewed changes when establishing a session.
The language guides document validation, cancellation and size limits. A
client timeout cannot establish that a remote operation stopped.

In [.NET](dotnet/README.md#adapt-an-existing-mcp-service), pass the saved
tool definitions to `ExistingMcpPublisher.CreateReviewedAsync`. This compares
them at setup and preserves successful text and structured results. The
original `CreateAsync` selects by name alone.

## Check the archives

From a clean checkout, choose the command for your toolchain. The Python
publisher check uses uv 0.11.2. The Go and Rust checks use Python 3.12+
on Linux or macOS, with a C compiler for the Go race detector.

```sh
python3 -IB sdks/dotnet/conformance/check.py
bash sdks/conformance/check-typescript.sh
bash sdks/conformance/check-python.sh
python3 sdks/conformance/check-native.py
```

The first install needs access to public dependencies or a populated cache.
Each command tests both paths in memory and builds an archive. It then
installs the archive and its resolved dependencies offline in a temporary
directory outside the checkout. The [.NET consumer](dotnet/conformance/Program.cs)
checks a changed hint and the complete successful result using the local
NuGet package. The [TypeScript](conformance/consume.mts) and
[Python](conformance/consume.py) consumers use the public API to register a
handler, compare discovery, check a missing document and read the fixture.

The [Go](conformance/native/consume.go) and [Rust](conformance/native/consume.rs)
examples each act as both publisher and client. The check builds them from
the local module zip and packaged crate. The processes exchange JSON-RPC
messages directly over an anonymous local socket pair. Each client calls
each publisher using MCP 2025-11-25. All four combinations must match the
same expected tool description, distinct errors for invalid input and a
missing document, and the complete synthetic document. To check one
language alone, pass `go` or `rust` after
the script name. Use `--output <new-directory>` to keep the local archives
and observed responses.

The adapters compare the fields the official clients decode. A field lost in
decoding cannot be reviewed here. The host must bind an approved service
revision to a specific execution identity and reject unsupported extensions
before using the adapter.

These are local builds. The checks do not publish packages, register a
device, exercise a live Hub or demonstrate an application client's sign-in.
Device lifecycle, host integration, authorized application clients and signed
release downloads require separate checks. The [Rust stdio publisher](../runtimes/rust-publisher/README.md)
is a separate executable with its own platform and deployment requirements.
