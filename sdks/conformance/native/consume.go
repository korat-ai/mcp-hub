// Standalone host/client built against the archived Go module.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"time"

	publisher "github.com/korat-ai/mcp-hub/sdks/go"
	"github.com/modelcontextprotocol/go-sdk/mcp"
)

type lookup struct {
	ID string `json:"runbook_id"`
}

func parse(raw json.RawMessage) (lookup, error) {
	var input struct {
		ID *string `json:"runbook_id"`
	}
	if err := json.Unmarshal(raw, &input); err != nil || input.ID == nil {
		return lookup{}, errors.New("expected a string ID")
	}
	return lookup{ID: *input.ID}, nil
}

func read(_ context.Context, input lookup) (map[string]string, error) {
	if input.ID != "release-rollback" {
		return nil, errors.New("private lookup failure")
	}
	const title = "Synthetic release rollback runbook"
	const marker = "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1"
	return map[string]string{
		"title": title, "marker": marker,
		"document": "# " + title + "\n\nFixture: " + marker + "\n\nThis is a synthetic document. Reading it performs no rollback.",
	}, nil
}

func serve(ctx context.Context, transport mcp.Transport) error {
	tool, err := publisher.TypedTool(&mcp.Tool{
		Name:        "get_runbook",
		Description: "Read the synthetic release rollback runbook.",
		Annotations: &mcp.ToolAnnotations{ReadOnlyHint: true},
		InputSchema: map[string]any{
			"type": "object", "additionalProperties": false,
			"properties": map[string]any{"runbook_id": map[string]any{"type": "string"}},
			"required":   []string{"runbook_id"},
		},
	}, parse, read)
	if err != nil {
		return err
	}
	endpoint, err := publisher.NewPublisher("runbooks", []publisher.Tool{tool}, nil)
	if err != nil {
		return err
	}
	return endpoint.Serve(ctx, transport)
}

func consume(ctx context.Context, transport mcp.Transport) error {
	client := mcp.NewClient(&mcp.Implementation{Name: "example", Version: "1"}, nil)
	session, err := client.Connect(ctx, transport, nil)
	if err != nil {
		return err
	}
	defer session.Close()
	catalog, err := session.ListTools(ctx, nil)
	if err != nil {
		return err
	}
	call := func(args any) (*mcp.CallToolResult, error) {
		return session.CallTool(ctx, &mcp.CallToolParams{
			Name: "get_runbook", Arguments: args,
		})
	}
	invalid, err := call(map[string]any{"runbook_id": nil})
	if err != nil {
		return err
	}
	missing, err := call(map[string]string{"runbook_id": "not-found"})
	if err != nil {
		return err
	}
	input, err := os.ReadFile("arguments.json")
	if err != nil {
		return err
	}
	reply, err := call(json.RawMessage(input))
	if err != nil {
		return err
	}
	info := session.InitializeResult()
	data, err := json.Marshal(map[string]any{
		"version": info.ServerInfo.Version, "protocol": info.ProtocolVersion,
		"catalog": catalog, "invalid": invalid, "missing": missing, "reply": reply,
	})
	if err != nil {
		return err
	}
	return os.WriteFile("observed.json", data, 0600)
}

func main() {
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	run := consume
	if len(os.Args) == 2 && os.Args[1] == "serve" {
		run = serve
	}
	if err := run(ctx, &mcp.StdioTransport{}); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
