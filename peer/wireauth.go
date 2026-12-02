package main

// Sealed (encrypted and authenticated) WKM1 framing, shared byte for byte with the macOS
// (WireAuth.swift), Windows (WireAuth.cs) and Python (warpkm_mcp.py) implementations.
//
// With a PairingSecret configured every datagram is sent as:
//
//	[0:20)      WKM1 header with version byte 3 (ProtoVersionAuth), in the clear
//	[20:n-32)   the version-1 payload XORed with the keystream below
//	[n-32:n-24) 8 random nonce bytes
//	[n-24:n-16) sender wall clock, Unix milliseconds, u64 little endian
//	[n-16:n)    first 16 bytes of HMAC-SHA256(secret, bytes [0:n-16))
//
// Keystream block i (32 bytes) is HMAC-SHA256(secret, "WKM1-ENC" || nonce || wall clock ||
// u32 LE i): HMAC-SHA256 as a PRF in counter mode, encrypt-then-MAC with the tag above. The
// "WKM1-ENC" prefix never starts a tag input (those start with the magic bytes "KW"). The
// construction only needs HMAC-SHA256, which every implementation has in its standard library.
// The header (message type, sequence, session) and the datagram length stay visible.
//
// A receiver with a secret drops anything that is not version 3, fails the tag, or carries
// a clock more than AuthMaxSkewMs away from its own (the payload is decrypted only after
// these checks), and drops repeated (session, seq) pairs through replayGuard. Without a
// secret only version-1 datagrams are accepted, and in both modes only from the configured
// peer addresses.

import (
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"log"
	"math"
	"os"
	"strings"
	"sync"
	"sync/atomic"
)

const (
	ProtoVersionAuth  uint8 = 3
	AuthNonceSize           = 8
	AuthTagSize             = 16
	AuthTrailerSize         = AuthNonceSize + 8 + AuthTagSize
	AuthMaxSkewMs     int64 = 30000
	replayWindowBits        = 64
	replayMaxSessions       = 256
)

var (
	ErrBadPairingSecret = errors.New("pairing secret must be exactly 64 hexadecimal characters (32 bytes)")
	errAuthVersion      = errors.New("protocol version does not match the pairing mode (PairingSecret set on one side only?)")
	errAuthTag          = errors.New("authentication tag mismatch (different PairingSecret?)")
	errAuthClock        = errors.New("sender clock differs by more than 30 s (check time sync)")
)

// pairingKey holds the active 32-byte key, or nil when no PairingSecret is configured.
var pairingKey atomic.Pointer[[]byte]

func setPairingKey(k []byte) {
	if len(k) == 0 {
		pairingKey.Store(nil)
		return
	}
	c := append([]byte(nil), k...)
	pairingKey.Store(&c)
}

func currentPairingKey() []byte {
	if p := pairingKey.Load(); p != nil {
		return *p
	}
	return nil
}

// parsePairingSecret returns nil for an empty value and the 32-byte key for 64 hex digits.
func parsePairingSecret(raw string) ([]byte, error) {
	s := strings.TrimSpace(raw)
	if s == "" {
		return nil, nil
	}
	if len(s) != 64 {
		return nil, ErrBadPairingSecret
	}
	k, err := hex.DecodeString(s)
	if err != nil {
		return nil, ErrBadPairingSecret
	}
	return k, nil
}

// resolvePairingKey picks the secret from -pairing-secret-file, then WARPKM_PAIRING_SECRET,
// then the config file. A secret that is set but unusable fails closed: the agent uses a
// random key no peer shares, so nothing is accepted until the value is fixed.
func resolvePairingKey(secretFile string, cfg warpPeerConfig) []byte {
	raw, source := cfg.PairingSecret, "config PairingSecret"
	if p := strings.TrimSpace(secretFile); p != "" {
		b, err := os.ReadFile(p)
		if err != nil {
			log.Printf("[auth] cannot read pairing secret file %s: %v; WKM1 traffic disabled until fixed", p, err)
			return failClosedKey()
		}
		raw, source = string(b), p
	} else if env := strings.TrimSpace(os.Getenv("WARPKM_PAIRING_SECRET")); env != "" {
		raw, source = env, "WARPKM_PAIRING_SECRET"
	}
	k, err := parsePairingSecret(raw)
	if err != nil {
		log.Printf("[auth] %s: %v; WKM1 traffic disabled until fixed", source, err)
		return failClosedKey()
	}
	return k
}

func failClosedKey() []byte {
	k := make([]byte, 32)
	_, _ = rand.Read(k)
	return k
}

func authTag(key, body []byte) []byte {
	mac := hmac.New(sha256.New, key)
	mac.Write(body)
	return mac.Sum(nil)[:AuthTagSize]
}

var keystreamLabel = []byte("WKM1-ENC")

