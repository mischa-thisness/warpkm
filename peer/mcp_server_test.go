package main

import (
	"bytes"
	"encoding/binary"
	"encoding/json"
	"net"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestMCPHandshakeToolsResourcesPromptsAndGuardrails(t *testing.T) {
	cfgPath := filepath.Join(t.TempDir(), "config.json")
	cfg := defaultWarpPeerConfig()
	cfg.AgentRemoteToken = "super-secret-token"
	cfg.PairingSecret = strings.Repeat("ab", 32)
	if err := saveWarpPeerConfig(cfgPath, cfg); err != nil {
		t.Fatalf("saveWarpPeerConfig: %v", err)
	}

	srv := newMCPServer(nil, cfgPath)
	ts := httptest.NewServer(srv.handler())
	defer ts.Close()
	// A token is configured, so every request (loopback too) must carry it (spec/mcp.md section 2).
	client := &http.Client{Transport: bearerTransport{token: cfg.AgentRemoteToken}}

	// 0. Loopback without the token is refused once a token is configured (403 token_required)
	respNoTok, err := http.Get(ts.URL + "/api/v1/status")
	if err != nil {
		t.Fatalf("no-token request: %v", err)
	}
	var noTok map[string]any
	_ = json.NewDecoder(respNoTok.Body).Decode(&noTok)
	respNoTok.Body.Close()
	if respNoTok.StatusCode != http.StatusForbidden || noTok["error"] != "token_required" {
		t.Fatalf("loopback without token = %d %v, want 403 token_required", respNoTok.StatusCode, noTok)
	}

	// 1. Browser Origin CSRF block (403)
	req, _ := http.NewRequest(http.MethodGet, ts.URL+"/api/v1/status", nil)
	req.Header.Set("Origin", "https://evil.example")
	resp, err := client.Do(req)
	if err != nil {
		t.Fatalf("origin request: %v", err)
	}
	resp.Body.Close()
	if resp.StatusCode != http.StatusForbidden {
		t.Fatalf("Origin header expected 403, got %d", resp.StatusCode)
	}

	// 2. Wrong Bearer token rejected on loopback when token configured (403)
	reqBadTok, _ := http.NewRequest(http.MethodGet, ts.URL+"/api/v1/status", nil)
	reqBadTok.Header.Set("Authorization", "Bearer wrong-token")
	respBadTok, err := client.Do(reqBadTok)
	if err != nil {
		t.Fatalf("bad token request: %v", err)
	}
	respBadTok.Body.Close()
	if respBadTok.StatusCode != http.StatusForbidden {
		t.Fatalf("wrong Bearer token expected 403, got %d", respBadTok.StatusCode)
	}

	// 3. Discovery endpoints + Cache-Control: no-store
	for _, p := range []string{"/openapi.json", "/.well-known/agent.json", "/api/v1/status", "/api/v1/config"} {
		r, err := client.Get(ts.URL + p)
		if err != nil {
			t.Fatalf("GET %s: %v", p, err)
		}
		if r.StatusCode != http.StatusOK {
			t.Fatalf("GET %s status = %d", p, r.StatusCode)
		}
		if cc := r.Header.Get("Cache-Control"); cc != "no-store" {
			t.Fatalf("GET %s Cache-Control = %q, want no-store", p, cc)
		}
		if p == "/api/v1/config" {
			var c map[string]any
			_ = json.NewDecoder(r.Body).Decode(&c)
			if c["agent_remote_token"] != "***REDACTED***" {
				t.Fatalf("expected agent_remote_token redacted, got %v", c["agent_remote_token"])
			}
			if c["PairingSecret"] != "***REDACTED***" {
				t.Fatalf("expected PairingSecret redacted, got %v", c["PairingSecret"])
			}
		}
		r.Body.Close()
	}

	postRPC := func(payload map[string]any) map[string]any {
		raw, _ := json.Marshal(payload)
		r, err := client.Post(ts.URL+"/mcp", "application/json", bytes.NewReader(raw))
		if err != nil {
			t.Fatalf("POST /mcp: %v", err)
		}
		defer r.Body.Close()
		var out map[string]any
		_ = json.NewDecoder(r.Body).Decode(&out)
		return out
	}

	// 4. MCP initialize, tools/list (10), resources/list (4), prompts/list (3)
	initResp := postRPC(map[string]any{"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": map[string]any{"protocolVersion": "2026-01-26"}})
	res := initResp["result"].(map[string]any)
	if res["protocolVersion"] != "2026-01-26" {
		t.Fatalf("protocolVersion = %v", res["protocolVersion"])
	}

	toolsResp := postRPC(map[string]any{"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": map[string]any{}})
	tools := toolsResp["result"].(map[string]any)["tools"].([]any)
	if len(tools) != 10 {
		t.Fatalf("tools count = %d, want 10", len(tools))
	}

	resList := postRPC(map[string]any{"jsonrpc": "2.0", "id": 3, "method": "resources/list", "params": map[string]any{}})
	if len(resList["result"].(map[string]any)["resources"].([]any)) != 4 {
		t.Fatalf("expected 4 resources")
	}

	prmList := postRPC(map[string]any{"jsonrpc": "2.0", "id": 4, "method": "prompts/list", "params": map[string]any{}})
	if len(prmList["result"].(map[string]any)["prompts"].([]any)) != 3 {
		t.Fatalf("expected 3 prompts")
	}

	// 5. warp_send_input blocked by default even with confirm=true
	injBlocked := postRPC(map[string]any{
		"jsonrpc": "2.0", "id": 5, "method": "tools/call",
		"params": map[string]any{
			"name":      "warp_send_input",
			"arguments": map[string]any{"target": "primary", "action": "key_chord", "keys": []string{"a"}, "confirm": true},
		},
	})
	if injBlocked["result"].(map[string]any)["isError"] != true {
		t.Fatalf("expected warp_send_input blocked when agent_allow_input_injection=false")
	}

	// 6. Real WKM1 UDP ping/pong probe test against local ephemeral loopback socket
	udpConn, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: 0})
	if err != nil {
		t.Fatalf("ListenUDP: %v", err)
	}
	defer udpConn.Close()
	udpPort := udpConn.LocalAddr().(*net.UDPAddr).Port
	go func() {
		var rx [64]byte
		var tx [36]byte
		for {
			_ = udpConn.SetReadDeadline(time.Now().Add(2 * time.Second))
			n, src, err := udpConn.ReadFromUDP(rx[:])
			if err != nil {
				return
			}
			if h, err := decodeHeader(rx[:n]); err == nil && h.MsgType == MsgPing && n >= 32 {
				benchID := binary.LittleEndian.Uint32(rx[20:24])
				sendNs := binary.LittleEndian.Uint64(rx[24:32])
				pn := encodePong(tx[:], Header{MsgType: MsgPong, Seq: h.Seq, TimestampNs: uint64(time.Now().UnixNano()), SessionID: 7}, benchID, sendNs, 12)
				_, _ = udpConn.WriteToUDP(tx[:pn], src)
			}
		}
	}()

	probe := probeUDPRoute("lan", "127.0.0.1", udpPort, 2, 400)
	if !probe.Reachable || probe.Received != 2 || probe.P50Ms == nil {
		t.Fatalf("expected reachable loopback WKM1 pong, got %+v", probe)
	}

	// 7. Kill switch (agent_mcp_enabled=false -> 503 on /mcp)
	postRPC(map[string]any{
		"jsonrpc": "2.0", "id": 6, "method": "tools/call",
		"params": map[string]any{"name": "warp_preferences", "arguments": map[string]any{"action": "set", "agent_mcp_enabled": false}},
	})
	r503, err := client.Get(ts.URL + "/api/v1/status")
	if err != nil {
		t.Fatalf("kill switch check: %v", err)
	}
	r503.Body.Close()
	if r503.StatusCode != http.StatusServiceUnavailable {
		t.Fatalf("expected 503 when agent_mcp_enabled=false, got %d", r503.StatusCode)
	}
}

