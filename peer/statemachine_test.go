package main

import (
	"testing"
	"time"
)

// ENG-2: tests of the client and host state machine in handlePacket, run against a fakePlatform.

// The controlling host's silence beyond controlHeartbeatTimeout ends the session and releases
// every injected key and button; shorter silence does not.
func TestHeartbeatTimeoutReleasesControl(t *testing.T) {
	a, fp := newTestClient(t)
	a.handlePacket(handoffEnter(1, 0xA1), testHost)
	start := time.Now()

	a.controlWatchdog(start.Add(controlHeartbeatTimeout - 500*time.Millisecond))
	if !a.isControlled() {
		t.Fatal("control released before the heartbeat timeout")
	}
	if fp.snapshot().released != 0 {
		t.Fatal("keys released while the host was still heard")
	}

	a.controlWatchdog(start.Add(controlHeartbeatTimeout + time.Second))
	s := fp.snapshot()
	if a.isControlled() {
		t.Fatal("control kept after the controlling host went silent")
	}
	if s.released != 1 || s.leaves != 1 {
		t.Fatalf("heartbeat timeout released %d times and ran the leave hook %d times, want 1 and 1", s.released, s.leaves)
	}

	// Once released, a later MOUSE_REL from the old session is not injected.
	backdateEntry(a)
	a.handlePacket(mouseRelPacket(2, 0xA1, 3, 3), testHost)
	if n := len(fp.snapshot().rel); n != 0 {
		t.Fatalf("MOUSE_REL injected after the heartbeat timeout (%d moves)", n)
	}
}

// Pausing while controlled hands control back on the next watchdog tick.
func TestPauseWhileControlledHandsBack(t *testing.T) {
	a, fp := newTestClient(t)
	a.handlePacket(handoffEnter(1, 0xA1), testHost)
	a.paused.Store(true)
	a.controlWatchdog(time.Now())
	if a.isControlled() {
		t.Fatal("a paused client kept control")
	}
	if s := fp.snapshot(); s.released != 1 || s.leaves != 1 {
		t.Fatalf("pause released %d times and ran the leave hook %d times, want 1 and 1", s.released, s.leaves)
	}
}

// Pushing past the return edge hands control back only once the push adds up to ReturnPush.
func TestLeaveAfterReturnEdgePushAccumulates(t *testing.T) {
	a, fp := newTestClient(t)
	a.handlePacket(handoffEnter(1, 0xA1), testHost) // enters on our left edge, which is the way back
	backdateEntry(a)
	if x := fp.snapshot().x; x != fp.EntryInset() {
		t.Fatalf("entry x = %d, want the inset %d", x, fp.EntryInset())
	}

	a.handlePacket(mouseRelPacket(2, 0xA1, -10, 0), testHost) // to x=4: not at the edge yet
	a.handlePacket(mouseRelPacket(3, 0xA1, -6, 0), testHost)  // to x=0 (clamped): push 6 so far
	if !a.isControlled() {
		t.Fatal("control handed back before the push reached ReturnPush")
	}
	a.handlePacket(mouseRelPacket(4, 0xA1, -6, 0), testHost) // pinned at x=0: push adds up to 12
	if a.isControlled() {
		t.Fatal("control not handed back after pushing past the return edge")
	}
	if s := fp.snapshot(); s.released != 1 || s.leaves != 1 {
		t.Fatalf("LEAVE released %d times and ran the leave hook %d times, want 1 and 1", s.released, s.leaves)
	}

	// Moving along the edge (not into it) never hands back.
	b, _ := newTestClient(t)
	b.handlePacket(handoffEnter(1, 0xA1), testHost)
	backdateEntry(b)
	for seq := uint32(2); seq < 20; seq++ {
		b.handlePacket(mouseRelPacket(seq, 0xA1, 0, 5), testHost)
	}
	if !b.isControlled() {
		t.Fatal("moving parallel to the return edge handed control back")
	}
}

// An authenticated ROLE_SYNC from an opted-in daemon switches it into host mode (starting the
// capture on the configured edge) and back to client mode (stopping it).
func TestRoleSyncSwitchesRole(t *testing.T) {
	key, _ := vectorKeyAndPacket()
	a, fp := newTestClient(t)
	a.allowRemoteRole = true
	setPairingKey(key)
	roleSync := func(seq uint32, role, edge uint8) []byte {
		buf := handoffPacket(MsgRoleSync, seq, 0xA1, 2)
		buf[20], buf[21] = role, edge
		return sealPacket(buf, key, time.Now().UnixMilli())
	}

	a.handlePacket(roleSync(1, RoleHost, EdgeTop), testHost)
	if a.role.Load() != uint32(RoleHost) {
		t.Fatal("ROLE_SYNC did not switch the daemon to host mode")
	}
	if s := fp.snapshot(); len(s.captures) != 1 || s.captures[0] != EdgeTop {
		t.Fatalf("host capture started on edges %v, want [%d]", s.captures, EdgeTop)
	}

	a.handlePacket(roleSync(2, RoleClient, EdgeTop), testHost)
	if a.role.Load() != uint32(RoleClient) {
		t.Fatal("ROLE_SYNC did not switch the daemon back to client mode")
	}
	if s := fp.snapshot(); s.stopped != 1 {
		t.Fatalf("host capture stopped %d times, want 1", s.stopped)
	}

	// A replayed ROLE_SYNC (same session and seq) is not applied again.
	replay := roleSync(1, RoleHost, EdgeTop)
	a.handlePacket(replay, testHost)
	if a.role.Load() != uint32(RoleClient) {
		t.Fatal("a replayed ROLE_SYNC switched the role")
	}
}

// ROLE_SYNC to Dual (2), which the desktop apps send in Dual mode, leaves the Go peer in its
// current role instead of storing an undefined one (COR-27).
func TestRoleSyncDualKeepsCurrentRole(t *testing.T) {
	key, _ := vectorKeyAndPacket()
	a, fp := newTestClient(t)
	a.allowRemoteRole = true
	setPairingKey(key)
	roleSync := func(seq uint32, role, edge uint8) []byte {
		buf := handoffPacket(MsgRoleSync, seq, 0xA1, 2)
		buf[20], buf[21] = role, edge
		return sealPacket(buf, key, time.Now().UnixMilli())
	}

	a.handlePacket(roleSync(1, RoleDual, EdgeLeft), testHost)
	if a.role.Load() != uint32(RoleClient) {
		t.Fatalf("ROLE_SYNC Dual set role %d, want client", a.role.Load())
	}

	a.handlePacket(roleSync(2, RoleHost, EdgeLeft), testHost)
	a.handlePacket(roleSync(3, RoleDual, EdgeLeft), testHost)
	if a.role.Load() != uint32(RoleHost) {
		t.Fatalf("ROLE_SYNC Dual set role %d, want host", a.role.Load())
	}
	if s := fp.snapshot(); s.stopped != 0 {
		t.Fatalf("ROLE_SYNC Dual stopped host capture %d times, want 0", s.stopped)
	}
}
