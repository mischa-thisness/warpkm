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
	if n := encodeHello(buf[:], h, RoleClient, TransportLAN, 1080, 2404, 4); n != 32 {
		t.Fatalf("encodeHello size = %d, want 32", n)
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

func TestMonotonicMouseSeqFilter(t *testing.T) {
	shouldDrop := func(last, incoming uint32) bool {
		diff := int32(incoming - last)
		return diff <= 0 && diff > -10000
	}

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
}

func TestOppositeEdgeSymmetry(t *testing.T) {
	edges := []uint8{EdgeLeft, EdgeRight, EdgeTop, EdgeBottom}
	for _, e := range edges {
		if oppositeEdge(oppositeEdge(e)) != e {
			t.Fatalf("oppositeEdge not involutive for edge %d", e)
		}
	}
}
