package main

import (
	"encoding/binary"
	"net"
	"testing"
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
