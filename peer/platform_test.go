package main

import (
	"net"
	"sync"
	"testing"
	"time"
)

// fakePlatform records what the agent injects and keeps a simulated cursor that relative motion
// moves and the screen edges clamp, like a real pointer.
type fakePlatform struct {
	mu sync.Mutex
	st fakeState
}

// fakeState is what fakePlatform has recorded; snapshot returns a copy.
type fakeState struct {
	bounds   ScreenBounds
	x, y     int32
	keys     []fakeKey
	rel      [][2]int16
	btns     []fakeKey
	wheels   int
	released int
	leaves   int
	clip     string
	captures []uint8
	stopped  int
	toLocal  int
}

type fakeKey struct {
	code uint16
	down bool
}

var _ Platform = (*fakePlatform)(nil)

func newFakePlatform() *fakePlatform {
	return &fakePlatform{st: fakeState{bounds: ScreenBounds{X: 0, Y: 0, W: 1920, H: 1080}, x: 960, y: 540}}
}

func (f *fakePlatform) snapshot() fakeState {
	f.mu.Lock()
	defer f.mu.Unlock()
	s := f.st
	s.keys = append([]fakeKey(nil), f.st.keys...)
	s.rel = append([][2]int16(nil), f.st.rel...)
	s.btns = append([]fakeKey(nil), f.st.btns...)
	s.captures = append([]uint8(nil), f.st.captures...)
	return s
}

func (f *fakePlatform) OSCode() uint8 { return 3 }

func (f *fakePlatform) ScreenBounds() ScreenBounds {
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.st.bounds
}

func (f *fakePlatform) EdgeDisplaySize(edge uint8) (int32, int32) {
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.st.bounds.W, f.st.bounds.H
}

func (f *fakePlatform) CursorPos() (int32, int32, bool) {
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.st.x, f.st.y, true
}

func (f *fakePlatform) SetCursorPos(x, y int32) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.x, f.st.y = x, y
}

func (f *fakePlatform) InjectMouseRel(dx, dy int16) bool {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.rel = append(f.st.rel, [2]int16{dx, dy})
	b := f.st.bounds
	f.st.x = clampInt32(f.st.x+int32(dx), b.X, b.X+b.W-1)
	f.st.y = clampInt32(f.st.y+int32(dy), b.Y, b.Y+b.H-1)
	return true
}

func (f *fakePlatform) TrackMouseBtn(btn uint8, down bool) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.btns = append(f.st.btns, fakeKey{uint16(btn), down})
}

func (f *fakePlatform) InjectMouseWheel(dx, dy int16, flags uint8) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.wheels++
}

func (f *fakePlatform) InjectKey(hid uint16, down bool) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.keys = append(f.st.keys, fakeKey{hid, down})
}

func (f *fakePlatform) ReleaseAllInjected() {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.released++
}

func (f *fakePlatform) SetClipboardText(text string) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.clip = text
}

func (f *fakePlatform) ClipboardText() string {
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.st.clip
}

func (f *fakePlatform) StartHostCapture(edge uint8, cb hostEventHandler) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.captures = append(f.st.captures, edge)
}

func (f *fakePlatform) StopHostCapture() {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.stopped++
}

func (f *fakePlatform) HostReleaseToLocal(edge uint8, normPos uint16) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.toLocal++
}

func (f *fakePlatform) EntryInset() int32 { return 14 }

func (f *fakePlatform) ReturnPush() int32 { return 10 }

func (f *fakePlatform) VirtualGain(dx, dy int16, dtSec float64) float64 { return 1.0 }

func (f *fakePlatform) OnClientLeave() {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.st.leaves++
}

// testHost is the configured host peer of the client agents built by newTestClient; testOther is
// a second configured peer (another machine).
var (
	testHost  = &net.UDPAddr{IP: net.IPv4(192, 0, 2, 20), Port: DefaultPort}
	testOther = &net.UDPAddr{IP: net.IPv4(192, 0, 2, 30), Port: DefaultPort}
)

