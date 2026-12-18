package publisher

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"reflect"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

type fixture struct {
	Tool      json.RawMessage `json:"tool"`
	Arguments json.RawMessage `json:"arguments"`
	Result    json.RawMessage `json:"result"`
}

type lookup struct {
	RunbookID string `json:"runbook_id"`
}

func readFixture(t *testing.T) (fixture, *mcp.Tool) {
	t.Helper()
	data, err := os.ReadFile("../conformance/runbooks-v1.json")
	if err != nil {
		t.Fatal(err)
	}
	var sample fixture
	if err := json.Unmarshal(data, &sample); err != nil {
		t.Fatal(err)
	}
	var definition mcp.Tool
	if err := json.Unmarshal(sample.Tool, &definition); err != nil {
		t.Fatal(err)
	}
	return sample, &definition
}

func parseLookup(raw json.RawMessage) (lookup, error) {
	var input lookup
	if err := json.Unmarshal(raw, &input); err != nil || input.RunbookID != "release-rollback" {
		return lookup{}, errors.New("synthetic parser detail")
	}
	return input, nil
}

func parseForward(raw json.RawMessage) (json.RawMessage, error) {
	input, err := parseLookup(raw)
	if err != nil {
		return nil, err
	}
	return json.Marshal(input)
}

func requireJSON(t *testing.T, actual any, expected json.RawMessage) {
	t.Helper()
	data, err := json.Marshal(actual)
	if err != nil {
		t.Fatal(err)
	}
	var got, want any
	if json.Unmarshal(data, &got) != nil || json.Unmarshal(expected, &want) != nil || !reflect.DeepEqual(got, want) {
		t.Fatalf("JSON = %s, want %s", data, expected)
	}
}

func startPublisher(t *testing.T, publisher *Publisher) (*mcp.ClientSession, context.CancelFunc, <-chan error) {
	t.Helper()
	ctx, cancel := context.WithCancel(t.Context())
	serverTransport, clientTransport := mcp.NewInMemoryTransports()
	done := make(chan error, 1)
	go func() { done <- publisher.Serve(ctx, serverTransport) }()
	client := mcp.NewClient(&mcp.Implementation{Name: "test", Version: "1"}, nil)
	connected, err := client.Connect(ctx, clientTransport, nil)
	if err != nil {
		cancel()
		t.Fatal(err)
	}
	t.Cleanup(func() {
		cancel()
		_ = connected.Close()
	})
	return connected, cancel, done
}

func connectUpstream(t *testing.T, server *mcp.Server) *mcp.ClientSession {
	t.Helper()
	serverTransport, clientTransport := mcp.NewInMemoryTransports()
	session, err := server.Connect(t.Context(), serverTransport, nil)
	if err != nil {
		t.Fatal(err)
	}
	client := mcp.NewClient(&mcp.Implementation{Name: "upstream-test", Version: "1"}, nil)
	connected, err := client.Connect(t.Context(), clientTransport, nil)
	if err != nil {
		_ = session.Close()
		t.Fatal(err)
	}
	t.Cleanup(func() {
		_ = connected.Close()
		_ = session.Close()
	})
	return connected
}

func checkDiscovery(t *testing.T, client *mcp.ClientSession, sample fixture) {
	t.Helper()
	if info := client.InitializeResult().ServerInfo; info.Version != ContractVersion || info.Name != "runbooks" {
		t.Fatalf("server info = %#v", info)
	}
	page, err := client.ListTools(t.Context(), nil)
	if err != nil {
		t.Fatal(err)
	}
	if len(page.Tools) != 1 || page.NextCursor != "" {
		t.Fatalf("expected a single tool, got %+v", page)
	}
	// Compare the wire fixture independently, not a second SDK-decoded Tool.
	requireJSON(t, page.Tools[0], sample.Tool)
}

func readRunbook(t *testing.T, client *mcp.ClientSession, args any) *mcp.CallToolResult {
	t.Helper()
	result, err := client.CallTool(t.Context(), &mcp.CallToolParams{Name: "get_runbook", Arguments: args})
	if err != nil {
		t.Fatal(err)
	}
	return result
}

