package main

import (
	"os"
	"path/filepath"
	"testing"
)

func TestNormalizePeerIP(t *testing.T) {
	good := []struct{ in, want string }{
		{"192.0.2.10", "192.0.2.10"},
		{"  198.51.100.7 ", "198.51.100.7"},
		{"2001:DB8::1", "2001:db8::1"},
		{"", ""},
		{"   ", ""},
	}
	for _, c := range good {
		got, ok := normalizePeerIP(c.in)
		if !ok || got != c.want {
			t.Errorf("normalizePeerIP(%q) = (%q, %v), want (%q, true)", c.in, got, ok, c.want)
		}
	}
	bad := []string{
		"192.0.2.10'; reboot; echo '", "192.0.2.10\" & calc & \"", "192.0.2.10;id", "$(id)",
		"192.0.2.10 192.0.2.11", "phone.local", "010.0.0.1", "1", "192.0.2", "256.1.1.1", "fe80::1%12",
	}
	for _, in := range bad {
		if got, ok := normalizePeerIP(in); ok {
			t.Errorf("normalizePeerIP(%q) = (%q, true), want refusal", in, got)
		}
	}
}

func TestPeersConfigRefusesNonIPRoutes(t *testing.T) {
	path := filepath.Join(t.TempDir(), "config.json")
	srv := newMCPServer(nil, path)
	for _, field := range []string{"usb4_ip", "lan_ip", "tailscale_ip"} {
		ok, res := srv.executeTool("warp_peers_config", map[string]any{"action": "set_routes", "peer": "pixel", field: "192.0.2.10';id;'"})
		if ok || res["error"] != "invalid_ip" {
			t.Fatalf("%s with shell text = (%v, %v), want invalid_ip", field, ok, res)
		}
	}
	if _, err := os.Stat(path); !os.IsNotExist(err) {
		t.Fatalf("a refused route was saved: stat err = %v", err)
	}
	ok, res := srv.executeTool("warp_peers_config", map[string]any{"action": "set_routes", "peer": "pixel", "lan_ip": " 192.0.2.10 "})
	if !ok {
		t.Fatalf("valid route refused: %v", res)
	}
	if cfg := loadWarpPeerConfig(path); cfg.PixelLanIP != "192.0.2.10" {
		t.Fatalf("PixelLanIp = %q, want 192.0.2.10", cfg.PixelLanIP)
	}
}
