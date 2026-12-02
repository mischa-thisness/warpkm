package main

import (
	"encoding/binary"
	"net"
	"testing"
	"time"
)

// handoffPacket builds a plain WKM1 datagram with payloadLen zero bytes after the header.
func handoffPacket(msgType uint8, seq, session uint32, payloadLen int) []byte {
	buf := make([]byte, HeaderSize+payloadLen)
	encodeHeader(buf, Header{MsgType: msgType, Seq: seq, SessionID: session})
	return buf
}

func handoffEnter(seq, session uint32) []byte {
	buf := handoffPacket(MsgEnter, seq, session, 4)
	buf[20] = EdgeRight
	binary.LittleEndian.PutUint16(buf[22:24], 32768)
	return buf
}

func (a *Agent) isControlled() bool {
	a.mu.Lock()
	defer a.mu.Unlock()
	return a.controlled
}

// COR-1: a paused peer, or one capturing input for another peer, does not take an ENTER and
// says so in its HELLO flags.
func TestEnterRefusedWhenNotAcceptingControl(t *testing.T) {
	host := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 20), Port: DefaultPort}
	a := &Agent{endpoints: []PeerEndpoint{{Addr: host, Tag: TransportLAN}}}
	a.setAllowedPeers(a.endpoints)
	setPairingKey(nil)
	defer setPairingKey(nil)

	a.paused.Store(true)
	if a.acceptsControl() || peerAcceptsControl(helloFlags(a.acceptsControl())) {
		t.Fatal("a paused peer advertises that it accepts control")
	}
	a.handlePacket(handoffEnter(1, 0xA1), host)
	if a.isControlled() {
		t.Fatal("a paused peer accepted ENTER")
	}

	a.paused.Store(false)
	if !a.acceptsControl() {
		t.Fatal("an idle client does not accept control")
	}
	a.handlePacket(handoffEnter(2, 0xA1), host)
	if !a.isControlled() {
		t.Fatal("an idle client refused ENTER")
	}

	a.mu.Lock()
	a.controlled = false
	a.hostCapturing = true
	a.mu.Unlock()
	if a.acceptsControl() {
		t.Fatal("a peer capturing input in host mode advertises that it accepts control")
	}
	a.handlePacket(handoffEnter(3, 0xA1), host)
	if a.isControlled() {
		t.Fatal("a peer capturing input in host mode accepted ENTER")
	}
}

// COR-8: while controlled, any packet of the controlling session (PINGs included, over any
// configured route) is a heartbeat, and the client follows the host to its new route.
func TestControlledHeartbeatFollowsSession(t *testing.T) {
	lan := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 20), Port: DefaultPort}
	ts := &net.UDPAddr{IP: net.IPv4(100, 64, 0, 20), Port: DefaultPort}
	other := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 30), Port: DefaultPort}
	a := &Agent{endpoints: []PeerEndpoint{{Addr: lan, Tag: TransportLAN}, {Addr: ts, Tag: TransportTailscale}, {Addr: other, Tag: TransportLAN}}}
	a.setAllowedPeers(a.endpoints)
	setPairingKey(nil)
	defer setPairingKey(nil)

	stale := time.Now().Add(-2 * time.Second)
	reset := func() {
		a.mu.Lock()
		a.controlled = true
		a.controllingSessionID = 0xA1
		a.lastPeerRx = stale
		a.mu.Unlock()
	}
	heard := func() bool {
		a.mu.Lock()
		defer a.mu.Unlock()
		return a.lastPeerRx.After(stale)
	}
	a.mu.Lock()
	a.controllingPeer = lan
	a.mu.Unlock()

	reset()
	a.handlePacket(handoffPacket(MsgPing, 10, 0xA1, 12), lan)
	if !heard() {
		t.Fatal("a PING from the controlling host did not refresh the heartbeat")
	}

	reset()
	a.handlePacket(handoffPacket(MsgHelloAck, 11, 0xA1, 12), ts)
	if !heard() {
		t.Fatal("a packet of the controlling session over another route did not refresh the heartbeat")
	}
	a.mu.Lock()
	moved := a.controllingPeer != nil && a.controllingPeer.IP.Equal(ts.IP)
	a.mu.Unlock()
	if !moved || !a.isControlled() {
		t.Fatalf("client did not follow the host to its new route (moved=%v controlled=%v)", moved, a.isControlled())
	}

	reset()
	a.handlePacket(handoffPacket(MsgHelloAck, 12, 0xB2, 12), other)
	if heard() {
		t.Fatal("another peer's packet refreshed the controlling host's heartbeat")
	}
}

// COR-2: host mode starts capturing only toward a peer that was heard recently and accepts
// control, and a refused ENTER stops further crossings until the peer says it accepts again.
func TestHostModeCapturesOnlyTowardLiveAcceptingPeer(t *testing.T) {
	peer := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 20), Port: DefaultPort}
	a := &Agent{endpoints: []PeerEndpoint{{Addr: peer, Tag: TransportLAN}}}
	a.setAllowedPeers(a.endpoints)
	a.role.Store(uint32(RoleHost))
	setPairingKey(nil)
	defer setPairingKey(nil)
	helloAck := func(seq uint32, flags uint8) []byte {
		buf := handoffPacket(MsgHelloAck, seq, 0xA1, 12)
		buf[27] = flags
		return buf
	}

	if a.hostCanEnter(time.Now()) {
		t.Fatal("capture allowed before any peer was heard")
	}
	a.handlePacket(helloAck(1, helloFlags(true)), peer)
	if !a.hostCanEnter(time.Now()) {
		t.Fatal("capture refused toward a live peer that accepts control")
	}
	if a.hostCanEnter(time.Now().Add(hostPeerFresh + time.Second)) {
		t.Fatal("capture allowed toward a peer that has been silent")
	}
	a.handlePacket(helloAck(2, helloFlags(false)), peer)
	if a.hostCanEnter(time.Now()) {
		t.Fatal("capture allowed toward a peer that is not accepting control")
	}
	a.handlePacket(helloAck(3, 0), peer)
	if !a.hostCanEnter(time.Now()) {
		t.Fatal("capture refused toward a peer that does not advertise flags (older version)")
	}
	a.paused.Store(true)
	if a.hostCanEnter(time.Now()) {
		t.Fatal("capture allowed while paused")
	}
	a.paused.Store(false)

	a.handlePacket(helloAck(4, helloFlags(true)), peer)
	leave := handoffPacket(MsgLeave, 5, 0xA1, 4)
	leave[20] = EdgeLeft
	leave[21] = LeaveFlagRejected
	a.handlePacket(leave, peer)
	if a.hostCanEnter(time.Now()) {
		t.Fatal("capture allowed right after the peer refused ENTER")
	}
}
