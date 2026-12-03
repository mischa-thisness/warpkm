package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"reflect"
	"sort"
	"strconv"
	"strings"
	"testing"
)

// Black-box MCP/REST conformance (spec/mcp.md): replays spec/mcp-conformance.json against the Go
// server and checks tools/list, resources/list and prompts/list against spec/mcp-tools.json. The
// Python server runs the same fixtures through tools/mcp_conformance.py in its --self-test.

type conformanceCase struct {
	Name      string   `json:"name"`
	Servers   []string `json:"servers"`
	Mutates   bool     `json:"mutates"`
	NeedsSeed bool     `json:"needs_seed"`
	NoToken   bool     `json:"no_token"`
	Request   struct {
		Method  string            `json:"method"`
		Path    string            `json:"path"`
		Headers map[string]string `json:"headers"`
		Body    json.RawMessage   `json:"body"`
	} `json:"request"`
	Expect struct {
		Status            int               `json:"status"`
		Headers           map[string]string `json:"headers"`
		JSON              map[string]any    `json:"json"`
		TextContains      string            `json:"text_contains"`
		ToolsContract     bool              `json:"tools_contract"`
		ResourcesContract bool              `json:"resources_contract"`
		PromptsContract   bool              `json:"prompts_contract"`
	} `json:"expect"`
}

type toolContract struct {
	Name            string   `json:"name"`
	ReadOnlyHint    bool     `json:"readOnlyHint"`
	DestructiveHint bool     `json:"destructiveHint"`
	IdempotentHint  bool     `json:"idempotentHint"`
	Required        []string `json:"required"`
	Properties      []string `json:"properties"`
	Actions         []string `json:"actions"`
}

type mcpContract struct {
	Tools     []toolContract `json:"tools"`
	Resources []string       `json:"resources"`
	Prompts   []string       `json:"prompts"`
}

func readSpecJSON(t *testing.T, name string, v any) {
	t.Helper()
	raw, err := os.ReadFile(filepath.Join("..", "spec", name))
	if err != nil {
		t.Fatalf("read spec/%s: %v", name, err)
	}
	if err := json.Unmarshal(raw, v); err != nil {
		t.Fatalf("parse spec/%s: %v", name, err)
	}
}

// lookupPath follows a dotted path through objects and lists (by index).
func lookupPath(doc any, path string) (any, bool) {
	cur := doc
	for _, part := range strings.Split(path, ".") {
		switch node := cur.(type) {
		case map[string]any:
			next, ok := node[part]
			if !ok {
				return nil, false
			}
			cur = next
		case []any:
			i, err := strconv.Atoi(part)
			if err != nil || i < 0 || i >= len(node) {
				return nil, false
			}
			cur = node[i]
		default:
			return nil, false
		}
	}
	return cur, true
}

func matchExpected(actual any, present bool, expected any) bool {
	if m, ok := expected.(map[string]any); ok {
		if n, ok := m["$len"].(float64); ok {
			switch a := actual.(type) {
			case []any:
				return present && len(a) == int(n)
			case map[string]any:
				return present && len(a) == int(n)
			case string:
				return present && len(a) == int(n)
			}
			return false
		}
		if want, ok := m["$exists"].(bool); ok {
			return present == want
		}
	}
	return present && reflect.DeepEqual(actual, expected)
}

func sortedStrings(in []string) []string {
	out := append([]string(nil), in...)
	sort.Strings(out)
	return out
}

func anyStrings(v any) []string {
	list, _ := v.([]any)
	out := make([]string, 0, len(list))
	for _, x := range list {
		if s, ok := x.(string); ok {
			out = append(out, s)
		}
	}
	return out
}

func checkToolsContract(tools any, contract mcpContract) []string {
	list, ok := tools.([]any)
	if !ok {
		return []string{"tools/list result.tools is not a list"}
	}
	byName := map[string]map[string]any{}
	for _, item := range list {
		if tool, ok := item.(map[string]any); ok {
			name, _ := tool["name"].(string)
			byName[name] = tool
		}
	}
	var problems []string
	want := map[string]bool{}
	for _, spec := range contract.Tools {
		want[spec.Name] = true
		tool, ok := byName[spec.Name]
		if !ok {
			problems = append(problems, spec.Name+": missing")
			continue
		}
		ann, _ := tool["annotations"].(map[string]any)
		for hint, v := range map[string]bool{"readOnlyHint": spec.ReadOnlyHint, "destructiveHint": spec.DestructiveHint, "idempotentHint": spec.IdempotentHint} {
			if got, ok := ann[hint].(bool); !ok || got != v {
				problems = append(problems, fmt.Sprintf("%s: annotations.%s = %v, contract %v", spec.Name, hint, ann[hint], v))
			}
		}
		schema, _ := tool["inputSchema"].(map[string]any)
		props, _ := schema["properties"].(map[string]any)
		if got := sortedStrings(anyStrings(schema["required"])); !reflect.DeepEqual(got, sortedStrings(spec.Required)) && len(got)+len(spec.Required) > 0 {
			problems = append(problems, fmt.Sprintf("%s: required = %v, contract %v", spec.Name, got, spec.Required))
		}
		for _, p := range spec.Properties {
			if _, ok := props[p]; !ok {
				problems = append(problems, fmt.Sprintf("%s: missing property %s", spec.Name, p))
			}
		}
		if len(spec.Actions) > 0 {
			action, _ := props["action"].(map[string]any)
			if got := sortedStrings(anyStrings(action["enum"])); !reflect.DeepEqual(got, sortedStrings(spec.Actions)) {
				problems = append(problems, fmt.Sprintf("%s: action enum = %v, contract %v", spec.Name, got, spec.Actions))
			}
		}
	}
	for name := range byName {
		if !want[name] {
			problems = append(problems, name+": not in spec/mcp-tools.json")
		}
	}
	return problems
}