// bearerTransport adds the configured token to requests that do not set Authorization themselves.
type bearerTransport struct{ token string }

func (b bearerTransport) RoundTrip(r *http.Request) (*http.Response, error) {
	if r.Header.Get("Authorization") == "" {
		r = r.Clone(r.Context())
		r.Header.Set("Authorization", "Bearer "+b.token)
	}
	return http.DefaultTransport.RoundTrip(r)
}

func TestWarpControlStartAndroidPeerIsUnsupported(t *testing.T) {
	cfgPath := filepath.Join(t.TempDir(), "config.json")
	if err := saveWarpPeerConfig(cfgPath, defaultWarpPeerConfig()); err != nil {
		t.Fatalf("saveWarpPeerConfig: %v", err)
	}
	srv := newMCPServer(nil, cfgPath)
	ok, out := srv.executeTool("warp_control", map[string]any{"action": "start_android_peer", "role": "host"})
	if ok || out["error"] != "unsupported_on_this_server" {
		t.Fatalf("start_android_peer = (%v, %v), want unsupported_on_this_server", ok, out)
	}
	if got := loadWarpPeerConfig(cfgPath).Role; strings.EqualFold(got, "host") {
		t.Fatalf("refused action still applied role %q", got)
	}
}

func TestPreferencesCannotTurnGuardrailFlagsOn(t *testing.T) {
	cfgPath := filepath.Join(t.TempDir(), "config.json")
	if err := saveWarpPeerConfig(cfgPath, defaultWarpPeerConfig()); err != nil {
		t.Fatalf("saveWarpPeerConfig: %v", err)
	}
	srv := newMCPServer(nil, cfgPath)
	for _, args := range []map[string]any{
		{"action": "set", "agent_allow_input_injection": true, "barrier_ms": 7},
		{"action": "set", "agent_allow_input_injection": "true"},
		{"action": "set", "agent_mcp_enabled": true},
	} {
		ok, out := srv.executeTool("warp_preferences", args)
		if ok || out["error"] != "file_only_setting" {
			t.Fatalf("warp_preferences(%v) = (%v, %v), want file_only_setting", args, ok, out)
		}
	}
	cfg := loadWarpPeerConfig(cfgPath)
	if cfg.AgentAllowInputInjection || cfg.BarrierMs == 7 {
		t.Fatalf("refused call still changed config.json: injection=%v barrier_ms=%d", cfg.AgentAllowInputInjection, cfg.BarrierMs)
	}

	// Lowering a flag stays possible (the kill switch).
	if ok, out := srv.executeTool("warp_preferences", map[string]any{"action": "set", "agent_mcp_enabled": false}); !ok {
		t.Fatalf("agent_mcp_enabled=false refused: %v", out)
	}
	if loadWarpPeerConfig(cfgPath).mcpEnabled() {
		t.Fatalf("agent_mcp_enabled=false was not saved")
	}
}