func requireFailure(t *testing.T, result *mcp.CallToolResult) {
	t.Helper()
	if !result.IsError || len(result.Content) != 1 || result.StructuredContent != nil || result.Meta != nil {
		t.Fatalf("expected only a generic tool error, got %+v", result)
	}
	block, ok := result.Content[0].(*mcp.TextContent)
	if !ok || block.Meta != nil || block.Annotations != nil || strings.Contains(block.Text, "synthetic") {
		t.Fatalf("error reveals backend details: %+v", result.Content[0])
	}
}

func TestTypedFixture(t *testing.T) {
	sample, definition := readFixture(t)
	var calls atomic.Int32
	tool, err := TypedTool(definition, parseLookup, func(_ context.Context, _ lookup) (json.RawMessage, error) {
		calls.Add(1)
		return sample.Result, nil
	})
	if err != nil {
		t.Fatal(err)
	}
	publisher, err := NewPublisher("runbooks", []Tool{tool}, nil)
	if err != nil {
		t.Fatal(err)
	}
	definition.Description = "changed"
	definition.Annotations.ReadOnlyHint = false
	definition.InputSchema.(map[string]any)["additionalProperties"] = true
	client, _, _ := startPublisher(t, publisher)
	checkDiscovery(t, client, sample)
	for _, args := range []any{
		map[string]any{}, map[string]any{"runbook_id": 42}, map[string]any{"runbook_id": "unknown"},
		map[string]any{"runbook_id": "release-rollback", "extra": true},
		map[string]any{"runbook_id": strings.Repeat("a", maxBodyBytes)},
		json.RawMessage(`{"runbook_id":"release-rollback","runbook_id":"release-rollback"}`),
	} {
		requireFailure(t, readRunbook(t, client, args))
	}
	if calls.Load() != 0 {
		t.Fatal("invalid call reached handler")
	}
	result := readRunbook(t, client, sample.Arguments)
	if result.IsError || len(result.Content) != 1 {
		t.Fatalf("unexpected result %+v", result)
	}
	requireJSON(t, result.StructuredContent, sample.Result)
	requireJSON(t, json.RawMessage(result.Content[0].(*mcp.TextContent).Text), sample.Result)
	if calls.Load() != 1 {
		t.Fatal("valid call did not reach handler exactly once")
	}
}

func TestReviewedTextFixture(t *testing.T) {
	sample, definition := readFixture(t)
	var called atomic.Int32
	upstream := mcp.NewServer(&mcp.Implementation{Name: "synthetic", Version: "1"}, nil)
	upstream.AddTool(definition, func(_ context.Context, request *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		called.Add(1)
		if request.Params.Meta != nil {
			t.Error("downstream caller metadata was forwarded")
		}
		if input, err := parseLookup(request.Params.Arguments); err != nil || input.RunbookID != "release-rollback" {
			t.Error("unexpected forwarded arguments")
		}
		return &mcp.CallToolResult{
			Meta:    mcp.Meta{"synthetic": "upstream metadata"},
			Content: []mcp.Content{&mcp.TextContent{Text: string(sample.Result), Meta: mcp.Meta{"synthetic": "block metadata"}, Annotations: &mcp.Annotations{Priority: 0.8}}},
		}, nil
	})
	client := connectUpstream(t, upstream)
	tools, err := SelectTextTools(t.Context(), client, []ReviewedTool{{Definition: definition, ParseArguments: parseForward}})
	if err != nil {
		t.Fatal(err)
	}
	publisher, err := NewPublisher("runbooks", tools, nil)
	if err != nil {
		t.Fatal(err)
	}
	consumer, _, _ := startPublisher(t, publisher)
	checkDiscovery(t, consumer, sample)
	requireFailure(t, readRunbook(t, consumer, map[string]string{"runbook_id": "missing"}))
	if called.Load() != 0 {
		t.Fatal("invalid call reached upstream")
	}
	result, err := consumer.CallTool(t.Context(), &mcp.CallToolParams{Name: definition.Name, Arguments: sample.Arguments, Meta: mcp.Meta{"synthetic": "caller metadata"}})
	if err != nil || result.IsError || result.Meta != nil || result.StructuredContent != nil || len(result.Content) != 1 {
		t.Fatalf("invalid text result %+v, %v", result, err)
	}
	block := result.Content[0].(*mcp.TextContent)
	if block.Meta != nil || block.Annotations != nil || block.Text != string(sample.Result) || called.Load() != 1 {
		t.Fatalf("invalid text projection: %+v", block)
	}
	if err := client.Ping(t.Context(), nil); err != nil {
		t.Fatal("adapter closed the host-owned client", err)
	}
}

