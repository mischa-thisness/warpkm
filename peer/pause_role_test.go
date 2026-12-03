package main

import (
	"path/filepath"
	"testing"
)

// COR-15: pausing ends a host-mode capture at once, not only the next crossing.
func TestSetPausedEndsHostCapture(t *testing.T) {
	a, fp := newTestClient(t)
	a.role.Store(uint32(RoleHost))
	a.mu.Lock()
	a.activePeer = testHost
	a.hostCapturing = true
	a.mu.Unlock()

	a.setPaused(true)
	a.mu.Lock()
	capturing := a.hostCapturing
	a.mu.Unlock()
	if capturing || fp.snapshot().toLocal != 1 || !a.paused.Load() {
		t.Fatalf("after pause: capturing=%v toLocal=%d paused=%v, want false, 1, true", capturing, fp.snapshot().toLocal, a.paused.Load())
	}
}

// COR-15: pausing while a host controls this peer hands control back at once.
func TestSetPausedHandsBackControl(t *testing.T) {
	a, fp := newTestClient(t)
	a.handlePacket(handoffEnter(1, 0xA1), testHost)
	if !a.isControlled() {
		t.Fatal("ENTER did not hand control to this client")
	}
	a.setPaused(true)
	if a.isControlled() || fp.snapshot().leaves != 1 {
		t.Fatalf("after pause: controlled=%v leaves=%d, want false and 1", a.isControlled(), fp.snapshot().leaves)
	}
}

// COR-15: a role set through the MCP tools installs or removes the host hooks; Dual keeps the role.
func TestApplyConfiguredRoleStartsAndStopsHostMode(t *testing.T) {
	a, fp := newTestClient(t)
	if got := a.applyConfiguredRole("Host", "Left"); got != "host" {
		t.Fatalf("role after Host = %q", got)
	}
	if s := fp.snapshot(); len(s.captures) != 1 || s.captures[0] != EdgeLeft {
		t.Fatalf("host capture edges = %v, want [left]", s.captures)
	}
	if got := a.applyConfiguredRole("Dual", "Left"); got != "host" || len(fp.snapshot().captures) != 1 {
		t.Fatalf("Dual changed the daemon: role %q, captures %v", got, fp.snapshot().captures)
	}
	if got := a.applyConfiguredRole("Client", "Left"); got != "client" || fp.snapshot().stopped != 1 {
		t.Fatalf("role after Client = %q, StopHostCapture calls = %d, want client and 1", got, fp.snapshot().stopped)
	}
}

// COR-15: warp_control pause reaches the daemon and status reports the daemon's state.
func TestMCPPauseReachesAgent(t *testing.T) {
	a, _ := newTestClient(t)
	cfgPath := filepath.Join(t.TempDir(), "config.json")
	if err := saveWarpPeerConfig(cfgPath, defaultWarpPeerConfig()); err != nil {
		t.Fatalf("saveWarpPeerConfig: %v", err)
	}
	srv := newMCPServer(a, cfgPath)
	if ok, res := srv.executeTool("warp_control", map[string]any{"action": "pause"}); !ok {
		t.Fatalf("pause = %v", res)
	}
	if !a.paused.Load() || srv.buildStatus()["paused"] != true {
		t.Fatalf("pause did not reach the agent (paused=%v)", a.paused.Load())
	}
	a.paused.Store(false) // e.g. resumed by something else: status follows the daemon, not the file
	if srv.buildStatus()["paused"] != false {
		t.Fatal("status reports the file's pause instead of the daemon's state")
	}
}