// newTestClient returns an unauthenticated client agent that accepts WKM1 from testHost and
// injects into a fakePlatform.
func newTestClient(t *testing.T) (*Agent, *fakePlatform) {
	t.Helper()
	fp := newFakePlatform()
	a := &Agent{endpoints: []PeerEndpoint{{Addr: testHost, Tag: TransportLAN}, {Addr: testOther, Tag: TransportLAN}}, plat: fp}
	a.setAllowedPeers(a.endpoints)
	a.role.Store(uint32(RoleClient))
	setPairingKey(nil)
	t.Cleanup(func() { setPairingKey(nil) })
	return a, fp
}

func mouseRelPacket(seq, session uint32, dx, dy int16) []byte {
	var buf [26]byte
	n := encodeMouseRel(buf[:], Header{MsgType: MsgMouseRel, Seq: seq, SessionID: session}, dx, dy, 0)
	return buf[:n]
}

func keyPacket(seq, session uint32, hid uint16, down bool) []byte {
	var buf [24]byte
	n := encodeKey(buf[:], Header{MsgType: MsgKey, Seq: seq, SessionID: session}, hid, down, 0)
	return buf[:n]
}

// backdateEntry moves the ENTER time back so the post-entry grace windows (80 ms spike filter,
// 100 ms bounce guard) are over.
func backdateEntry(a *Agent) {
	a.mu.Lock()
	a.enteredAt = time.Now().Add(-time.Second)
	a.mu.Unlock()
}

// ENG-11: handlePacket injects through the agent's Platform, so a test can observe it.
func TestEnterAndKeyGoThroughPlatform(t *testing.T) {
	a, fp := newTestClient(t)

	a.handlePacket(handoffEnter(1, 0xA1), testHost) // host's right edge -> our left edge
	if !a.isControlled() {
		t.Fatal("ENTER did not hand control to this client")
	}
	s := fp.snapshot()
	wantX, wantY := edgeEntryPoint(s.bounds, EdgeLeft, 32768, fp.EntryInset())
	if s.x != wantX || s.y != wantY {
		t.Fatalf("ENTER placed the cursor at (%d,%d), want (%d,%d)", s.x, s.y, wantX, wantY)
	}

	a.handlePacket(keyPacket(2, 0xA1, 0x04, true), testHost)
	a.handlePacket(keyPacket(3, 0xA1, 0x04, false), testHost)
	s = fp.snapshot()
	if len(s.keys) != 2 || s.keys[0] != (fakeKey{0x04, true}) || s.keys[1] != (fakeKey{0x04, false}) {
		t.Fatalf("injected keys = %v, want A down then up", s.keys)
	}

	// A key-down from another peer's session is not injected; a key-up still is, so nothing
	// sticks, and control stays with the host.
	a.handlePacket(keyPacket(4, 0xB2, 0x05, true), testOther)
	a.handlePacket(keyPacket(5, 0xB2, 0x05, false), testOther)
	s = fp.snapshot()
	if len(s.keys) != 3 || s.keys[2] != (fakeKey{0x05, false}) {
		t.Fatalf("foreign-session keys injected as %v, want only the key-up", s.keys[2:])
	}
	if !a.isControlled() {
		t.Fatal("another peer's packets ended the control session")
	}

	// A new session from the controlling host's own address means the host restarted while
	// controlling us: everything is released.
	released := s.released
	a.handlePacket(keyPacket(1, 0xC3, 0x06, true), testHost)
	s = fp.snapshot()
	if a.isControlled() || s.released <= released {
		t.Fatalf("host restart (new session from its address) did not release control (controlled=%v released=%d)", a.isControlled(), s.released)
	}
	if len(s.keys) != 3 {
		t.Fatalf("key-down from the restarted host's new session was injected before a new ENTER: %v", s.keys[3:])
	}
}