func TestInvalidResultsAndPanics(t *testing.T) {
	_, definition := readFixture(t)
	for name, handler := range map[string]func(context.Context, lookup) (any, error){
		"panic": func(context.Context, lookup) (any, error) { panic("synthetic panic") },
		"error": func(context.Context, lookup) (any, error) { return nil, errors.New("synthetic error") },
		"array": func(context.Context, lookup) (any, error) { return []int{1}, nil },
		"nil":   func(context.Context, lookup) (any, error) { return nil, nil },
		"rounded integer": func(context.Context, lookup) (any, error) {
			return json.RawMessage(`{"n":9007199254740993}`), nil
		},
		"unrepresentable number": func(context.Context, lookup) (any, error) {
			return json.RawMessage(`{"n":1e500}`), nil
		},
		"oversize": func(context.Context, lookup) (any, error) { return strings.Repeat("s", maxBodyBytes), nil },
		"double": func(context.Context, lookup) (any, error) {
			return map[string]string{"value": strings.Repeat("s", maxBodyBytes*3/4)}, nil
		},
	} {
		t.Run(name, func(t *testing.T) {
			tool, err := TypedTool(definition, parseLookup, handler)
			if err != nil {
				t.Fatal(err)
			}
			publisher, err := NewPublisher("runbooks", []Tool{tool}, nil)
			if err != nil {
				t.Fatal(err)
			}
			client, _, _ := startPublisher(t, publisher)
			requireFailure(t, readRunbook(t, client, map[string]string{"runbook_id": "release-rollback"}))
		})
	}
}

func TestUpstreamUnsupportedResults(t *testing.T) {
	sample, definition := readFixture(t)
	for name, result := range map[string]*mcp.CallToolResult{
		"error":      {IsError: true, Content: []mcp.Content{&mcp.TextContent{Text: "synthetic error"}}},
		"structured": {StructuredContent: map[string]string{"synthetic": "value"}, Content: []mcp.Content{&mcp.TextContent{Text: "synthetic"}}},
		"task":       {Meta: mcp.Meta{relatedTaskKey: "synthetic"}, Content: []mcp.Content{&mcp.TextContent{Text: "synthetic"}}},
		"block task": {Content: []mcp.Content{&mcp.TextContent{Text: "synthetic", Meta: mcp.Meta{relatedTaskKey: "synthetic"}}}},
		"image":      {Content: []mcp.Content{&mcp.ImageContent{MIMEType: "image/png", Data: []byte{0}}}},
		"empty":      {Content: []mcp.Content{&mcp.TextContent{Text: ""}}},
		"large":      {Content: []mcp.Content{&mcp.TextContent{Text: strings.Repeat("s", maxBodyBytes)}}},
	} {
		t.Run(name, func(t *testing.T) {
			server := mcp.NewServer(&mcp.Implementation{Name: "synthetic", Version: "1"}, nil)
			server.AddTool(definition, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) { return result, nil })
			client := connectUpstream(t, server)
			tools, err := SelectTextTools(t.Context(), client, []ReviewedTool{{Definition: definition, ParseArguments: parseForward}})
			if err != nil {
				t.Fatal(err)
			}
			publisher, err := NewPublisher("runbooks", tools, nil)
			if err != nil {
				t.Fatal(err)
			}
			consumer, _, _ := startPublisher(t, publisher)
			requireFailure(t, readRunbook(t, consumer, sample.Arguments))
		})
	}
}

