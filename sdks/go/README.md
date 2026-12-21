# Go publisher SDK

`github.com/korat-ai/mcp-hub/sdks/go` is a Go 1.25+ library using the [official
MCP Go SDK v1.6.1](https://github.com/modelcontextprotocol/go-sdk/tree/v1.6.1).
This pin supports the 2025-11-25 MCP generation, preserves the fixture's
annotation fields and uses a single MCP request per `CallTool` invocation.
The current slice builds and tests a local Go module. Applications with other
Go SDK dependencies should confirm their resolved module version, since newer
versions can change decoded representations and protocol behavior.

## Register a typed handler

```go
import (
    "context"
    "encoding/json"
    "errors"

    publisher "github.com/korat-ai/mcp-hub/sdks/go"
    "github.com/modelcontextprotocol/go-sdk/mcp"
)

type Lookup struct {
    RunbookID string `json:"runbook_id"`
}

var definition = &mcp.Tool{
    Name: "get_runbook",
    Description: "Read the synthetic release rollback runbook.",
    InputSchema: map[string]any{
        "type": "object",
        "properties": map[string]any{
            "runbook_id": map[string]any{"type": "string"},
        },
        "required": []string{"runbook_id"},
        "additionalProperties": false,
    },
    Annotations: &mcp.ToolAnnotations{ReadOnlyHint: true},
}

func parseLookup(raw json.RawMessage) (Lookup, error) {
    var lookup Lookup
    if err := json.Unmarshal(raw, &lookup); err != nil || lookup.RunbookID != "release-rollback" {
        return Lookup{}, errors.New("invalid lookup")
    }
    return lookup, nil
}

func newPublisher() (*publisher.Publisher, error) {
    tool, err := publisher.TypedTool(definition, parseLookup,
        func(ctx context.Context, lookup Lookup) (map[string]string, error) {
            if err := ctx.Err(); err != nil { return nil, err }
            return map[string]string{"title": "Synthetic release rollback runbook"}, nil
        })
    if err != nil { return nil, err }
    return publisher.NewPublisher("runbooks", []publisher.Tool{tool}, nil)
}
```

`TypedTool` snapshots the decoded MCP definition. A closed object schema with
named properties and declared required keys is mandatory. The library rejects
missing, undeclared and duplicate object keys on input. JSON numbers in reviewed
schemas and structured results must preserve their decimal value through the
SDK's `float64` representation and be within ±(2^53−1). Use strings for larger
integers or decimal values that require greater precision. The explicit parser
validates the input values, nested fields, JSON Schema constraints and domain
rules and produces the typed argument on every call. The same parser contract
applies to the adapter. Handlers return text or a value marshaling to a JSON
object. Objects are returned as structured content and equivalent JSON text.
Tool annotations describe intent. Enforce allowed side effects at the service.

## Adapt reviewed tools from an existing service

The host supplies an initialized official MCP `ClientSession` for an approved
service and a complete reviewed definition of each ordinary text tool.

```go
func fromUpstream(ctx context.Context, upstream *mcp.ClientSession) (*publisher.Publisher, error) {
    tools, err := publisher.SelectTextTools(ctx, upstream, []publisher.ReviewedTool{{
        Definition: definition,
        ParseArguments: func(raw json.RawMessage) (json.RawMessage, error) {
            lookup, err := parseLookup(raw)
            if err != nil { return nil, err }
            return json.Marshal(lookup)
        },
    }})
    if err != nil { return nil, err }
    return publisher.NewPublisher("runbooks", tools, nil)
}
```

Discovery compares the full serialized representation of each selected decoded
SDK descriptor with its reviewed counterpart. Missing, altered or duplicate
tools, selected metadata, icons and output schemas fail setup. The Go SDK's typed
API discards unknown wire fields and normalizes some optional values. Admission
and upstream transport validation must enforce any wire-level extension and
raw-size requirements. Supply an approved upstream using ordinary MCP tools.
Recreate the selection and publisher on upstream revision or reconnection. The
host owns the connected client and uses distinct clients/publishers for distinct
execution identities.

Only the parser-approved JSON argument object is forwarded. Result errors,
structured output, nontext content, task-related result/block metadata and
empty text results produce generic tool errors. Successful ordinary text
blocks are copied with metadata/annotations removed. A successful text value
can contain arbitrary application data. The decoded SDK interface does not
expose unknown wire fields, task execution descriptors or partial-response
extensions. Those extensions and task execution are outside this contract.

## Serve an admitted session

```go
func serve(ctx context.Context, transport mcp.Transport) error {
    endpoint, err := newPublisher()
    if err != nil { return err }
    return endpoint.Serve(ctx, transport)
}
```

Use a fresh persistent transport implementing the official public `Transport`
and `Connection` interfaces for each admitted session. `Serve` blocks until
session closure or admission cancellation. For multiple sessions share the same
publisher and run `Serve` separately. The connection must signal peer closure
and honor cancellation and close. The SDK observes connection failures to
cancel in-flight handlers. Transports that require private SDK session-state
callbacks are outside this public transport contract. Authentication,
authorization, raw frame size, buffering and session limits belong to the host.

| Bound | SDK behavior |
|---|---|
| Contract | MCP implementation version `1`; official MCP protocol negotiation. |
| Catalog | 1–32 unique tools and a 128 KiB serialized list response. |
| Adapter discovery | Eight pages, 256 discovered tools, 128 KiB per decoded page, 15 seconds of local waiting. SDK cancellation notification may finish later. |
| Arguments and result | 128 KiB per argument object and complete serialized JSON result, including both representations of structured output. |
| Execution | Four concurrent calls across publisher sessions, no wait queue, 30-second deadline. `Options.MaxConcurrentCalls` (1–128) and `Options.Deadline` (1 ms–5 min) override defaults. Zero selects the default. |

Requests observe deadline, downstream cancellation, admission revocation and
connection loss. The local handler receives cooperative context cancellation,
retaining capacity until its goroutine exits even if it ignores cancellation.
Parsers should be fast and bounded. The adapter cancels its official client
request. A local upstream request may finish before remote execution stops, and
sending a cancellation notification may take additional time. Capacity remains
occupied until the local upstream request exits. The service owns cancellation
compliance. A cancelled call is never replayed by the publisher. The host must
bound raw data and concurrent sessions before they reach the library.

## Reproduce

From the repository root:

```sh
cd sdks/go
go mod download
go vet ./...
go test ./...
go test -race ./...
```

The tests use official in-memory MCP transports and the shared [Runbooks
fixture](https://github.com/korat-ai/mcp-hub/blob/588313f68d2c8e1c83a8b12269dd8dbcdc922d6c/sdks/conformance/runbooks-v1.json)
for both registration paths. Tests
exercise exact discovery and tool results, catalog bounds, invalid input,
metadata projection, result/call limits, deadline, client cancellation,
admission cancellation and peer disconnect. They cover no live Hub, external
service, client sign-in, device enrollment or production transport.
