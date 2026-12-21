# Rust publisher SDK

`korat-publisher` is a library crate for Rust 1.88 or later. It uses the
[official MCP Rust SDK](https://github.com/modelcontextprotocol/rust-sdk)
(`rmcp` 3.16.0) for protocol handling. This version builds a local package.

## Register a typed handler

Install the library crate in the application from an unpacked package or
workspace path. Use the matching `rmcp` version for the host transport.

```toml
[dependencies]
korat-publisher = { path = "../korat-publisher-0.1.0" }
rmcp = { version = "=3.16.0", default-features = false, features = ["client", "server", "transport-async-rw", "base64"] }
serde = { version = "1.0", features = ["derive"] }
serde_json = "1.0"
tokio = { version = "1", features = ["macros", "rt", "io-util"] }
```

```rust
use korat_publisher::{CancellationToken, PublishedTool, Publisher, PublisherError};
use rmcp::{model::{CallToolRequestParams, Tool}, ServiceExt};
use serde::Deserialize;
use serde_json::json;

#[derive(Deserialize)]
struct Lookup { runbook_id: String }

#[tokio::main(flavor = "current_thread")]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let definition: Tool = serde_json::from_value(json!({
        "name": "get_runbook",
        "description": "Read the synthetic release rollback runbook.",
        "inputSchema": {
            "type": "object",
            "properties": { "runbook_id": { "type": "string" } },
            "required": ["runbook_id"],
            "additionalProperties": false
        },
        "annotations": { "readOnlyHint": true }
    }))?;

    let tool = PublishedTool::typed(definition, |lookup: Lookup, ct: CancellationToken| async move {
        if ct.is_cancelled() || lookup.runbook_id != "release-rollback" {
            return Err(PublisherError::ToolFailed);
        }
        Ok(json!({ "title": "Synthetic release rollback runbook" }))
    })?;
    let publisher = Publisher::new("runbooks", vec![tool])?;
    let (server_io, client_io) = tokio::io::duplex(64 * 1024);
    let admission = CancellationToken::new();
    let server = tokio::spawn(async move { publisher.serve(server_io, admission).await });
    let client = ().serve(client_io).await?;
    let tools = client.list_tools(None).await?;
    assert_eq!(tools.tools[0].name, "get_runbook");
    let result = client.peer().call_tool(
        CallToolRequestParams::new("get_runbook").with_arguments(
            json!({ "runbook_id": "release-rollback" }).as_object().unwrap().clone()
        )
    ).await?;
    assert_eq!(result.structured_content, Some(json!({ "title": "Synthetic release rollback runbook" })));
    client.cancel().await?;
    server.await??;
    Ok(())
}
```

The typed path requires a closed top-level object input schema with explicitly
named property schemas. It validates each input against Draft 2020-12 JSON
Schema using an offline registry, rejects undeclared top-level properties,
and then strictly deserializes the admitted JSON into the application's Rust
input type. Use strings for numeric identifiers outside the interoperable exact
JSON integer range (−9,007,199,254,740,991 to 9,007,199,254,740,991) so clients
in other languages preserve their values. Each top-level property schema is an object. Apply domain checks
in the handler. Serializable string outputs become MCP text. Serializable
object outputs become structured content and equivalent JSON text. An optional
declared object output schema is validated before publication. The example
uses a shortened article. The tests use the complete
[Runbooks fixture](https://github.com/korat-ai/mcp-hub/blob/588313f68d2c8e1c83a8b12269dd8dbcdc922d6c/sdks/conformance/runbooks-v1.json).
Read-only hints describe intended behavior. The service enforces actual effects.

## Adapt reviewed tools from an existing MCP service

The host supplies an initialized official `rmcp` client and the locally
reviewed tool definitions. For example, with the `definition` above and a
host-owned `RunningService<RoleClient, _>` named `upstream`:

```rust
let publisher = Publisher::from_existing("runbooks", upstream.peer(), vec![definition]).await?;
```

The adapter performs fresh paginated discovery and compares every tool field
retained by `rmcp` against the reviewed snapshot. It rejects missing,
duplicate or changed definitions and selected tools with metadata, icons or an
output schema. It publishes only the selected tools. The `rmcp` decoder drops
unrecognized fields before this API receives a tool definition or a response;
review wire-level extensions in the host if those are part of its acceptance
policy. Replace the publisher after reviewing a changed catalog or execution
identity, and use independent upstream clients for distinct execution
identities. If the host drops a discovery wait, the current page remains
bounded by the same 15-second deadline and its SDK cancellation mechanism.
No subsequent pages are requested.

The adapter forwards only schema-validated argument data through a single
ordinary call. The SDK handles its own protocol metadata and progress tokens.
Caller metadata is excluded. Successful upstream text is copied without
annotations. Non-text blocks, empty text results, errors, structured output,
result or block metadata, task replies and partial replies fail generically.
The adapter performs no follow-up rounds, retries or task polling. The host
owns and closes the upstream client. Text can contain service data.

## Lifecycle and limits

The application owns authentication, admission, raw transport framing and
byte limits, upstream identity and process lifecycle. `serve()` accepts one
fresh admitted official MCP transport and a cancellation token. The host must
cancel the admission token immediately on observed connection loss, access
revocation or shutdown. EOF alone may leave callbacks running during the
`rmcp` response drain for up to five seconds. Cloned
publishers share a fixed catalog and execution limit. The official MCP SDK
negotiates the protocol version. The implementation version is `1`.

| Bound | SDK behavior |
| --- | --- |
| Catalog | 32 tools and 128 KiB of serialized list response. |
| Adapter discovery | Eight pages, 256 tools, 128 KiB per decoded page and a 15-second overall deadline. |
| Arguments and result | 128 KiB each in UTF-8 JSON, including the complete result. |
| Execution | Four active calls across sessions, no wait queue and a 30-second deadline. Configure `Options { max_parallel, call_timeout }` via `with_options` or `from_existing_with_options`. Valid limits are 1–32 calls and a positive timeout up to 300 seconds. |

Cancellation reaches local handlers via `CancellationToken`, including host
revocation, peer cancellation or disconnect. Local handlers that ignore
cancellation retain their execution slot until their future exits. If a host
handler starts detached work, the host owns its lifecycle. Blocking work on a
Tokio worker may delay cancellation and deadline responses. Results received
after the absolute deadline are rejected. An adapter uses the official client's
cancellation-on-drop behavior, which sends a best-effort MCP cancellation and
may finish the local wait while remote work continues. The upstream service
owns its cancellation compliance and operation semantics. Never replay a
cancelled call automatically.

## Reproduce

From the repository root with a Rust toolchain and access to public
crates or a populated cache:

```sh
cd sdks/rust
cargo fmt --check
cargo test --locked
cargo clippy --locked --all-targets -- -D warnings
cargo package --locked
```

The local package is `target/package/korat-publisher-0.1.0.crate`. Its Rust
sources, lockfile, README and Apache-2.0 license are included. The repository
tests exercise the complete fixture, discovery, validation, lifecycle and
limits using official in-memory MCP peers, including both MCP initialization
and discovery lifecycles. Raw wire framing, remote execution, sign-in,
registration, deployed endpoints and Codex require independent verification.