func TestDiscoveryBoundsAndDrift(t *testing.T) {
	_, definition := readFixture(t)
	for _, test := range []struct {
		name     string
		count    int
		pageSize int
		mutate   func(*mcp.Tool)
		wantOK   bool
	}{
		{name: "paged", count: 8, pageSize: 1, wantOK: true},
		{name: "too many pages", count: 9, pageSize: 1},
		{name: "maximum total count", count: 256, pageSize: 64, wantOK: true},
		{name: "too many total tools", count: 257, pageSize: 64},
		{name: "description drift", count: 1, pageSize: 1, mutate: func(d *mcp.Tool) { d.Description = "changed" }},
		{name: "annotation drift", count: 1, pageSize: 1, mutate: func(d *mcp.Tool) { d.Annotations = &mcp.ToolAnnotations{} }},
		{name: "schema drift", count: 1, pageSize: 1, mutate: func(d *mcp.Tool) { d.InputSchema = map[string]any{"type": "object"} }},
		{name: "missing", count: 1, pageSize: 1, mutate: func(d *mcp.Tool) { d.Name = "other" }},
		{name: "oversize page", count: 2, pageSize: 2},
	} {
		t.Run(test.name, func(t *testing.T) {
			server := mcp.NewServer(&mcp.Implementation{Name: "synthetic", Version: "1"}, &mcp.ServerOptions{PageSize: test.pageSize})
			actual := *definition
			if test.mutate != nil {
				test.mutate(&actual)
			}
			handler := func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
				return &mcp.CallToolResult{}, nil
			}
			server.AddTool(&actual, handler)
			for index := 1; index < test.count; index++ {
				other := *definition
				other.Name = fmt.Sprintf("other-%04d", index)
				if test.name == "oversize page" {
					other.Description = strings.Repeat("x", maxBodyBytes)
				}
				server.AddTool(&other, handler)
			}
			connected := connectUpstream(t, server)
			_, err := SelectTextTools(t.Context(), connected, []ReviewedTool{{Definition: definition, ParseArguments: parseForward}})
			if (err == nil) != test.wantOK {
				t.Fatalf("selection error %v, expected success %v", err, test.wantOK)
			}
		})
	}
}

func TestDeadlineCapacityAndAdmissionCancellation(t *testing.T) {
	sample, definition := readFixture(t)
	started := make(chan struct{}, 1)
	cancelled := make(chan struct{}, 1)
	release := make(chan struct{})
	var count atomic.Int32
	tool, err := TypedTool(definition, parseLookup, func(ctx context.Context, _ lookup) (string, error) {
		if count.Add(1) == 1 {
			started <- struct{}{}
			<-ctx.Done()
			cancelled <- struct{}{}
			<-release
		}
		return "ok", nil
	})
	if err != nil {
		t.Fatal(err)
	}
	publisher, err := NewPublisher("runbooks", []Tool{tool}, &Options{MaxConcurrentCalls: 1, Deadline: 100 * time.Millisecond})
	if err != nil {
		t.Fatal(err)
	}
	var releaseOnce sync.Once
	unblock := func() { releaseOnce.Do(func() { close(release) }) }
	defer unblock()
	first, cancel, done := startPublisher(t, publisher)
	second, _, _ := startPublisher(t, publisher)
	response := make(chan *mcp.CallToolResult, 1)
	go func() {
		result, _ := first.CallTool(t.Context(), &mcp.CallToolParams{Name: definition.Name, Arguments: sample.Arguments})
		response <- result
	}()
	await(t, started)
	requireFailure(t, readRunbook(t, second, sample.Arguments))
	await(t, cancelled)
	requireFailure(t, await(t, response))
	// A cancelled, non-cooperative handler still owns its slot.
	requireFailure(t, readRunbook(t, second, sample.Arguments))
	cancel()
	if err := await(t, done); !errors.Is(err, context.Canceled) {
		t.Fatalf("serve returned %v", err)
	}
	requireFailure(t, readRunbook(t, second, sample.Arguments))
	if count.Load() != 1 {
		t.Fatal("capacity was released before the handler exited")
	}
	unblock()
	expectRecovery(t, second, sample.Arguments)
}

func await[T any](t *testing.T, ch <-chan T) T {
	t.Helper()
	select {
	case value := <-ch:
		return value
	case <-time.After(5 * time.Second):
		t.Fatal("timed out waiting for test event")
		var zero T
		return zero
	}
}

func expectRecovery(t *testing.T, client *mcp.ClientSession, args any) {
	t.Helper()
	deadline := time.Now().Add(5 * time.Second)
	for time.Now().Before(deadline) {
		result := readRunbook(t, client, args)
		if !result.IsError {
			if result.Content[0].(*mcp.TextContent).Text != "ok" {
				t.Fatal("unexpected recovery result")
			}
			return
		}
		time.Sleep(5 * time.Millisecond)
	}
	t.Fatal("tool capacity was not restored")
}

type captureTransport struct {
	mcp.Transport
	connection chan mcp.Connection
}

