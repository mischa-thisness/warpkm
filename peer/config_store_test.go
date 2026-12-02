package main

import (
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func readJSONObject(t *testing.T, path string) map[string]any {
	t.Helper()
	raw, err := os.ReadFile(path)
	if err != nil {
		t.Fatalf("read %s: %v", path, err)
	}
	var m map[string]any
	if err := json.Unmarshal(raw, &m); err != nil {
		t.Fatalf("parse %s: %v\n%s", path, err, raw)
	}
	return m
}

func TestConfigSaveKeepsUnknownKeysAndBacksUp(t *testing.T) {
	path := filepath.Join(t.TempDir(), "config.json")
	orig := `{
  "LanPeerIp": "192.0.2.10",
  "Bindings": {"LeftCtrl": "LeftCmd"},
  "FutureKey": [1, 2, 3],
  "role": "client"
}`
	if err := os.WriteFile(path, []byte(orig), 0600); err != nil {
		t.Fatal(err)
	}
	cfg, warn, err := loadWarpPeerConfigErr(path)
	if err != nil || len(warn) != 0 {
		t.Fatalf("load: err=%v warn=%v", err, warn)
	}
	if cfg.Role != "Client" || cfg.LanPeerIP != "192.0.2.10" {
		t.Fatalf("loaded Role=%q LanPeerIp=%q", cfg.Role, cfg.LanPeerIP)
	}
	cfg.TailscalePeerIP = "100.64.0.10"
	if err := saveWarpPeerConfig(path, cfg); err != nil {
		t.Fatalf("save: %v", err)
	}
	got := readJSONObject(t, path)
	if b, ok := got["Bindings"].(map[string]any); !ok || b["LeftCtrl"] != "LeftCmd" {
		t.Fatalf("Bindings not kept: %v", got["Bindings"])
	}
	if f, ok := got["FutureKey"].([]any); !ok || len(f) != 3 {
		t.Fatalf("FutureKey not kept: %v", got["FutureKey"])
	}
	if got["TailscalePeerIp"] != "100.64.0.10" || got["Role"] != "Client" {
		t.Fatalf("changed keys not written: %v", got)
	}
	if _, dup := got["role"]; dup {
		t.Fatalf("lower-case duplicate of Role left behind")
	}
	if got["config_version"] != float64(configVersion) {
		t.Fatalf("config_version = %v", got["config_version"])
	}
	bak, err := os.ReadFile(path + ".bak")
	if err != nil || string(bak) != orig {
		t.Fatalf("config.json.bak should hold the previous file: %v %q", err, bak)
	}
	if _, err := os.Stat(path + ".lock"); !os.IsNotExist(err) {
		t.Fatalf("lock file left behind: %v", err)
	}
}

func TestConfigNeverOverwritesUnreadableFile(t *testing.T) {
	path := filepath.Join(t.TempDir(), "config.json")
	for _, broken := range []string{
		`{"LanPeerIp": "192.0.2.10",}`,
		`["not", "an", "object"]`,
		`{"PollingRateHz": "fast"}`,
	} {
		if err := os.WriteFile(path, []byte(broken), 0600); err != nil {
			t.Fatal(err)
		}
		if _, _, err := loadWarpPeerConfigErr(path); err == nil {
			t.Fatalf("load of %q should fail", broken)
		}
		cfg := loadWarpPeerConfig(path)
		if cfg.LanPeerIP != "" {
			t.Fatalf("defaults expected for %q, got LanPeerIp=%q", broken, cfg.LanPeerIP)
		}
		err := saveWarpPeerConfig(path, cfg)
		if !errors.Is(err, errConfigUnreadable) {
			t.Fatalf("save over %q: want errConfigUnreadable, got %v", broken, err)
		}
		if raw, _ := os.ReadFile(path); string(raw) != broken {
			t.Fatalf("file changed: %q", raw)
		}
	}

	srv := newMCPServer(nil, path)
	ok, res := srv.executeTool("warp_peers_config", map[string]any{"action": "set_routes", "peer": "primary", "lan_ip": "192.0.2.99"})
	if ok || res["error"] != "config_unreadable" {
		t.Fatalf("tool over unreadable config: ok=%v res=%v", ok, res)
	}
}

func TestConfigUnknownEnumsFallBackPerKey(t *testing.T) {
	path := filepath.Join(t.TempDir(), "config.json")
	raw := `{"Transport": "usbhid", "CrossingEdge": "Off", "PixelEdge": "sideways", "Role": "dual",
"ExtraPeers": [{"Id": "x", "Edge": "LEFT"}, {"Id": "y", "Edge": "middle"}], "LanPeerIp": "192.0.2.10", "config_version": 9}`
	if err := os.WriteFile(path, []byte(raw), 0600); err != nil {
		t.Fatal(err)
	}
	cfg, warn, err := loadWarpPeerConfigErr(path)
	if err != nil {
		t.Fatalf("unknown enum values must not make the file unreadable: %v", err)
	}
	if cfg.Transport != "UsbHid" || cfg.Role != "Dual" || cfg.CrossingEdge != "Right" || cfg.PixelEdge != "Bottom" {
		t.Fatalf("enums: %+v", cfg)
	}
	if cfg.ExtraPeers[0].Edge != "left" || cfg.ExtraPeers[1].Edge != "off" {
		t.Fatalf("extra peer edges: %+v", cfg.ExtraPeers)
	}
	if cfg.LanPeerIP != "192.0.2.10" {
		t.Fatalf("other keys must still load")
	}
	joined := strings.Join(warn, "|")
	for _, want := range []string{"CrossingEdge", "PixelEdge", "ExtraPeers[1].Edge", "config_version 9"} {
		if !strings.Contains(joined, want) {
			t.Fatalf("warning for %s missing: %v", want, warn)
		}
	}
}

func TestConfigToolsRejectValuesOutsideSchema(t *testing.T) {
	path := filepath.Join(t.TempDir(), "config.json")
	if err := saveWarpPeerConfig(path, defaultWarpPeerConfig()); err != nil {
		t.Fatal(err)
	}
	before, _ := os.ReadFile(path)
	srv := newMCPServer(nil, path)
	cases := []struct {
		tool string
		args map[string]any
		want string
	}{
		{"warp_preferences", map[string]any{"action": "set", "transport": "wifi"}, "invalid_transport"},
		{"warp_preferences", map[string]any{"action": "set", "role": "boss"}, "invalid_role"},
		{"warp_control", map[string]any{"action": "reconnect", "transport": "carrier-pigeon"}, "invalid_transport"},
		{"warp_peers_config", map[string]any{"action": "set_edge_layout", "peer": "primary", "edge": "off"}, "invalid_edge"},
		{"warp_peers_config", map[string]any{"action": "set_edge_layout", "peer": "pixel", "edge": "diagonal"}, "invalid_edge"},
	}
	for _, c := range cases {
		ok, res := srv.executeTool(c.tool, c.args)
		if ok || res["error"] != c.want {
			t.Fatalf("%s %v: ok=%v res=%v, want %s", c.tool, c.args, ok, res, c.want)
		}
	}
	if after, _ := os.ReadFile(path); string(after) != string(before) {
		t.Fatalf("rejected tool calls changed config.json")
	}

	if ok, res := srv.executeTool("warp_preferences", map[string]any{"action": "set", "transport": "ts", "role": "HOST"}); !ok {
		t.Fatalf("valid preferences rejected: %v", res)
	}
	if ok, res := srv.executeTool("warp_peers_config", map[string]any{"action": "set_edge_layout", "peer": "pixel", "edge": "off"}); !ok {
		t.Fatalf("pixel edge off rejected: %v", res)
	}
	got := readJSONObject(t, path)
	if got["Transport"] != "Tailscale" || got["Role"] != "Host" || got["PixelEdge"] != "Off" {
		t.Fatalf("canonical spellings not written: Transport=%v Role=%v PixelEdge=%v", got["Transport"], got["Role"], got["PixelEdge"])
	}
}

func TestConfigLockWaitsAndBreaksStaleLocks(t *testing.T) {
	path := filepath.Join(t.TempDir(), "config.json")
	lock := path + ".lock"
	if err := os.WriteFile(lock, []byte("1\n"), 0600); err != nil {
		t.Fatal(err)
	}
	start := time.Now()
	if err := saveWarpPeerConfig(path, defaultWarpPeerConfig()); err == nil {
		t.Fatalf("save should fail while another writer holds the lock")
	}
	if time.Since(start) < configLockWait {
		t.Fatalf("save gave up before the lock wait")
	}
	old := time.Now().Add(-2 * configLockStale)
	if err := os.Chtimes(lock, old, old); err != nil {
		t.Fatal(err)
	}
	if err := saveWarpPeerConfig(path, defaultWarpPeerConfig()); err != nil {
		t.Fatalf("stale lock should be broken: %v", err)
	}
}
