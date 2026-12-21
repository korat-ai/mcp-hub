// Package publisher exposes a fixed catalog of validated tools over an admitted
// MCP transport. Hosts own session admission and upstream identity.
package publisher

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"strings"
	"time"

	"github.com/modelcontextprotocol/go-sdk/jsonrpc"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

// ContractVersion identifies the publisher contract, independently of MCP
// protocol negotiation.
const ContractVersion = "1"

type invocation func(context.Context, context.Context, json.RawMessage) *mcp.CallToolResult

// TypedTool snapshots a reviewed descriptor and registers the application parser
// and typed handler. The parser must validate types, nested fields and domain
// constraints. The handler returns text or a value that marshals to a JSON object.
func TypedTool[In, Out any](definition *mcp.Tool, parse func(json.RawMessage) (In, error), handle func(context.Context, In) (Out, error)) (Tool, error) {
	if parse == nil || handle == nil {
		return Tool{}, errors.New("a parser and handler are required")
	}
	approved, schema, err := snapshotDefinition(definition)
	if err != nil {
		return Tool{}, err
	}
	return Tool{definition: approved, schema: schema, invoke: func(ctx, session context.Context, raw json.RawMessage) *mcp.CallToolResult {
		input, err := parse(raw)
		if err != nil {
			return toolError("Invalid tool arguments.")
		}
		if expired(ctx) || expired(session) {
			return toolError("Tool call cancelled.")
		}
		value, err := handle(ctx, input)
		if err != nil {
			return toolError("Tool call failed.")
		}
		return typedResult(value)
	}}, nil
}

func toolError(message string) *mcp.CallToolResult {
	return &mcp.CallToolResult{IsError: true, Content: []mcp.Content{&mcp.TextContent{Text: message}}}
}

func typedResult(value any) *mcp.CallToolResult {
	data, err := boundedJSON(value)
	if err != nil || len(data) == 0 || !uniqueJSON(data) {
		return toolError("Invalid or oversized tool result.")
	}
	if data[0] == '"' {
		var message string
		if json.Unmarshal(data, &message) == nil {
			return &mcp.CallToolResult{Content: []mcp.Content{&mcp.TextContent{Text: message}}}
		}
	}
	var structured map[string]any
	decoder := json.NewDecoder(bytes.NewReader(data))
	decoder.UseNumber()
	if decoder.Decode(&structured) != nil || structured == nil || !portableNumbers(structured) {
		return toolError("Invalid tool result.")
	}
	return &mcp.CallToolResult{
		Content:           []mcp.Content{&mcp.TextContent{Text: string(data)}},
		StructuredContent: json.RawMessage(data),
	}
}

// Options controls limits shared across all sessions of a Publisher. Zero
// values select the defaults (four calls and a thirty-second deadline).
type Options struct {
	MaxConcurrentCalls int
	Deadline           time.Duration
}

// Publisher has a fixed catalog and one shared, fail-fast execution budget.
// Create a replacement publisher after changing identity or catalog revision.
type Publisher struct {
	name     string
	tools    []Tool
	slots    chan struct{}
	deadline time.Duration
}

// NewPublisher creates a reusable publisher for a nonempty approved catalog.
func NewPublisher(name string, tools []Tool, options *Options) (*Publisher, error) {
	if strings.TrimSpace(name) == "" || len(name) > 128 {
		return nil, errors.New("invalid publisher name")
	}
	if err := checkCatalog(tools); err != nil {
		return nil, err
	}
	var config Options
	if options != nil {
		config = *options
	}
	if config.MaxConcurrentCalls == 0 {
		config.MaxConcurrentCalls = 4
	}
	if config.Deadline == 0 {
		config.Deadline = 30 * time.Second
	}
	if config.MaxConcurrentCalls < 1 || config.MaxConcurrentCalls > 128 || config.Deadline < time.Millisecond || config.Deadline > 5*time.Minute {
		return nil, errors.New("invalid publisher limits")
	}
	return &Publisher{name: name, tools: append([]Tool(nil), tools...), slots: make(chan struct{}, config.MaxConcurrentCalls), deadline: config.Deadline}, nil
}

