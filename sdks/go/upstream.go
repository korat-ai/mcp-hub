package publisher

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

const (
	discoveryTimeout   = 15 * time.Second
	maxDiscoveryPages  = 8
	maxDiscoveredTools = 256
	relatedTaskKey     = "io.modelcontextprotocol/related-task"
)

// ReviewedTool is the full reviewed descriptor and the parser for an ordinary
// text tool. The parser validates all value types, nesting and domain rules,
// returning only the argument object that should be passed to the service.
type ReviewedTool struct {
	Definition     *mcp.Tool
	ParseArguments func(json.RawMessage) (json.RawMessage, error)
}

// SelectTextTools discovers and freezes a selection using an already initialized
// host-owned client. It compares full decoded MCP descriptors and rejects drift.
// The host owns upstream lifetime and must recreate the selection on changes.
func SelectTextTools(ctx context.Context, upstream *mcp.ClientSession, reviewed []ReviewedTool) ([]Tool, error) {
	if upstream == nil || upstream.InitializeResult() == nil || len(reviewed) < 1 || len(reviewed) > maxTools {
		return nil, errors.New("an initialized upstream and reviewed catalog are required")
	}
	if capabilities := upstream.InitializeResult().Capabilities; capabilities == nil || capabilities.Tools == nil {
		return nil, errors.New("upstream tool capability is required")
	}
	tools := make([]Tool, 0, len(reviewed))
	expected := make(map[string][]byte, len(reviewed))
	for _, entry := range reviewed {
		if entry.ParseArguments == nil {
			return nil, errors.New("a parser is required for each reviewed tool")
		}
		definition, schema, err := snapshotDefinition(entry.Definition)
		if err != nil {
			return nil, err
		}
		wire, err := boundedJSON(definition)
		if err != nil {
			return nil, err
		}
		expected[definition.Name] = wire
		tools = append(tools, Tool{
			definition: definition,
			schema:     schema,
			invoke: func(ctx, session context.Context, raw json.RawMessage) *mcp.CallToolResult {
				arguments, err := entry.ParseArguments(raw)
				if err != nil || schema.validate(arguments) != nil {
					return toolError("Invalid tool arguments.")
				}
				if expired(ctx) || expired(session) {
					return toolError("Tool call cancelled.")
				}
				return callTextTool(ctx, upstream, definition.Name, arguments)
			},
		})
	}
	if err := checkCatalog(tools); err != nil {
		return nil, err
	}
	if err := discover(ctx, upstream, expected); err != nil {
		return nil, err
	}
	return tools, nil
}

func discover(ctx context.Context, upstream *mcp.ClientSession, expected map[string][]byte) error {
	failure := errors.New("publisher could not load the reviewed upstream tools")
	ctx, cancel := context.WithTimeout(ctx, discoveryTimeout)
	defer cancel()
	complete := make(chan error, 1)
	go func() {
		result := failure
		defer func() {
			if recover() != nil {
				result = failure
			}
			complete <- result
		}()
		result = discoverPages(ctx, upstream, expected, failure)
	}()
	select {
	case err := <-complete:
		if !expired(ctx) {
			return err
		}
	case <-ctx.Done():
	}
	return failure
}

func discoverPages(ctx context.Context, upstream *mcp.ClientSession, expected map[string][]byte, failure error) error {
	seenNames := make(map[string]bool)
	seenCursors := make(map[string]bool)
	cursor := ""
	for range maxDiscoveryPages {
		if expired(ctx) {
			return failure
		}
		page, err := upstream.ListTools(ctx, &mcp.ListToolsParams{Cursor: cursor})
		if err != nil || page == nil || page.Tools == nil || taskMetadata(page.Meta) || expired(ctx) || len(seenNames)+len(page.Tools) > maxDiscoveredTools {
			return failure
		}
		if _, err := boundedJSON(page); err != nil {
			return failure
		}
		for _, definition := range page.Tools {
			if definition == nil || !toolNamePattern.MatchString(definition.Name) || seenNames[definition.Name] {
				return failure
			}
			seenNames[definition.Name] = true
			if approved, selected := expected[definition.Name]; selected {
				checked, _, err := snapshotDefinition(definition)
				if err != nil {
					return failure
				}
				wire, err := boundedJSON(checked)
				if err != nil || !bytes.Equal(wire, approved) {
					return failure
				}
			}
		}
		cursor = page.NextCursor
		if cursor == "" {
			for name := range expected {
				if !seenNames[name] {
					return failure
				}
			}
			return nil
		}
		if seenCursors[cursor] {
			return failure
		}
		seenCursors[cursor] = true
	}
	return failure
}

func callTextTool(ctx context.Context, upstream *mcp.ClientSession, name string, raw json.RawMessage) *mcp.CallToolResult {
	failure := toolError("Upstream tool call failed.")
	result, err := upstream.CallTool(ctx, &mcp.CallToolParams{Name: name, Arguments: raw})
	if err != nil || result == nil || result.IsError || result.StructuredContent != nil || taskMetadata(result.Meta) {
		return failure
	}
	if _, err := boundedJSON(result); err != nil {
		return failure
	}
	content := make([]mcp.Content, 0, len(result.Content))
	nonempty := false
	for _, block := range result.Content {
		text, ok := block.(*mcp.TextContent)
		if !ok || text == nil || taskMetadata(text.Meta) {
			return failure
		}
		content = append(content, &mcp.TextContent{Text: text.Text})
		nonempty = nonempty || text.Text != ""
	}
	if !nonempty {
		return failure
	}
	return &mcp.CallToolResult{Content: content}
}

func taskMetadata(meta mcp.Meta) bool {
	_, exists := meta[relatedTaskKey]
	return exists
}