// xorKeystream XORs data in place with the keystream for nonceAndClock (the 16 trailer bytes
// that precede the tag). The same call encrypts and decrypts.
func xorKeystream(key, nonceAndClock, data []byte) {
	var in [8 + AuthNonceSize + 8 + 4]byte
	copy(in[:], keystreamLabel)
	copy(in[8:], nonceAndClock)
	for block := 0; block*sha256.Size < len(data); block++ {
		binary.LittleEndian.PutUint32(in[len(in)-4:], uint32(block))
		mac := hmac.New(sha256.New, key)
		mac.Write(in[:])
		stream := mac.Sum(nil)
		chunk := data[block*sha256.Size:]
		if len(chunk) > sha256.Size {
			chunk = chunk[:sha256.Size]
		}
		for i := range chunk {
			chunk[i] ^= stream[i]
		}
	}
}

// sealPacket frames a version-1 datagram for the wire with a fresh random nonce. Without a
// key it is returned as is.
func sealPacket(pkt, key []byte, nowMs int64) []byte {
	if len(key) == 0 || len(pkt) < HeaderSize {
		return pkt
	}
	var nonce [AuthNonceSize]byte
	_, _ = rand.Read(nonce[:])
	return sealPacketNonce(pkt, key, nowMs, nonce[:])
}

// sealPacketNonce is sealPacket with a caller-chosen nonce (test vectors only: reusing a nonce
// with the same clock for different payloads reveals their XOR).
func sealPacketNonce(pkt, key []byte, nowMs int64, nonce []byte) []byte {
	if len(key) == 0 || len(pkt) < HeaderSize {
		return pkt
	}
	n := len(pkt)
	out := make([]byte, n+AuthTrailerSize)
	copy(out, pkt)
	out[2] = ProtoVersionAuth
	copy(out[n:n+AuthNonceSize], nonce)
	binary.LittleEndian.PutUint64(out[n+AuthNonceSize:], uint64(nowMs))
	xorKeystream(key, out[n:n+AuthNonceSize+8], out[HeaderSize:n])
	bodyLen := n + AuthNonceSize + 8
	copy(out[bodyLen:], authTag(key, out[:bodyLen]))
	return out
}

// openPacket verifies and decrypts a received datagram and returns it as a version-1
// datagram. The version byte and payload are rewritten in place and the trailer is cut off.
func openPacket(data, key []byte, nowMs int64) ([]byte, error) {
	if len(data) < HeaderSize {
		return nil, ErrShortPacket
	}
	if binary.LittleEndian.Uint16(data[0:2]) != ProtoMagic {
		return nil, ErrBadMagic
	}
	if len(key) == 0 {
		if data[2] != ProtoVersion {
			return nil, errAuthVersion
		}
		return data, nil
	}
	if data[2] != ProtoVersionAuth {
		return nil, errAuthVersion
	}
	if len(data) < HeaderSize+AuthTrailerSize {
		return nil, ErrShortPacket
	}
	bodyLen := len(data) - AuthTagSize
	if !hmac.Equal(authTag(key, data[:bodyLen]), data[bodyLen:]) {
		return nil, errAuthTag
	}
	wall := int64(binary.LittleEndian.Uint64(data[bodyLen-8 : bodyLen]))
	if d := nowMs - wall; d > AuthMaxSkewMs || d < -AuthMaxSkewMs {
		return nil, errAuthClock
	}
	plainLen := bodyLen - 8 - AuthNonceSize
	xorKeystream(key, data[plainLen:bodyLen], data[HeaderSize:plainLen])
	data[2] = ProtoVersion
	return data[:plainLen], nil
}

type replayEntry struct {
	maxSeq   uint32
	bitmap   uint64
	lastSeen int64
}

// replayGuard remembers the last replayWindowBits sequence numbers of each sender session
// and rejects any (session, seq) pair it has already accepted or that is older than that.
type replayGuard struct {
	mu      sync.Mutex
	entries map[uint32]*replayEntry
}

func (g *replayGuard) accept(session, seq uint32, nowMs int64) bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.entries == nil {
		g.entries = make(map[uint32]*replayEntry)
	}
	e, ok := g.entries[session]
	if !ok {
		if len(g.entries) >= replayMaxSessions {
			g.pruneLocked(nowMs)
		}
		g.entries[session] = &replayEntry{maxSeq: seq, bitmap: 1, lastSeen: nowMs}
		return true
	}
	diff := int64(int32(seq - e.maxSeq))
	if diff > 0 {
		if diff >= replayWindowBits {
			e.bitmap = 1
		} else {
			e.bitmap = e.bitmap<<uint(diff) | 1
		}
		e.maxSeq = seq
		e.lastSeen = nowMs
		return true
	}
	off := -diff
	if off >= replayWindowBits {
		return false
	}
	bit := uint64(1) << uint(off)
	if e.bitmap&bit != 0 {
		return false
	}
	e.bitmap |= bit
	e.lastSeen = nowMs
	return true
}

// pruneLocked forgets sessions idle for longer than any accepted clock skew allows a
// replay, and the least recently seen one if the table is still full.
func (g *replayGuard) pruneLocked(nowMs int64) {
	var oldestKey uint32
	oldest := int64(math.MaxInt64)
	for k, e := range g.entries {
		if nowMs-e.lastSeen > 2*AuthMaxSkewMs {
			delete(g.entries, k)
			continue
		}
		if e.lastSeen < oldest {
			oldest, oldestKey = e.lastSeen, k
		}
	}
	if len(g.entries) >= replayMaxSessions {
		delete(g.entries, oldestKey)
	}
}
