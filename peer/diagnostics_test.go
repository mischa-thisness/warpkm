package main

import (
	"os"
	"path/filepath"
	"testing"
)

// Diagnostics show the config path relative to the home directory so the OS user name is not
// returned to callers, and leave local interface addresses out unless asked for (SEC-25).
func TestDiagnosticsHideHomeAndInterfaces(t *testing.T) {
	home, err := os.UserHomeDir()
	if err != nil || home == "" {
		t.Skip("no home directory")
	}
	in := filepath.Join(home, "cfgdir", "config.json")
	want := "~" + string(os.PathSeparator) + filepath.Join("cfgdir", "config.json")
	if got := homeRelativePath(in); got != want {
		t.Fatalf("homeRelativePath(%q) = %q, want %q", in, got, want)
	}
	if got := homeRelativePath(home); got != "~" {
		t.Fatalf("homeRelativePath(home) = %q, want ~", got)
	}
	other := filepath.Join(string(os.PathSeparator)+"opt", "warpkm", "config.json")
	if got := homeRelativePath(other); got != other {
		t.Fatalf("homeRelativePath(%q) = %q, want it unchanged", other, got)
	}
	sibling := home + "-other" + string(os.PathSeparator) + "config.json"
	if got := homeRelativePath(sibling); got != sibling {
		t.Fatalf("homeRelativePath(%q) = %q, want it unchanged", sibling, got)
	}

	srv := newMCPServer(nil, in)
	diag := srv.buildDiagnostics(false)
	if ifaces, _ := diag["network_interfaces"].([]map[string]any); len(ifaces) != 0 {
		t.Fatalf("network_interfaces = %v, want none without include_network_interfaces", ifaces)
	}
	// COR-21/COR-25: diagnostics say whether this build injects input and what clipboard sync can do.
	if _, ok := diag["input_injection"].(bool); !ok {
		t.Fatalf("input_injection = %v, want a bool", diag["input_injection"])
	}
	clip, _ := diag["clipboard"].(map[string]any)
	if _, ok := clip["read"].(bool); !ok {
		t.Fatalf("clipboard = %v, want read/write booleans", diag["clipboard"])
	}
	if _, ok := clip["write"].(bool); !ok {
		t.Fatalf("clipboard = %v, want read/write booleans", diag["clipboard"])
	}
	cfg, _ := diag["config"].(map[string]any)
	if cfg["path"] != want {
		t.Fatalf("config.path = %v, want %q", cfg["path"], want)
	}
}
