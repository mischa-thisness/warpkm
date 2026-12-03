package main

import (
	"encoding/binary"
	"errors"
)

const (
	ProtoMagic   uint16 = 0x574B // "WK"
	ProtoVersion uint8  = 1
	HeaderSize          = 20
	DefaultPort         = 48890

	// MaxClipboardBytes caps a CLIPBOARD_TEXT payload; longer text is cut at a UTF-8
	// character boundary (spec/wkm1.md, CLIPBOARD_TEXT).
	MaxClipboardBytes = 1350
)

// Message types
const (
	MsgHello         uint8 = 0x01
	MsgHelloAck      uint8 = 0x02
	MsgEnter         uint8 = 0x03
	MsgLeave         uint8 = 0x04
	MsgMouseRel      uint8 = 0x05
	MsgMouseBtn      uint8 = 0x06
	MsgMouseWheel    uint8 = 0x07
	MsgKey           uint8 = 0x08
	MsgReleaseAll    uint8 = 0x09
	MsgPing          uint8 = 0x0A
	MsgPong          uint8 = 0x0B
	MsgClipboardText uint8 = 0x0C
	MsgRoleSync      uint8 = 0x0D
	MsgEnterAck      uint8 = 0x0E
)

// Control hand-off (COR-1). HELLO and HELLO_ACK byte 27 carries flags: HelloFlagAdvertised says
// the sender fills in the other bits (peers before this change always send 0), and
// HelloFlagAcceptsControl says it would take an ENTER right now (enabled, in a role that receives
// input, not controlling another peer). A host crosses only to a peer that accepts control or does
// not advertise. A client that advertises answers every ENTER it accepts with ENTER_ACK (payload:
// the ENTER's sequence number, u32) and every ENTER it refuses with a LEAVE carrying
// LeaveFlagRejected in byte 21, so the host hands input back at once instead of capturing into
// the void.
const (
	HelloFlagAcceptsControl uint8 = 0x01
	HelloFlagAdvertised     uint8 = 0x80
	LeaveFlagRejected       uint8 = 0x01
)

// helloFlags returns the HELLO / HELLO_ACK flags byte for this peer's current state.
func helloFlags(acceptsControl bool) uint8 {
	if acceptsControl {
		return HelloFlagAdvertised | HelloFlagAcceptsControl
	}
	return HelloFlagAdvertised
}

// peerAcceptsControl reports whether a host may cross to a peer whose last HELLO carried flags.
// Peers that do not advertise (flags byte 0) keep the old behaviour.
func peerAcceptsControl(flags uint8) bool {
	return flags&HelloFlagAdvertised == 0 || flags&HelloFlagAcceptsControl != 0
}

// peerAcksEnter reports whether a peer answers ENTER with ENTER_ACK or a rejecting LEAVE, so the
// host may release when neither arrives in time.
func peerAcksEnter(flags uint8) bool {
	return flags&HelloFlagAdvertised != 0
}

// Roles. RoleDual is sent by the macOS and Windows apps in ROLE_SYNC and HELLO when they run in
// Dual mode; the Go peer has no Dual mode, never adopts it and keeps its current role instead.
const (
	RoleClient uint8 = 0
	RoleHost   uint8 = 1
	RoleDual   uint8 = 2
)

// Edges (from sender's perspective; opposite edge is the entry/return edge)
const (
	EdgeLeft   uint8 = 0
	EdgeRight  uint8 = 1
	EdgeTop    uint8 = 2
	EdgeBottom uint8 = 3

	// EdgeUnknown is never sent; it asks Platform.EdgeDisplaySize for the primary display.
	EdgeUnknown uint8 = 0xFF
)

// Transport tags
const (
	TransportUnknown   uint8 = 0
	TransportUSB4      uint8 = 1
	TransportLAN       uint8 = 2
	TransportTailscale uint8 = 3
	TransportUSBHID    uint8 = 4
)

// Mouse buttons
const (
	BtnLeft   uint8 = 0
	BtnRight  uint8 = 1
	BtnMiddle uint8 = 2
	BtnX1     uint8 = 3
	BtnX2     uint8 = 4
)

type Header struct {
	MsgType     uint8
	Seq         uint32
	TimestampNs uint64
	SessionID   uint32
}

var ErrShortPacket = errors.New("packet too short")
var ErrBadMagic = errors.New("bad magic or version")

func encodeHeader(buf []byte, h Header) {
	binary.LittleEndian.PutUint16(buf[0:2], ProtoMagic)
	buf[2] = ProtoVersion
	buf[3] = h.MsgType
	binary.LittleEndian.PutUint32(buf[4:8], h.Seq)
	binary.LittleEndian.PutUint64(buf[8:16], h.TimestampNs)
	binary.LittleEndian.PutUint32(buf[16:20], h.SessionID)
}

func decodeHeader(buf []byte) (Header, error) {
	if len(buf) < HeaderSize {
		return Header{}, ErrShortPacket
	}
	if binary.LittleEndian.Uint16(buf[0:2]) != ProtoMagic || buf[2] != ProtoVersion {
		return Header{}, ErrBadMagic
	}
	return Header{
		MsgType:     buf[3],
		Seq:         binary.LittleEndian.Uint32(buf[4:8]),
		TimestampNs: binary.LittleEndian.Uint64(buf[8:16]),
		SessionID:   binary.LittleEndian.Uint32(buf[16:20]),
	}, nil
}

// Payload encoders (zero-alloc into caller's stack buffer)