func (transport captureTransport) Connect(ctx context.Context) (mcp.Connection, error) {
	connection, err := transport.Transport.Connect(ctx)
	if err == nil {
		transport.connection <- connection
	}
	return connection, err
}

func TestCancellationAndDisconnect(t *testing.T) {
	for _, mode := range []string{"request", "admission", "peer disconnect"} {
		t.Run(mode, func(t *testing.T) {
			sample, definition := readFixture(t)
			started := make(chan struct{}, 1)
			cancelled := make(chan struct{}, 1)
			var calls atomic.Int32
			tool, err := TypedTool(definition, parseLookup, func(ctx context.Context, _ lookup) (string, error) {
				if calls.Add(1) == 1 {
					started <- struct{}{}
					<-ctx.Done()
					cancelled <- struct{}{}
				}
				return "ok", nil
			})
			if err != nil {
				t.Fatal(err)
			}
			publisher, err := NewPublisher("runbooks", []Tool{tool}, &Options{MaxConcurrentCalls: 1})
			if err != nil {
				t.Fatal(err)
			}
			admission, revoke := context.WithCancel(t.Context())
			defer revoke()
			serverTransport, clientTransport := mcp.NewInMemoryTransports()
			transport := captureTransport{Transport: clientTransport, connection: make(chan mcp.Connection, 1)}
			done := make(chan error, 1)
			go func() { done <- publisher.Serve(admission, serverTransport) }()
			consumer := mcp.NewClient(&mcp.Implementation{Name: "consumer", Version: "1"}, nil)
			client, err := consumer.Connect(t.Context(), transport, nil)
			if err != nil {
				t.Fatal(err)
			}
			connection := await(t, transport.connection)
			t.Cleanup(func() { _ = client.Close() })
			request, cancelRequest := context.WithCancel(t.Context())
			defer cancelRequest()
			returned := make(chan struct{}, 1)
			go func() {
				_, _ = client.CallTool(request, &mcp.CallToolParams{Name: definition.Name, Arguments: sample.Arguments})
				returned <- struct{}{}
			}()
			await(t, started)
			switch mode {
			case "request":
				cancelRequest()
			case "admission":
				revoke()
			case "peer disconnect":
				// Force EOF on the official in-memory connection while the
				// request is pending, without a graceful MCP client close.
				if err := connection.Close(); err != nil {
					t.Fatal(err)
				}
			}
			await(t, cancelled)
			await(t, returned)
			if mode != "request" {
				await(t, done)
			}
			other, _, _ := startPublisher(t, publisher)
			expectRecovery(t, other, sample.Arguments)
		})
	}
}

func TestAdapterCancellation(t *testing.T) {
	sample, definition := readFixture(t)
	started, cancelled := make(chan struct{}, 1), make(chan struct{}, 1)
	var calls atomic.Int32
	upstream := mcp.NewServer(&mcp.Implementation{Name: "synthetic", Version: "1"}, nil)
	upstream.AddTool(definition, func(ctx context.Context, _ *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		if calls.Add(1) == 1 {
			started <- struct{}{}
			<-ctx.Done()
			cancelled <- struct{}{}
		}
		return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "ok"}}}, nil
	})
	upstreamClient := connectUpstream(t, upstream)
	tools, err := SelectTextTools(t.Context(), upstreamClient, []ReviewedTool{{Definition: definition, ParseArguments: parseForward}})
	if err != nil {
		t.Fatal(err)
	}
	publisher, err := NewPublisher("runbooks", tools, &Options{MaxConcurrentCalls: 1})
	if err != nil {
		t.Fatal(err)
	}
	client, _, _ := startPublisher(t, publisher)
	ctx, cancel := context.WithCancel(t.Context())
	defer cancel()
	returned := make(chan error, 1)
	go func() {
		_, err := client.CallTool(ctx, &mcp.CallToolParams{Name: definition.Name, Arguments: sample.Arguments})
		returned <- err
	}()
	await(t, started)
	cancel()
	if err := await(t, returned); !errors.Is(err, context.Canceled) {
		t.Fatalf("call error = %v", err)
	}
	await(t, cancelled)
	expectRecovery(t, client, sample.Arguments)
	if calls.Load() != 2 {
		t.Fatal("unexpected upstream invocation count")
	}
}

