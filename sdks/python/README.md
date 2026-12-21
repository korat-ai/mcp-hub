# Python publisher SDK

The `korat-publisher` package targets Python 3.11+ and uses the official
[MCP Python SDK 1.30.0](https://github.com/modelcontextprotocol/python-sdk)
for session handling and MCP messages. It opens no listener. The host supplies
one admitted pair of MCP message streams for each session. Authentication,
admission, transport framing, enrollment and upstream identity belong to the
host.

## Build and test

Run from `sdks/python` with Python 3.11+ and uv:

```sh
uv sync --locked
uv run --no-sync pytest
uv build
```

Install the resulting `dist/korat_publisher-0.1.0-py3-none-any.whl` using pip
or uv in your application environment. This slice produces local
distribution artifacts. The wheel includes inline typing metadata.
Run `bash sdks/conformance/check-python.sh` from the repository root to
verify the [standalone consumer](../conformance/consume.py) against the wheel.

## Register a typed handler

```python
from mcp.types import Tool, ToolAnnotations
from pydantic import BaseModel
from korat_publisher import Publisher, PublishedTool

class Lookup(BaseModel):
    runbook_id: str

class Article(BaseModel):
    title: str

definition = Tool(
    name="get_runbook",
    description="Read the synthetic release rollback runbook.",
    inputSchema={
        "type": "object",
        "properties": {"runbook_id": {"type": "string"}},
        "required": ["runbook_id"],
        "additionalProperties": False,
    },
    annotations=ToolAnnotations(readOnlyHint=True),
)

async def read_runbook(lookup: Lookup) -> Article:
    if lookup.runbook_id != "release-rollback":
        raise ValueError("Unknown runbook")
    return Article(title="Synthetic release rollback runbook")

publisher = Publisher("runbooks", [PublishedTool.typed(definition, Lookup, read_runbook)])
```

A handler receives a validated Pydantic request model. Use async handlers
that cooperate with cancellation. String results become MCP text content.
A JSON object or Pydantic model becomes structured content with JSON text
fallback. The shared [fixture](../conformance/runbooks-v1.json) contains the
full synthetic result exercised in the tests.

## Adapt an existing MCP server

Connect an official MCP `ClientSession` using your approved transport and
initialize it in the host. Supply a reviewed copy of the expected tool
definition, as above:

```python
publisher = await Publisher.from_existing("runbooks", initialized_client, [definition])
```

Discovery must match the full reviewed definitions, including schemas,
descriptions, annotations and execution properties. Setup fails on missing,
changed or duplicate selected tools or on discovery limit violations.
Only ordinary text-output tools can be adapted. Only declared and
schema-valid argument data is forwarded. Caller metadata and progress
callbacks are excluded. Successful upstream text is returned with its
content metadata removed. The host owns the client and must recreate the
publisher after an approved revision or reconnect. Use separate upstream
clients for distinct execution identities. Successful upstream text may
contain application data.

Both paths require an object input schema with named properties and
`additionalProperties: false`. They use Draft 2020-12 JSON Schema validation
with an offline reference registry. The typed path also uses strict Pydantic
validation and supports a declared object output schema. Each top-level
input or output property must use an object schema for compatibility with
TypeScript clients. Use `{}` for an unconstrained value. Domain rules and actual
side effects must be enforced by the application. Read-only annotations
describe the expected behavior.

## Serve an admitted session

The publisher uses the official SDK's `SessionMessage` read and write
streams. The host runs `serve` after admitting the connection:

```python
await publisher.serve(read_stream, write_stream)
```

Use a fresh stream pair per session on the same asynchronous event loop.
Close the input on EOF or revocation, and cancel the serve task if the
transport fails. The SDK handles MCP initialization, discovery, ordinary
tool calls and cancellation. The MCP implementation version is the
publisher contract version `1`.

| Bound | SDK behavior |
|---|---|
| Catalog | 32 tools and 128 KiB of serialized list result. |
| Adapter discovery | 8 pages, 256 discovered tools, 128 KiB per decoded page, 15 seconds. |
| Tool arguments and result | 128 KiB each in compact UTF-8 JSON. |
| Execution | Defaults to four parallel calls across the publisher's sessions, with no wait queue. The default tool deadline is 30 seconds. Configure `max_parallel` (1–32) and `call_timeout` (positive, up to 300 seconds). |
| Cancellation | Requests receive a deadline error or protocol cancellation. Local callbacks receive cooperative cancellation, and hold capacity until they exit. |

The official MCP client's public `call_tool` API does not expose a request
ID or cancellation-notification hook. For the adapter, cancellation of the
downstream request leaves the upstream call awaited and its capacity slot
held until the local upstream request exits. The adapter also bounds this
wait using `upstream_timeout` (60 seconds by default, positive and up to 300
seconds), including send and response. Remote execution may still be
running when that deadline expires. The host owns upstream transport
lifetime. Session teardown waits for running callbacks to exit.
A callback that shields cancellation may delay teardown. Upstream errors,
handler exceptions and invalid results return generic errors. The handler
and upstream server remain responsible for enforcement of side effects.

The host must bound raw frame size, stream buffering and concurrent
sessions before messages reach this library. Decoded-body limits apply at
the SDK boundary. The in-memory suite exercises official client discovery,
calls and lifecycle with synthetic peers. Remote HTTP, actual stdio
processes, authentication, registration and the production transport
remain unverified.
