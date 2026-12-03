package main

import (
	"net"
	"path/filepath"
	"sync"
	"testing"
	"time"
)

// fakeControlPeer is a WKM1 client on loopback that answers HELLO with HELLO_ACK and, when ack is
// set, ENTER with ENTER_ACK, and records every datagram it receives.
type fakeControlPeer struct {
	conn *net.UDPConn
	ack  bool

	mu  sync.Mutex
	got []fakeRx
}

type fakeRx struct {
	h   Header
	src string
}

func newFakeControlPeer(t *testing.T, ack bool) *fakeControlPeer {
	t.Helper()
	conn, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: 0})
	if err != nil {
		t.Fatalf("listen: %v", err)
	}
	p := &fakeControlPeer{conn: conn, ack: ack}
	go func() {
		buf := make([]byte, 2048)
		for {
			n, src, err := conn.ReadFromUDP(buf)
			if err != nil {
				return
			}
			h, err := decodeHeader(buf[:n])
			if err != nil {
				continue
			}
			p.mu.Lock()
			p.got = append(p.got, fakeRx{h: h, src: src.String()})
			p.mu.Unlock()
			switch {
			case h.MsgType == MsgHello:
				var out [32]byte
				m := encodeHello(out[:], Header{MsgType: MsgHelloAck, Seq: 1, SessionID: 77}, RoleClient, TransportLAN, 100, 100, 3, helloFlags(true))
				_, _ = conn.WriteToUDP(out[:m], src)
			case h.MsgType == MsgEnter && p.ack:
				var out [24]byte
				m := encodeEnterAck(out[:], Header{MsgType: MsgEnterAck, Seq: 2, SessionID: 77}, h.Seq)
				_, _ = conn.WriteToUDP(out[:m], src)
			}
		}
	}()
	t.Cleanup(func() { _ = conn.Close() })
	return p
}

func (p *fakeControlPeer) port() int { return p.conn.LocalAddr().(*net.UDPAddr).Port }

func (p *fakeControlPeer) received() []fakeRx {
	p.mu.Lock()
	defer p.mu.Unlock()
	return append([]fakeRx(nil), p.got...)
}

func controlTestServer(t *testing.T, peerPort int) *MCPServer {
	t.Helper()
	cfgPath := filepath.Join(t.TempDir(), "config.json")
	cfg := defaultWarpPeerConfig()
	cfg.AgentAllowInputInjection = true
	cfg.ExtraPeers = []extraPeerCfg{{ID: "loop", Name: "loop", Enabled: true, LanIP: "127.0.0.1", Port: peerPort}}
	if err := saveWarpPeerConfig(cfgPath, cfg); err != nil {
		t.Fatalf("saveWarpPeerConfig: %v", err)
	}
	srv := newMCPServer(nil, cfgPath)
	srv.standalonePort = 0 // tests never take the real WKM1 port
	t.Cleanup(srv.releaseControl)
	return srv
}

func withoutPairingKey(t *testing.T) {
	t.Helper()
	prev := currentPairingKey()
	setPairingKey(nil)
	t.Cleanup(func() { setPairingKey(prev) })
}