func TestDiscoveryDuplicateAndCursor(t *testing.T) {
	_, definition := readFixture(t)
	for _, mode := range []string{"duplicate", "repeated cursor", "missing tools"} {
		t.Run(mode, func(t *testing.T) {
			server := mcp.NewServer(&mcp.Implementation{Name: "synthetic", Version: "1"}, &mcp.ServerOptions{
				Capabilities: &mcp.ServerCapabilities{Tools: &mcp.ToolCapabilities{}},
			})
			var requests atomic.Int32
			server.AddReceivingMiddleware(func(next mcp.MethodHandler) mcp.MethodHandler {
				return func(ctx context.Context, method string, request mcp.Request) (mcp.Result, error) {
					if method != "tools/list" {
						return next(ctx, method, request)
					}
					count := requests.Add(1)
					switch mode {
					case "duplicate":
						return &mcp.ListToolsResult{Tools: []*mcp.Tool{definition, definition}}, nil
					case "missing tools":
						return &mcp.ListToolsResult{}, nil
					default:
						tools := []*mcp.Tool{}
						if count == 1 {
							tools = append(tools, definition)
						}
						return &mcp.ListToolsResult{Tools: tools, NextCursor: "repeat"}, nil
					}
				}
			})
			client := connectUpstream(t, server)
			if _, err := SelectTextTools(t.Context(), client, []ReviewedTool{{Definition: definition, ParseArguments: parseForward}}); err == nil {
				t.Fatal("unexpected reviewed-tool discovery success")
			}
			if mode == "repeated cursor" && requests.Load() != 2 {
				t.Fatalf("repeated cursor detected after %d calls, expected exactly two", requests.Load())
			}
		})
	}
}

func TestInvalidCatalog(t *testing.T) {
	_, definition := readFixture(t)
	handler := func(context.Context, lookup) (string, error) { return "ok", nil }
	for _, input := range []any{
		map[string]any{"type": "object", "properties": map[string]any{}, "additionalProperties": true},
		map[string]any{"type": "object", "properties": map[string]any{}, "additionalProperties": false, "required": []string{"missing"}},
		map[string]any{"type": "object", "properties": map[string]any{"": map[string]any{}}, "additionalProperties": false, "required": []any{nil}},
		map[string]any{"type": "object", "properties": map[string]any{"runbook_id": true}, "additionalProperties": false},
		json.RawMessage(`{"type":"object","properties":{"x":{},"x":{}},"additionalProperties":false}`),
	} {
		invalid := *definition
		invalid.InputSchema = input
		if _, err := TypedTool(&invalid, parseLookup, handler); err == nil {
			t.Errorf("accepted invalid schema %s", input)
		}
	}
	tool, err := TypedTool(definition, parseLookup, handler)
	if err != nil {
		t.Fatal(err)
	}
	for _, tools := range [][]Tool{nil, {{}}, {tool, tool}} {
		if _, err := NewPublisher("runbooks", tools, nil); err == nil {
			t.Fatal("accepted invalid catalog")
		}
	}
	for _, options := range []*Options{{MaxConcurrentCalls: -1}, {MaxConcurrentCalls: 129}, {Deadline: -1}, {Deadline: 6 * time.Minute}} {
		if _, err := NewPublisher("runbooks", []Tool{tool}, options); err == nil {
			t.Fatal("accepted invalid publisher limits")
		}
	}
	var tools []Tool
	for index := range maxTools + 1 {
		def := *definition
		def.Name = fmt.Sprintf("tool%d", index)
		registered, err := TypedTool(&def, parseLookup, handler)
		if err != nil {
			t.Fatal(err)
		}
		tools = append(tools, registered)
	}
	if _, err := NewPublisher("runbooks", tools, nil); err == nil {
		t.Fatal("accepted 33 tools")
	}
	var oversized []Tool
	for index := range 2 {
		def := *definition
		def.Name = fmt.Sprintf("large%d", index)
		def.Description = strings.Repeat("x", maxBodyBytes*3/4)
		registered, err := TypedTool(&def, parseLookup, handler)
		if err != nil {
			t.Fatal(err)
		}
		oversized = append(oversized, registered)
	}
	if _, err := NewPublisher("runbooks", oversized, nil); err == nil {
		t.Fatal("accepted oversized aggregate catalog")
	}
}

