# Portable publisher SDK

[Issue #17](https://github.com/korat-ai/mcp-hub/issues/17) covers publisher SDKs
and authorized application clients. The first slice is the [.NET publisher
SDK](dotnet/README.md) and a language-neutral [Runbooks fixture](conformance/runbooks-v1.json).

A publisher runs tools on behalf of a service. The SDK accepts tool requests
inside a session already admitted by its host. Application clients consume the
authorized MCP endpoint using standard MCP initialize, discovery and call
methods. Client sign-in, consent and access revocation use the Hub's existing
client flow. The publisher SDK has no client sign-in or enrollment functions.

Use the fixture's `tool`, `arguments` and `result` as independent expected
values in other SDKs. Check exact tool name, input schema and read-only hint,
then compare the returned JSON to `result`. The example returns a static
document. Its title and marker match the synthetic Runbooks smoke artifacts.

The .NET and [Swift](swift/README.md) suites exercise both publisher paths over
in-memory MCP messages. The [Kotlin Android publisher](kotlin/README.md) also
exercises both paths. TypeScript, Python, Go and Rust SDKs remain open.
A mobile application client and a long-running publisher require separate
platform and lifecycle tests.