// ENG-11: LockToCurrent (Agent.locked) keeps host mode from starting a capture.
func TestLockToCurrentBlocksHostCapture(t *testing.T) {
	a, _ := newTestClient(t)
	a.role.Store(uint32(RoleHost))
	helloAck := handoffPacket(MsgHelloAck, 1, 0xA1, 12)
	helloAck[27] = helloFlags(true)
	a.handlePacket(helloAck, testHost)
	if !a.hostCanEnter(time.Now()) {
		t.Fatal("capture refused toward a live peer that accepts control")
	}
	a.locked.Store(true)
	if a.hostCanEnter(time.Now()) {
		t.Fatal("capture allowed while locked to this machine")
	}
	a.locked.Store(false)
	if !a.hostCanEnter(time.Now()) {
		t.Fatal("capture still refused after unlocking")
	}
}

// ENG-11: a MOUSE_REL from a session other than the controlling one is never injected.
func TestMouseRelFromForeignSessionDropped(t *testing.T) {
	a, fp := newTestClient(t)
	a.handlePacket(handoffEnter(1, 0xA1), testHost)
	backdateEntry(a)

	a.handlePacket(mouseRelPacket(2, 0xB2, 5, 5), testOther)
	if n := len(fp.snapshot().rel); n != 0 {
		t.Fatalf("MOUSE_REL from a foreign session was injected (%d moves)", n)
	}
	a.handlePacket(mouseRelPacket(3, 0xA1, 5, 5), testHost)
	if n := len(fp.snapshot().rel); n != 1 {
		t.Fatalf("MOUSE_REL from the controlling session injected %d moves, want 1", n)
	}
}

// COR-31: the MOUSE_REL sequence filter inside handlePacket drops duplicates and late datagrams,
// accepts the counter wrapping past 2^32 and resynchronises after a large jump back.
func TestHandlePacketMouseSeqFilter(t *testing.T) {
	a, fp := newTestClient(t)
	a.handlePacket(handoffEnter(1, 0xA1), testHost)
	backdateEntry(a)

	steps := []struct {
		seq    uint32
		inject bool
		why    string
	}{
		{^uint32(0) - 1, true, "first MOUSE_REL after ENTER"},
		{^uint32(0) - 1, false, "duplicate"},
		{^uint32(0) - 3, false, "late (older) datagram"},
		{^uint32(0), true, "next"},
		{0, true, "wraparound to 0"},
		{^uint32(0), false, "late datagram from before the wrap"},
		{2, true, "gap forward"},
		{^uint32(0) - mouseSeqResyncGap + 3, true, "jump back of mouseSeqResyncGap from 2: resync"},
	}
	want := 0
	for _, st := range steps {
		a.handlePacket(mouseRelPacket(st.seq, 0xA1, 1, 0), testHost)
		if st.inject {
			want++
		}
		if got := len(fp.snapshot().rel); got != want {
			t.Fatalf("seq %d (%s): %d moves injected, want %d", st.seq, st.why, got, want)
		}
	}
}

// HELLO advertises the display adjoining the crossing edge, picked like the desktop apps pick it
// (COR-32): a 2560x1440 primary with a 1920x1080 display to its right, bottom-aligned.
func TestOutermostOnEdge(t *testing.T) {
	primary := ScreenBounds{X: 0, Y: 0, W: 2560, H: 1440}
	right := ScreenBounds{X: 2560, Y: 360, W: 1920, H: 1080}
	rects := []ScreenBounds{primary, right}
	cases := []struct {
		edge uint8
		want ScreenBounds
	}{
		{EdgeLeft, primary},
		{EdgeRight, right},
		{EdgeTop, primary},
		{EdgeBottom, primary},
	}
	for _, c := range cases {
		got, ok := outermostOnEdge(rects, c.edge)
		if !ok || got != c.want {
			t.Errorf("edge %d: got %+v (ok=%v), want %+v", c.edge, got, ok, c.want)
		}
	}
	if _, ok := outermostOnEdge(rects, EdgeUnknown); ok {
		t.Error("EdgeUnknown picked a display; want the primary-display fallback")
	}
	if _, ok := outermostOnEdge(nil, EdgeLeft); ok {
		t.Error("no displays picked a display")
	}
}
