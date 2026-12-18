package publisher

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"math"
	"math/big"
	"regexp"
	"strconv"
	"strings"
	"unicode/utf8"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

const (
	maxBodyBytes = 128 * 1024
	maxTools     = 32
)

var (
	toolNamePattern = regexp.MustCompile(`^[A-Za-z0-9_.-]{1,128}$`)
	errArguments    = errors.New("invalid tool arguments")
	errDefinition   = errors.New("expected an ordinary tool with a closed object input schema")
)

// Tool is an immutable registration created by TypedTool or SelectTextTools.
// Its zero value is invalid.
type Tool struct {
	definition *mcp.Tool
	schema     objectSchema
	invoke     invocation
}

type objectSchema struct {
	properties map[string]json.RawMessage
	required   []string
}

func boundedJSON(value any) ([]byte, error) {
	data, err := json.Marshal(value)
	if err != nil || len(data) > maxBodyBytes {
		return nil, errors.New("invalid or oversized publisher JSON")
	}
	return data, nil
}

// uniqueJSON rejects duplicate object keys at every nesting level before
// either the local parser or the upstream service interprets the arguments.
func uniqueJSON(data []byte) bool {
	if !utf8.Valid(data) {
		return false
	}
	decoder := json.NewDecoder(bytes.NewReader(data))
	decoder.UseNumber()
	if !uniqueValue(decoder) {
		return false
	}
	_, err := decoder.Token()
	return err == io.EOF
}

func uniqueValue(decoder *json.Decoder) bool {
	token, err := decoder.Token()
	if err != nil {
		return false
	}
	switch token {
	case json.Delim('{'):
		seen := make(map[string]bool)
		for decoder.More() {
			token, err := decoder.Token()
			key, ok := token.(string)
			if err != nil || !ok || seen[key] || !uniqueValue(decoder) {
				return false
			}
			seen[key] = true
		}
	case json.Delim('['):
		for decoder.More() {
			if !uniqueValue(decoder) {
				return false
			}
		}
	default:
		return true
	}
	_, err = decoder.Token()
	return err == nil
}

// object decodes a JSON object after the wire boundary checks.
func object(data []byte) (map[string]json.RawMessage, error) {
	var fields map[string]json.RawMessage
	if json.Unmarshal(data, &fields) != nil || fields == nil {
		return nil, errArguments
	}
	return fields, nil
}

func parseSchema(value any) (objectSchema, error) {
	data, err := boundedJSON(value)
	if err != nil {
		return objectSchema{}, errDefinition
	}
	fields, err := object(data)
	if err != nil || string(fields["type"]) != `"object"` || string(fields["additionalProperties"]) != "false" {
		return objectSchema{}, errDefinition
	}
	properties, err := object(fields["properties"])
	if err != nil {
		return objectSchema{}, errDefinition
	}
	for _, property := range properties {
		if _, err := object(property); err != nil {
			return objectSchema{}, errDefinition
		}
	}
	var required []string
	if raw, exists := fields["required"]; exists {
		var elements []json.RawMessage
		if json.Unmarshal(raw, &elements) != nil || elements == nil {
			return objectSchema{}, errDefinition
		}
		for _, element := range elements {
			var key string
			if len(element) == 0 || element[0] != '"' || json.Unmarshal(element, &key) != nil {
				return objectSchema{}, errDefinition
			}
			required = append(required, key)
		}
	}
	seen := make(map[string]bool, len(required))
	for _, key := range required {
		if _, exists := properties[key]; !exists || seen[key] {
			return objectSchema{}, errDefinition
		}
		seen[key] = true
	}
	return objectSchema{properties: properties, required: required}, nil
}

func (s objectSchema) validate(data json.RawMessage) error {
	if len(data) > maxBodyBytes || !uniqueJSON(data) {
		return errArguments
	}
	fields, err := object(data)
	if err != nil {
		return errArguments
	}
	for key := range fields {
		if _, declared := s.properties[key]; !declared {
			return errArguments
		}
	}
	for _, key := range s.required {
		if _, present := fields[key]; !present {
			return errArguments
		}
	}
	return nil
}

// The official client decodes schema and structured result numbers as float64.
// Reject literals that cannot round trip through that representation, including
// integers outside the interoperable safe range.
func portableNumbers(value any) bool {
	switch value := value.(type) {
	case map[string]any:
		for _, child := range value {
			if !portableNumbers(child) {
				return false
			}
		}
	case []any:
		for _, child := range value {
			if !portableNumbers(child) {
				return false
			}
		}
	case json.Number:
		literal := value.String()
		if len(literal) > 128 {
			return false
		}
		decoded, err := value.Float64()
		if err != nil || math.Abs(decoded) > 9007199254740991 {
			return false
		}
		if decoded == 0 {
			// Do not expand an arbitrarily large exponent on a zero value or
			// a nonzero literal that underflowed in the float64 conversion.
			mantissa, _, _ := strings.Cut(strings.ToLower(literal), "e")
			return strings.Trim(mantissa, "+-0.") == ""
		}
		original, ok := new(big.Rat).SetString(literal)
		roundTrip, valid := new(big.Rat).SetString(strconv.FormatFloat(decoded, 'g', -1, 64))
		return ok && valid && original.Cmp(roundTrip) == 0
	}
	return true
}

func snapshotDefinition(definition *mcp.Tool) (*mcp.Tool, objectSchema, error) {
	if definition == nil || !toolNamePattern.MatchString(definition.Name) ||
		definition.Meta != nil || definition.Icons != nil || definition.OutputSchema != nil {
		return nil, objectSchema{}, errDefinition
	}
	data, err := boundedJSON(definition)
	if err != nil || !uniqueJSON(data) {
		return nil, objectSchema{}, errDefinition
	}
	var copy mcp.Tool
	decoder := json.NewDecoder(bytes.NewReader(data))
	decoder.UseNumber()
	if decoder.Decode(&copy) != nil || !portableNumbers(copy.InputSchema) {
		return nil, objectSchema{}, errDefinition
	}
	// Reproduce the official client's numeric representation only after
	// verifying that conversion preserves the meaning of all numbers.
	var decoded mcp.Tool
	if json.Unmarshal(data, &decoded) != nil {
		return nil, objectSchema{}, errDefinition
	}
	schema, err := parseSchema(decoded.InputSchema)
	if err != nil {
		return nil, objectSchema{}, err
	}
	return &decoded, schema, nil
}

func checkCatalog(tools []Tool) error {
	if len(tools) < 1 || len(tools) > maxTools {
		return errors.New("publisher must have 1–32 unique tools")
	}
	definitions := make([]*mcp.Tool, 0, len(tools))
	names := make(map[string]bool, len(tools))
	for _, tool := range tools {
		if tool.definition == nil || names[tool.definition.Name] || tool.invoke == nil {
			return errors.New("invalid or duplicate publisher tool")
		}
		definitions = append(definitions, tool.definition)
		names[tool.definition.Name] = true
	}
	_, err := boundedJSON(&mcp.ListToolsResult{Tools: definitions})
	return err
}