func checkNamedList(items any, key string, expected []string, label string) []string {
	list, ok := items.([]any)
	if !ok {
		return []string{label + " is not a list"}
	}
	var got []string
	for _, item := range list {
		if m, ok := item.(map[string]any); ok {
			s, _ := m[key].(string)
			got = append(got, s)
		}
	}
	if !reflect.DeepEqual(sortedStrings(got), sortedStrings(expected)) {
		return []string{fmt.Sprintf("%s = %v, contract %v", label, sortedStrings(got), sortedStrings(expected))}
	}
	return nil
}

func TestMCPConformanceFixtures(t *testing.T) {
	var fixtures struct {
		SeedConfig map[string]string `json:"seed_config"`
		Cases      []conformanceCase `json:"cases"`
	}
	readSpecJSON(t, "mcp-conformance.json", &fixtures)
	var contract mcpContract
	readSpecJSON(t, "mcp-tools.json", &contract)

	cfgPath := filepath.Join(t.TempDir(), "config.json")
	cfg := defaultWarpPeerConfig()
	for k, v := range fixtures.SeedConfig {
		switch k {
		case "agent_remote_token":
			cfg.AgentRemoteToken = v
		default:
			t.Fatalf("seed_config key %q has no mapping in this test; add one", k)
		}
	}
	if err := saveWarpPeerConfig(cfgPath, cfg); err != nil {
		t.Fatalf("saveWarpPeerConfig: %v", err)
	}
	ts := httptest.NewServer(newMCPServer(nil, cfgPath).handler())
	defer ts.Close()

	for _, c := range fixtures.Cases {
		if len(c.Servers) > 0 {
			applies := false
			for _, s := range c.Servers {
				applies = applies || s == "go"
			}
			if !applies {
				continue
			}
		}
		var body io.Reader
		if len(c.Request.Body) > 0 {
			body = bytes.NewReader(c.Request.Body)
		}
		req, err := http.NewRequest(c.Request.Method, ts.URL+c.Request.Path, body)
		if err != nil {
			t.Fatalf("%s: %v", c.Name, err)
		}
		req.Header.Set("Accept", "application/json")
		// The seed config sets a token, which every caller must then present (spec/mcp.md section 2).
		if tok := fixtures.SeedConfig["agent_remote_token"]; tok != "" && !c.NoToken {
			req.Header.Set("Authorization", "Bearer "+tok)
		}
		if body != nil {
			req.Header.Set("Content-Type", "application/json")
		}
		for k, v := range c.Request.Headers {
			req.Header.Set(k, v)
		}
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatalf("%s: %v", c.Name, err)
		}
		raw, _ := io.ReadAll(resp.Body)
		resp.Body.Close()

		var problems []string
		if resp.StatusCode != c.Expect.Status {
			problems = append(problems, fmt.Sprintf("status %d, expected %d", resp.StatusCode, c.Expect.Status))
		}
		for k, v := range c.Expect.Headers {
			if got := resp.Header.Get(k); got != v {
				problems = append(problems, fmt.Sprintf("header %s = %q, expected %q", k, got, v))
			}
		}
		var doc any
		if len(bytes.TrimSpace(raw)) > 0 {
			if err := json.Unmarshal(raw, &doc); err != nil {
				problems = append(problems, "body is not JSON")
			}
		}
		for path, want := range c.Expect.JSON {
			got, present := lookupPath(doc, path)
			if !matchExpected(got, present, want) {
				problems = append(problems, fmt.Sprintf("%s = %v (present %v), expected %v", path, got, present, want))
			}
		}
		if c.Expect.TextContains != "" && !strings.Contains(string(raw), c.Expect.TextContains) {
			problems = append(problems, fmt.Sprintf("body does not contain %q", c.Expect.TextContains))
		}
		if c.Expect.ToolsContract {
			tools, _ := lookupPath(doc, "result.tools")
			problems = append(problems, checkToolsContract(tools, contract)...)
		}
		if c.Expect.ResourcesContract {
			res, _ := lookupPath(doc, "result.resources")
			problems = append(problems, checkNamedList(res, "uri", contract.Resources, "resources")...)
		}
		if c.Expect.PromptsContract {
			prm, _ := lookupPath(doc, "result.prompts")
			problems = append(problems, checkNamedList(prm, "name", contract.Prompts, "prompts")...)
		}
		for _, p := range problems {
			t.Errorf("%s: %s", c.Name, p)
		}
	}
}