// Hello payload (12 bytes): role:u8, transportTag:u8, screenW:u16, screenH:u16, osType:u8 (1=mac,2=win,3=linux), flags:u8, reserved:u32
func encodeHello(buf []byte, h Header, role, transportTag uint8, screenW, screenH uint16, osType, flags uint8) int {
	encodeHeader(buf, h)
	buf[20] = role
	buf[21] = transportTag
	binary.LittleEndian.PutUint16(buf[22:24], screenW)
	binary.LittleEndian.PutUint16(buf[24:26], screenH)
	buf[26] = osType
	buf[27] = flags
	binary.LittleEndian.PutUint32(buf[28:32], 0)
	return 32
}

// Enter/Leave payload (4 bytes): edge:u8, flags:u8, normPos:u16 [0..65535]
func encodeEdgeEvent(buf []byte, h Header, edge uint8, normPos uint16) int {
	encodeHeader(buf, h)
	buf[20] = edge
	buf[21] = 0
	binary.LittleEndian.PutUint16(buf[22:24], normPos)
	return 24
}

// EnterAck payload (4 bytes): enterSeq:u32, the sequence number of the ENTER being accepted
func encodeEnterAck(buf []byte, h Header, enterSeq uint32) int {
	encodeHeader(buf, h)
	binary.LittleEndian.PutUint32(buf[20:24], enterSeq)
	return 24
}

// MouseRel payload (6 bytes): dx:i16, dy:i16, buttons:u8, flags:u8
func encodeMouseRel(buf []byte, h Header, dx, dy int16, buttons uint8) int {
	encodeHeader(buf, h)
	binary.LittleEndian.PutUint16(buf[20:22], uint16(dx))
	binary.LittleEndian.PutUint16(buf[22:24], uint16(dy))
	buf[24] = buttons
	buf[25] = 0
	return 26
}

// MouseBtn payload (2 bytes): button:u8, down:u8
func encodeMouseBtn(buf []byte, h Header, btn uint8, down bool) int {
	encodeHeader(buf, h)
	buf[20] = btn
	if down {
		buf[21] = 1
	} else {
		buf[21] = 0
	}
	return 22
}

// MouseWheel payload (5 bytes): dx:i16, dy:i16, flags:u8 (bit0 = hi-res pixel)
// WheelFlagHiRes marks MOUSE_WHEEL deltas as high-resolution pixel deltas rather than notches.
const WheelFlagHiRes uint8 = 0x01

// encodeMouseWheel writes a MOUSE_WHEEL. Sign convention (spec/wkm1.md): dy > 0 scrolls up and
// dx > 0 scrolls left, on every sender and receiver. Windows WM_MOUSEHWHEEL and HID AC Pan are
// positive to the right, so Windows hosts and the Android injector negate the horizontal axis.
func encodeMouseWheel(buf []byte, h Header, dx, dy int16, flags uint8) int {
	encodeHeader(buf, h)
	binary.LittleEndian.PutUint16(buf[20:22], uint16(dx))
	binary.LittleEndian.PutUint16(buf[22:24], uint16(dy))
	buf[24] = flags
	return 25
}

// Key payload (4 bytes): hidUsage:u16, down:u8, mods:u8
func encodeKey(buf []byte, h Header, hidUsage uint16, down bool, mods uint8) int {
	encodeHeader(buf, h)
	binary.LittleEndian.PutUint16(buf[20:22], hidUsage)
	if down {
		buf[22] = 1
	} else {
		buf[22] = 0
	}
	buf[23] = mods
	return 24
}

// Pong payload (16 bytes): benchID:u32, clientSendNs:u64, peerProcUs:u32
func encodePong(buf []byte, h Header, benchID uint32, clientSendNs uint64, peerProcUs uint32) int {
	encodeHeader(buf, h)
	binary.LittleEndian.PutUint32(buf[20:24], benchID)
	binary.LittleEndian.PutUint64(buf[24:32], clientSendNs)
	binary.LittleEndian.PutUint32(buf[32:36], peerProcUs)
	return 36
}

// utf8SafePrefix returns the longest prefix of b that is at most limit bytes long and does not
// end inside a multi-byte UTF-8 character.
func utf8SafePrefix(b []byte, limit int) []byte {
	if len(b) <= limit {
		return b
	}
	end := limit
	for end > 0 && b[end]&0xC0 == 0x80 {
		end--
	}
	return b[:end]
}

func oppositeEdge(edge uint8) uint8 {
	switch edge {
	case EdgeLeft:
		return EdgeRight
	case EdgeRight:
		return EdgeLeft
	case EdgeTop:
		return EdgeBottom
	case EdgeBottom:
		return EdgeTop
	default:
		return EdgeRight
	}
}

// wheelToWire converts a WHEEL_DELTA value from a Windows low-level mouse hook (120 per notch)
// into a MOUSE_WHEEL axis value and flags, as the C# host does. Whole notches are sent as notch
// counts. Sub-notch deltas from precision touchpads and free-spinning wheels are sent as
// high-resolution pixel deltas (raw/3, at least 1) instead of being truncated to 0. horizontal
// negates the value: WM_MOUSEHWHEEL is positive to the right, the wire positive to the left.
func wheelToWire(raw int16, horizontal bool) (int16, uint8) {
	v := int32(raw)
	if horizontal {
		v = -v
	}
	if v == 0 {
		return 0, 0
	}
	if v%120 == 0 {
		return int16(v / 120), 0
	}
	var px int32
	if v > 0 {
		px = (v + 1) / 3
	} else {
		px = (v - 1) / 3
	}
	if px == 0 {
		px = 1
		if v < 0 {
			px = -1
		}
	}
	return int16(px), WheelFlagHiRes
}