// COR-16: switch and input share one socket, one session and a rising sequence; input outside an
// acknowledged control session is refused instead of reported as sent.
func TestStandaloneControlSessionUsesOneSocketAndSession(t *testing.T) {
	withoutPairingKey(t)
	peer := newFakeControlPeer(t, true)
	srv := controlTestServer(t, peer.port())
	input := map[string]any{"target": "loop", "action": "key_chord", "keys": []any{"a"}, "confirm": true}

	if ok, res := srv.executeTool("warp_send_input", input); ok || res["error"] != "no_control_session" {
		t.Fatalf("send_input before switch = %v %v, want no_control_session", ok, res)
	}
	ok, res := srv.executeTool("warp_switch_target", map[string]any{"target": "loop"})
	if !ok || res["acknowledged"] != true || res["active_target"] != "loop" {
		t.Fatalf("switch_target = %v %v, want an acknowledged switch", ok, res)
	}
	if st := srv.buildStatus(); st["controlling_remote"] != true || st["active_target"] != "loop" {
		t.Fatalf("status after switch = %v", st)
	}
	if ok, res := srv.executeTool("warp_send_input", input); !ok {
		t.Fatalf("send_input in session = %v %v", ok, res)
	}
	if ok, res := srv.executeTool("warp_switch_target", map[string]any{"target": "local"}); !ok {
		t.Fatalf("release = %v %v", ok, res)
	}
	if st := srv.buildStatus(); st["controlling_remote"] != false {
		t.Fatalf("status after release = %v", st)
	}
	if ok, res := srv.executeTool("warp_send_input", input); ok || res["error"] != "no_control_session" {
		t.Fatalf("send_input after release = %v %v, want no_control_session", ok, res)
	}

	deadline := time.Now().Add(time.Second)
	var got []fakeRx
	for time.Now().Before(deadline) {
		got = peer.received()
		if len(got) > 0 && got[len(got)-1].h.MsgType == MsgReleaseAll {
			break
		}
		time.Sleep(10 * time.Millisecond)
	}
	var keys, enters, releases int
	var lastSeq uint32
	src := ""
	for _, rx := range got {
		if rx.h.SessionID != srv.wireSession {
			t.Fatalf("packet %d carries session %08x, want %08x", rx.h.MsgType, rx.h.SessionID, srv.wireSession)
		}
		if src == "" {
			src = rx.src
		} else if rx.src != src {
			t.Fatalf("packets came from %s and %s, want one socket", src, rx.src)
		}
		if rx.h.Seq < lastSeq {
			t.Fatalf("sequence went back from %d to %d", lastSeq, rx.h.Seq)
		}
		lastSeq = rx.h.Seq
		switch rx.h.MsgType {
		case MsgKey:
			keys++
		case MsgEnter:
			enters++
		case MsgReleaseAll:
			releases++
		}
	}
	if keys != 2 || enters == 0 || releases != 1 {
		t.Fatalf("got %d KEY, %d ENTER, %d RELEASE_ALL, want 2, >0, 1", keys, enters, releases)
	}
}

func TestStandaloneSwitchNeedsEnterAck(t *testing.T) {
	withoutPairingKey(t)
	peer := newFakeControlPeer(t, false)
	srv := controlTestServer(t, peer.port())
	ok, res := srv.executeTool("warp_switch_target", map[string]any{"target": "loop"})
	if ok || res["error"] != "enter_not_acknowledged" {
		t.Fatalf("switch without ENTER_ACK = %v %v, want enter_not_acknowledged", ok, res)
	}
	if st := srv.buildStatus(); st["controlling_remote"] != false {
		t.Fatalf("status after failed switch = %v, want local", st)
	}
}

// A WarpKM engine on this machine owns the WKM1 port: an ENTER from here would take over its
// session, so the standalone switch refuses.
func TestStandaloneSwitchRefusesWhenLocalEngineOwnsPort(t *testing.T) {
	withoutPairingKey(t)
	peer := newFakeControlPeer(t, true)
	srv := controlTestServer(t, peer.port())
	engine, err := listenUDPExclusive(":0")
	if err != nil {
		t.Fatalf("listen: %v", err)
	}
	defer engine.Close()
	srv.standalonePort = engine.LocalAddr().(*net.UDPAddr).Port
	ok, res := srv.executeTool("warp_switch_target", map[string]any{"target": "loop"})
	if ok || res["error"] != "local_engine_running" {
		t.Fatalf("switch with the port taken = %v %v, want local_engine_running", ok, res)
	}
	for _, rx := range peer.received() {
		if rx.h.MsgType == MsgEnter {
			t.Fatalf("an ENTER was sent although the port is owned by another engine")
		}
	}
}

// The agent records the ENTER_ACK and a refusing or returning LEAVE of the MCP control session's
// target, and outside a host-mode capture such a LEAVE does not move this machine's cursor.
func TestAgentTracksMCPControlSession(t *testing.T) {
	a, fp := newTestClient(t)
	a.role.Store(uint32(RoleHost))
	a.mcpTarget.Store(testHost)

	var ack [24]byte
	n := encodeEnterAck(ack[:], Header{MsgType: MsgEnterAck, Seq: 9, SessionID: 0xA1}, 42)
	a.handlePacket(ack[:n], testHost)
	if got := a.mcpEnterAck.Load(); got != 42 {
		t.Fatalf("mcpEnterAck = %d, want 42", got)
	}

	var leave [24]byte
	n = encodeEdgeEvent(leave[:], Header{MsgType: MsgLeave, Seq: 10, SessionID: 0xA1}, EdgeLeft, 32768)
	leave[21] = LeaveFlagRejected
	a.handlePacket(leave[:n], testHost)
	if !a.mcpRejected.Load() || a.mcpTarget.Load() != nil {
		t.Fatalf("refusing LEAVE: rejected=%v target=%v, want true and nil", a.mcpRejected.Load(), a.mcpTarget.Load())
	}
	if fp.snapshot().toLocal != 0 {
		t.Fatal("a LEAVE of the MCP session moved the local cursor outside a capture")
	}
}