func TestPortableSchemaNumbers(t *testing.T) {
	_, definition := readFixture(t)
	handler := func(context.Context, lookup) (string, error) { return "ok", nil }
	for _, number := range []string{"1e500", "1e-500", "9007199254740992", "9007199254740993", "0.123456789012345678901"} {
		_, invalid := readFixture(t)
		invalid.InputSchema.(map[string]any)["maximum"] = json.Number(number)
		if _, err := TypedTool(invalid, parseLookup, handler); err == nil {
			t.Errorf("accepted nonportable number %s", number)
		}
	}
	_, reviewed := readFixture(t)
	reviewed.InputSchema.(map[string]any)["x-limit"] = json.Number("9007199254740992")
	_, actual := readFixture(t)
	actual.InputSchema.(map[string]any)["x-limit"] = json.Number("9007199254740993")
	upstream := mcp.NewServer(&mcp.Implementation{Name: "synthetic", Version: "1"}, nil)
	upstream.AddTool(actual, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		return &mcp.CallToolResult{}, nil
	})
	client := connectUpstream(t, upstream)
	if _, err := SelectTextTools(t.Context(), client, []ReviewedTool{{Definition: reviewed, ParseArguments: parseForward}}); err == nil {
		t.Fatal("accepted a rounded schema number")
	}
	// Equivalent spellings survive the official decoder and compare at the
	// decoded descriptor boundary instead of depending on number formatting.
	definition.InputSchema.(map[string]any)["x-limit"] = json.Number("1.0")
	_, other := readFixture(t)
	other.InputSchema.(map[string]any)["x-limit"] = json.Number("1e0")
	server := mcp.NewServer(&mcp.Implementation{Name: "synthetic", Version: "1"}, nil)
	server.AddTool(other, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		return &mcp.CallToolResult{}, nil
	})
	if _, err := SelectTextTools(t.Context(), connectUpstream(t, server), []ReviewedTool{{Definition: definition, ParseArguments: parseForward}}); err != nil {
		t.Fatal("equivalent decoded schema number was rejected", err)
	}
}

func TestDuplicateNestedResultAndForwardedArguments(t *testing.T) {
	if result := typedResult(json.RawMessage(`{"outer":{"title":"first","title":"second"}}`)); !result.IsError {
		t.Fatal("ambiguous result could disagree with its structured representation")
	}
	sample, definition := readFixture(t)
	var calls atomic.Int32
	upstream := mcp.NewServer(&mcp.Implementation{Name: "synthetic", Version: "1"}, nil)
	upstream.AddTool(definition, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
		calls.Add(1)
		return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "ok"}}}, nil
	})
	client := connectUpstream(t, upstream)
	for _, raw := range []json.RawMessage{
		json.RawMessage(`{"runbook_id":"release-rollback","unexpected":true}`),
		json.RawMessage(`{"runbook_id":{"x":"first","x":"second"}}`),
	} {
		tools, err := SelectTextTools(t.Context(), client, []ReviewedTool{{Definition: definition, ParseArguments: func(json.RawMessage) (json.RawMessage, error) { return raw, nil }}})
		if err != nil {
			t.Fatal(err)
		}
		publisher, err := NewPublisher("runbooks", tools, nil)
		if err != nil {
			t.Fatal(err)
		}
		consumer, _, _ := startPublisher(t, publisher)
		requireFailure(t, readRunbook(t, consumer, sample.Arguments))
	}
	if calls.Load() != 0 {
		t.Fatal("invalid parser output reached the upstream")
	}
}

type pendingDeadlineContext struct{ context.Context }

func (pendingDeadlineContext) Deadline() (time.Time, bool) {
	return time.Now().Add(-time.Second), true
}

func TestAbsoluteDeadline(t *testing.T) {
	if !expired(pendingDeadlineContext{Context: context.Background()}) {
		t.Fatal("call accepted after its absolute deadline while notification remained pending")
	}
}

