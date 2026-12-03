package main

import (
	"encoding/binary"
	"testing"
)

func TestHeaderRoundTripAndErrors(t *testing.T) {
	var buf [36]byte
	want := Header{
		MsgType:     MsgMouseRel,
		Seq:         42,
		TimestampNs: 123456789012345,
		SessionID:   0xCAFEBABE,
	}
	n := encodeMouseRel(buf[:], want, -17, 29, 0x05)
	if n != 26 {
		t.Fatalf("encodeMouseRel size = %d, want 26", n)
	}
	got, err := decodeHeader(buf[:n])
	if err != nil {
		t.Fatalf("decodeHeader error: %v", err)
	}
	if got != want {
		t.Fatalf("decodeHeader = %+v, want %+v", got, want)
	}
	dx := int16(binary.LittleEndian.Uint16(buf[20:22]))
	dy := int16(binary.LittleEndian.Uint16(buf[22:24]))
	if dx != -17 || dy != 29 || buf[24] != 0x05 {
		t.Fatalf("mouse rel payload = (%d, %d, 0x%02x), want (-17, 29, 0x05)", dx, dy, buf[24])
	}

	if _, err := decodeHeader(buf[:HeaderSize-1]); err != ErrShortPacket {
		t.Fatalf("short packet err = %v, want ErrShortPacket", err)
	}
	bad := buf
	bad[0] = 0x00
	if _, err := decodeHeader(bad[:n]); err != ErrBadMagic {
		t.Fatalf("bad magic err = %v, want ErrBadMagic", err)
	}
}

func TestPacketSizesMatchWireSpec(t *testing.T) {
	var buf [64]byte
	h := Header{MsgType: MsgHello, Seq: 1, SessionID: 1}
	if n := encodeHello(buf[:], h, RoleClient, TransportLAN, 1080, 2404, 4, helloFlags(true)); n != 32 {
		t.Fatalf("encodeHello size = %d, want 32", n)
	}
	if buf[27] != HelloFlagAdvertised|HelloFlagAcceptsControl {
		t.Fatalf("encodeHello flags = 0x%02x, want 0x81", buf[27])
	}
	if n := encodeEnterAck(buf[:], h, 0xA1B2C3D4); n != 24 || binary.LittleEndian.Uint32(buf[20:24]) != 0xA1B2C3D4 {
		t.Fatalf("encodeEnterAck size = %d payload = 0x%08x, want 24 and 0xa1b2c3d4", n, binary.LittleEndian.Uint32(buf[20:24]))
	}
	if n := encodeEdgeEvent(buf[:], h, EdgeBottom, 32768); n != 24 {
		t.Fatalf("encodeEdgeEvent size = %d, want 24", n)
	}
	if n := encodeMouseBtn(buf[:], h, BtnX1, true); n != 22 {
		t.Fatalf("encodeMouseBtn size = %d, want 22", n)
	}
	if n := encodeMouseWheel(buf[:], h, -3, 12, 1); n != 25 {
		t.Fatalf("encodeMouseWheel size = %d, want 25", n)
	}
	if n := encodeKey(buf[:], h, 0xE8, true, 0); n != 24 {
		t.Fatalf("encodeKey size = %d, want 24", n)
	}
	if n := encodePong(buf[:], h, 1, 999, 15); n != 36 {
		t.Fatalf("encodePong size = %d, want 36", n)
	}
}

// COR-31: tests the filter handlePacket uses (mouseSeqStale), not a copy of it.
func TestMonotonicMouseSeqFilter(t *testing.T) {
	shouldDrop := mouseSeqStale

	if shouldDrop(100, 101) {
		t.Fatal("next sequence should be accepted")
	}
	if !shouldDrop(100, 100) {
		t.Fatal("duplicate sequence should be dropped")
	}
	if !shouldDrop(100, 97) {
		t.Fatal("out-of-order older packet should be dropped")
	}
	if shouldDrop(^uint32(0), 0) {
		t.Fatal("uint32 wraparound to 0 should be accepted")
	}
	if !shouldDrop(2, ^uint32(0)) {
		t.Fatal("late packet across uint32 wraparound should be dropped")
	}
	if shouldDrop(50000, 1) {
		t.Fatal("large backwards reset (>10000) should resync and be accepted")
	}
	if !shouldDrop(50000, 50000-mouseSeqResyncGap+1) || shouldDrop(50000, 50000-mouseSeqResyncGap) {
		t.Fatal("resync boundary moved")
	}
}

func TestControlHandOffFlags(t *testing.T) {
	// Wire values are shared with Swift, C# and Python: keep them fixed.
	if HelloFlagAcceptsControl != 0x01 || HelloFlagAdvertised != 0x80 || LeaveFlagRejected != 0x01 || MsgEnterAck != 0x0E {
		t.Fatal("control hand-off wire constants changed")
	}
	if helloFlags(true) != 0x81 || helloFlags(false) != 0x80 {
		t.Fatalf("helloFlags = 0x%02x / 0x%02x, want 0x81 / 0x80", helloFlags(true), helloFlags(false))
	}
	cases := []struct {
		flags         uint8
		accepts, acks bool
	}{
		{0x00, true, false}, // peer from before COR-1: cross as before, no ack expected
		{0x80, false, true}, // advertises, not accepting (paused, wrong role, busy)
		{0x81, true, true},  // advertises and accepts
		{0x01, true, false}, // accept bit without the advertised bit: treated as legacy
	}
	for _, c := range cases {
		if got := peerAcceptsControl(c.flags); got != c.accepts {
			t.Errorf("peerAcceptsControl(0x%02x) = %v, want %v", c.flags, got, c.accepts)
		}
		if got := peerAcksEnter(c.flags); got != c.acks {
			t.Errorf("peerAcksEnter(0x%02x) = %v, want %v", c.flags, got, c.acks)
		}
	}
}

func TestOppositeEdgeSymmetry(t *testing.T) {
	edges := []uint8{EdgeLeft, EdgeRight, EdgeTop, EdgeBottom}
	for _, e := range edges {
		if oppositeEdge(oppositeEdge(e)) != e {
			t.Fatalf("oppositeEdge not involutive for edge %d", e)
		}
	}
}

// The Go Windows host keeps sub-notch wheel input as hi-res pixel deltas and negates the
// horizontal axis to the wire's positive-left convention, like the C# host (COR-24).
func TestWheelToWire(t *testing.T) {
	cases := []struct {
		raw        int16
		horizontal bool
		want       int16
		flags      uint8
	}{
		{120, false, 1, 0},
		{-240, false, -2, 0},
		{120, true, -1, 0},
		{30, false, 10, WheelFlagHiRes},
		{-30, false, -10, WheelFlagHiRes},
		{1, false, 1, WheelFlagHiRes},
		{-1, false, -1, WheelFlagHiRes},
		{30, true, -10, WheelFlagHiRes},
		{0, false, 0, 0},
	}
	for _, c := range cases {
		got, flags := wheelToWire(c.raw, c.horizontal)
		if got != c.want || flags != c.flags {
			t.Errorf("wheelToWire(%d, %v) = %d, %#x; want %d, %#x", c.raw, c.horizontal, got, flags, c.want, c.flags)
		}
	}
}