// Serve runs a fresh persistent transport after the host admits its session.
// It returns when the session closes or the admission context is cancelled.
// Multiple admitted sessions may run concurrently on the same Publisher.
func (p *Publisher) Serve(ctx context.Context, transport mcp.Transport) error {
	if p == nil || p.slots == nil {
		return errors.New("an initialized publisher is required")
	}
	if transport == nil {
		return errors.New("an admitted transport is required")
	}
	session, cancel := context.WithCancel(ctx)
	defer cancel()
	server := mcp.NewServer(&mcp.Implementation{Name: p.name, Version: ContractVersion}, &mcp.ServerOptions{
		Capabilities: &mcp.ServerCapabilities{Tools: &mcp.ToolCapabilities{}},
		Logger:       slog.New(slog.NewTextHandler(io.Discard, nil)),
	})
	for _, tool := range p.tools {
		server.AddTool(tool.definition, func(call context.Context, request *mcp.CallToolRequest) (*mcp.CallToolResult, error) {
			return p.call(call, session, tool, request.Params.Arguments), nil
		})
	}
	err := server.Run(ctx, sessionTransport{Transport: transport, cancel: cancel})
	if ctx.Err() != nil {
		return ctx.Err()
	}
	if err != nil {
		return errors.New("publisher session failed")
	}
	return nil
}

func (p *Publisher) call(request, session context.Context, tool Tool, raw json.RawMessage) *mcp.CallToolResult {
	deadline := time.Now().Add(p.deadline)
	if admissionDeadline, bounded := session.Deadline(); bounded && admissionDeadline.Before(deadline) {
		deadline = admissionDeadline
	}
	ctx, cancel := context.WithDeadline(request, deadline)
	defer cancel()
	stop := context.AfterFunc(session, cancel)
	defer stop()
	if expired(session) || expired(ctx) {
		return toolError("Tool call cancelled.")
	}
	select {
	case p.slots <- struct{}{}:
	default:
		return toolError("Publisher is busy.")
	}

	// A request may stop waiting before its handler exits. Capacity stays
	// occupied until that handler actually finishes, even after disconnect.
	complete := make(chan *mcp.CallToolResult, 1)
	go func() {
		result := toolError("Tool call failed.")
		defer func() {
			if recover() != nil {
				result = toolError("Tool call failed.")
			}
			<-p.slots
			complete <- result
		}()
		if len(raw) == 0 {
			raw = json.RawMessage(`{}`)
		}
		if tool.schema.validate(raw) != nil {
			result = toolError("Invalid tool arguments.")
			return
		}
		if expired(ctx) || expired(session) {
			result = toolError("Tool call cancelled.")
			return
		}
		result = tool.invoke(ctx, session, raw)
		if result == nil {
			result = toolError("Tool call failed.")
			return
		}
		if _, err := boundedJSON(result); err != nil {
			result = toolError("Invalid or oversized tool result.")
		}
	}()
	select {
	case result := <-complete:
		if !expired(ctx) && !expired(session) {
			return result
		}
	case <-ctx.Done():
	}
	return toolError("Tool call cancelled or timed out.")
}

// A timer notification can lag behind its absolute deadline under scheduler
// pressure. Check both before starting work and before reporting success.
func expired(ctx context.Context) bool {
	deadline, bounded := ctx.Deadline()
	return ctx.Err() != nil || bounded && !time.Now().Before(deadline)
}

// sessionTransport observes connection failure because the SDK may wait for
// outstanding handlers before reporting session termination to Serve.
type sessionTransport struct {
	mcp.Transport
	cancel context.CancelFunc
}

func (t sessionTransport) Connect(ctx context.Context) (mcp.Connection, error) {
	connection, err := t.Transport.Connect(ctx)
	if err != nil {
		t.cancel()
		return nil, err
	}
	if connection == nil {
		t.cancel()
		return nil, errors.New("transport did not provide a connection")
	}
	return sessionConnection{Connection: connection, cancel: t.cancel}, nil
}

type sessionConnection struct {
	mcp.Connection
	cancel context.CancelFunc
}

func (c sessionConnection) Read(ctx context.Context) (jsonrpc.Message, error) {
	message, err := c.Connection.Read(ctx)
	if err != nil {
		c.cancel()
	}
	return message, err
}

func (c sessionConnection) Write(ctx context.Context, message jsonrpc.Message) error {
	err := c.Connection.Write(ctx, message)
	if err != nil && ctx.Err() == nil {
		c.cancel()
	}
	return err
}

func (c sessionConnection) Close() error {
	c.cancel()
	return c.Connection.Close()
}