func TestAdmissionRevocationAtBoundaries(t *testing.T) {
	for _, mode := range []string{"direct parser", "direct handler", "adapter parser"} {
		t.Run(mode, func(t *testing.T) {
			for range 50 {
				sample, definition := readFixture(t)
				var revoke context.CancelFunc
				var calls atomic.Int32
				var tools []Tool
				if mode == "adapter parser" {
					upstream := mcp.NewServer(&mcp.Implementation{Name: "synthetic", Version: "1"}, nil)
					upstream.AddTool(definition, func(context.Context, *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
						calls.Add(1)
						return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: "late"}}}, nil
					})
					client := connectUpstream(t, upstream)
					var err error
					tools, err = SelectTextTools(t.Context(), client, []ReviewedTool{{Definition: definition, ParseArguments: func(raw json.RawMessage) (json.RawMessage, error) {
						revoke()
						return parseForward(raw)
					}}})
					if err != nil {
						t.Fatal(err)
					}
				} else {
					tool, err := TypedTool(definition, func(raw json.RawMessage) (lookup, error) {
						if mode == "direct parser" {
							revoke()
						}
						return parseLookup(raw)
					}, func(context.Context, lookup) (string, error) {
						calls.Add(1)
						revoke()
						return "late", nil
					})
					if err != nil {
						t.Fatal(err)
					}
					tools = []Tool{tool}
				}
				publisher, err := NewPublisher("runbooks", tools, &Options{MaxConcurrentCalls: 1})
				if err != nil {
					t.Fatal(err)
				}
				client, cancel, done := startPublisher(t, publisher)
				var revocations atomic.Int32
				revoke = func() {
					revocations.Add(1)
					cancel()
				}
				result, callErr := client.CallTool(t.Context(), &mcp.CallToolParams{Name: definition.Name, Arguments: sample.Arguments})
				if callErr == nil && !result.IsError {
					t.Fatal("successful result crossed revocation boundary")
				}
				if revocations.Load() != 1 || !errors.Is(await(t, done), context.Canceled) {
					t.Fatal("session did not reach the intended revocation point")
				}
				// Serve may stop waiting while a parser or handler is still exiting.
				// Take the only permit before asserting the final invocation count.
				select {
				case publisher.slots <- struct{}{}:
					<-publisher.slots
				case <-time.After(3 * time.Second):
					t.Fatal("revoked call never released its permit")
				}
				var want int32
				if mode == "direct handler" {
					want = 1
				}
				if got := calls.Load(); got != want {
					t.Fatalf("handler or upstream calls = %d, want %d", got, want)
				}
			}
		})
	}
}

func TestDiscoveryCancellation(t *testing.T) {
	_, definition := readFixture(t)
	started, stopped := make(chan struct{}, 1), make(chan struct{}, 1)
	server := mcp.NewServer(&mcp.Implementation{Name: "synthetic", Version: "1"}, &mcp.ServerOptions{
		Capabilities: &mcp.ServerCapabilities{Tools: &mcp.ToolCapabilities{}},
	})
	server.AddReceivingMiddleware(func(next mcp.MethodHandler) mcp.MethodHandler {
		return func(ctx context.Context, method string, request mcp.Request) (mcp.Result, error) {
			if method != "tools/list" {
				return next(ctx, method, request)
			}
			started <- struct{}{}
			<-ctx.Done()
			stopped <- struct{}{}
			return nil, ctx.Err()
		}
	})
	client := connectUpstream(t, server)
	ctx, cancel := context.WithCancel(t.Context())
	defer cancel()
	returned := make(chan error, 1)
	go func() {
		_, err := SelectTextTools(ctx, client, []ReviewedTool{{Definition: definition, ParseArguments: parseForward}})
		returned <- err
	}()
	await(t, started)
	cancel()
	if err := await(t, returned); err == nil {
		t.Fatal("discovery succeeded after cancellation")
	}
	await(t, stopped)
}

func TestPortableStructuredResult(t *testing.T) {
	sample, definition := readFixture(t)
	expected := json.RawMessage(`{"n":9007199254740991,"decimal":0.1,"large":"9007199254740993"}`)
	tool, err := TypedTool(definition, parseLookup, func(context.Context, lookup) (json.RawMessage, error) { return expected, nil })
	if err != nil {
		t.Fatal(err)
	}
	publisher, err := NewPublisher("runbooks", []Tool{tool}, nil)
	if err != nil {
		t.Fatal(err)
	}
	client, _, _ := startPublisher(t, publisher)
	result := readRunbook(t, client, sample.Arguments)
	if result.IsError {
		t.Fatal("valid portable result was rejected")
	}
	requireJSON(t, result.StructuredContent, expected)
	if actual := result.Content[0].(*mcp.TextContent).Text; actual != string(expected) {
		t.Fatalf("text fallback = %s, want %s", actual, expected)
	}
}