func TestAuthFailureLockout(t *testing.T) {
	var l authFailureLimiter
	now := time.Unix(1_700_000_000, 0)
	for i := 0; i < authFailLimit; i++ {
		if l.blocked("192.0.2.7", now) {
			t.Fatalf("blocked after %d failures, limit is %d", i, authFailLimit)
		}
		l.fail("192.0.2.7", now)
	}
	if !l.blocked("192.0.2.7", now.Add(time.Second)) {
		t.Fatalf("not blocked after %d failures", authFailLimit)
	}
	if l.blocked("192.0.2.8", now) {
		t.Fatalf("another address was blocked too")
	}
	if l.blocked("192.0.2.7", now.Add(authFailWindow)) {
		t.Fatalf("still blocked after the window ended")
	}
}

func TestRemoteBindNeedsALongToken(t *testing.T) {
	if remoteBindRefusal("") == "" || remoteBindRefusal(strings.Repeat("x", minRemoteTokenLength-1)) == "" {
		t.Fatalf("a missing or short token allowed a remote bind")
	}
	if why := remoteBindRefusal(strings.Repeat("x", minRemoteTokenLength)); why != "" {
		t.Fatalf("a %d-character token was refused: %s", minRemoteTokenLength, why)
	}
	for host, want := range map[string]bool{"127.0.0.1": true, "localhost": true, "::1": true, "[::1]": true, "0.0.0.0": false, "192.0.2.7": false} {
		if got := isLoopbackBindHost(host); got != want {
			t.Fatalf("isLoopbackBindHost(%q) = %v, want %v", host, got, want)
		}
	}
}

func TestHostHeaderAllowlist(t *testing.T) {
	for host, want := range map[string]bool{
		"":                     true,
		"127.0.0.1:18433":      true,
		"127.0.0.1":            true,
		"localhost:18433":      true,
		"LOCALHOST.:18433":     true,
		"[::1]:18433":          true,
		"::1":                  true,
		"rebind.example:18433": false,
		"rebind.example":       false,
		"192.0.2.7:18433":      false,
		"localhost.example":    false,
		"127.0.0.1.example:80": false,
	} {
		if got := hostHeaderAllowed(host); got != want {
			t.Errorf("hostHeaderAllowed(%q) = %v, want %v", host, got, want)
		}
	}
}

func TestRebindingHostIsRefusedWithoutAToken(t *testing.T) {
	cfgPath := filepath.Join(t.TempDir(), "config.json")
	if err := saveWarpPeerConfig(cfgPath, defaultWarpPeerConfig()); err != nil {
		t.Fatalf("saveWarpPeerConfig: %v", err)
	}
	ts := httptest.NewServer(newMCPServer(nil, cfgPath).handler())
	defer ts.Close()
	for host, want := range map[string]int{"rebind.example:18433": http.StatusForbidden, "": http.StatusOK} {
		req, _ := http.NewRequest(http.MethodGet, ts.URL+"/api/v1/status", nil)
		if host != "" {
			req.Host = host
		}
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatalf("GET with Host %q: %v", host, err)
		}
		resp.Body.Close()
		if resp.StatusCode != want {
			t.Fatalf("GET with Host %q = %d, want %d", host, resp.StatusCode, want)
		}
	}
}
