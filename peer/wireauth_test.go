package main

import (
	"bytes"
	"encoding/hex"
	"net"
	"os"
	"path/filepath"
	"testing"
	"time"
)

// Shared cross-language vectors: the same bytes are asserted by mcp/warpkm_mcp.py --self-test
// and macos/Tests/WarpKMTests/WireAuthTests.swift. vectorClipSealed is a 70-byte payload, so it
// exercises three keystream blocks.
const (
	vectorWallMs     = int64(1767225600000)
	vectorSealed     = "4b570303070000000807060504030201bebafecabc7bdac7a0a1a2a3a4a5a6a700a8da769b010000132fa2adc99a9938d8e1f2605c5d0ed3"
	vectorClipSealed = "4b57030c090000000100000000000000bebafecac503a23f7038e7094c5cd782205b50c785c0c6199d7c82478a7288897729a003e018873f38fadf5175165fec4953f85fb141d28da96885f69bb8a58d1d9b2d8a066faac19a54a0a1a2a3a4a5a6a700a8da769b010000780b4bcfb223a642d02cb20a6773e6ed"
)

var vectorNonce = []byte{0xa0, 0xa1, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7}

func vectorKeyAndPacket() ([]byte, []byte) {
	key := make([]byte, 32)
	for i := range key {
		key[i] = byte(i)
	}
	var buf [24]byte
	n := encodeEdgeEvent(buf[:], Header{MsgType: MsgEnter, Seq: 7, TimestampNs: 0x0102030405060708, SessionID: 0xCAFEBABE}, EdgeRight, 0x8000)
	return key, buf[:n]
}

func TestSealPacketMatchesSharedVector(t *testing.T) {
	key, pkt := vectorKeyAndPacket()
	orig := append([]byte(nil), pkt...)
	sealed := sealPacketNonce(pkt, key, vectorWallMs, vectorNonce)
	if got := hex.EncodeToString(sealed); got != vectorSealed {
		t.Fatalf("sealPacketNonce = %s, want %s", got, vectorSealed)
	}
	if !bytes.Equal(pkt, orig) {
		t.Fatalf("sealPacketNonce modified its input")
	}
	opened, err := openPacket(append([]byte(nil), sealed...), key, vectorWallMs+AuthMaxSkewMs)
	if err != nil {
		t.Fatalf("openPacket: %v", err)
	}
	if hex.EncodeToString(opened) != hex.EncodeToString(pkt) {
		t.Fatalf("openPacket = %x, want %x", opened, pkt)
	}

	clip := make([]byte, HeaderSize+70)
	encodeHeader(clip, Header{MsgType: MsgClipboardText, Seq: 9, TimestampNs: 1, SessionID: 0xCAFEBABE})
	copy(clip[HeaderSize:], bytes.Repeat([]byte("x"), 70))
	sealedClip := sealPacketNonce(clip, key, vectorWallMs, vectorNonce)
	if got := hex.EncodeToString(sealedClip); got != vectorClipSealed {
		t.Fatalf("sealPacketNonce(clipboard) = %s, want %s", got, vectorClipSealed)
	}
	if bytes.Contains(sealedClip, []byte("xxxxxxxx")) {
		t.Fatalf("clipboard text is readable in the sealed datagram")
	}
	openedClip, err := openPacket(sealedClip, key, vectorWallMs)
	if err != nil || !bytes.Equal(openedClip, clip) {
		t.Fatalf("openPacket(clipboard) = %x, %v; want %x", openedClip, err, clip)
	}
}

func TestSealPacketUsesFreshNonce(t *testing.T) {
	key, pkt := vectorKeyAndPacket()
	a, b := sealPacket(pkt, key, vectorWallMs), sealPacket(pkt, key, vectorWallMs)
	if bytes.Equal(a, b) {
		t.Fatalf("two sealPacket calls produced the same datagram: the nonce is not random")
	}
	for _, s := range [][]byte{a, b} {
		if out, err := openPacket(append([]byte(nil), s...), key, vectorWallMs); err != nil || !bytes.Equal(out, pkt) {
			t.Fatalf("openPacket(sealPacket) = %x, %v", out, err)
		}
	}
}

func TestOpenPacketRejects(t *testing.T) {
	key, pkt := vectorKeyAndPacket()
	sealed := sealPacket(pkt, key, vectorWallMs)
	cases := map[string]func() ([]byte, []byte, int64){
		"tampered payload": func() ([]byte, []byte, int64) {
			b := append([]byte(nil), sealed...)
			b[22] ^= 1
			return b, key, vectorWallMs
		},
		"tampered nonce": func() ([]byte, []byte, int64) {
			b := append([]byte(nil), sealed...)
			b[len(pkt)] ^= 1
			return b, key, vectorWallMs
		},
		"old authenticated-only version 2": func() ([]byte, []byte, int64) {
			b := append([]byte(nil), sealed...)
			b[2] = 2
			return b, key, vectorWallMs
		},
		"stale clock": func() ([]byte, []byte, int64) {
			return append([]byte(nil), sealed...), key, vectorWallMs + AuthMaxSkewMs + 1
		},
		"future clock": func() ([]byte, []byte, int64) {
			return append([]byte(nil), sealed...), key, vectorWallMs - AuthMaxSkewMs - 1
		},
		"wrong key": func() ([]byte, []byte, int64) {
			return append([]byte(nil), sealed...), make([]byte, 32), vectorWallMs
		},
		"plain packet with key": func() ([]byte, []byte, int64) {
			return append([]byte(nil), pkt...), key, vectorWallMs
		},
		"sealed packet without key": func() ([]byte, []byte, int64) {
			return append([]byte(nil), sealed...), nil, vectorWallMs
		},
		"truncated": func() ([]byte, []byte, int64) {
			return append([]byte(nil), sealed[:HeaderSize+AuthTrailerSize-1]...), key, vectorWallMs
		},
	}
	for name, mk := range cases {
		data, k, now := mk()
		if _, err := openPacket(data, k, now); err == nil {
			t.Errorf("%s: openPacket accepted the datagram", name)
		}
	}
	if out, err := openPacket(append([]byte(nil), pkt...), nil, 0); err != nil || len(out) != len(pkt) {
		t.Fatalf("plain packet without key: out=%x err=%v", out, err)
	}
}

func TestParsePairingSecret(t *testing.T) {
	if k, err := parsePairingSecret("  "); k != nil || err != nil {
		t.Fatalf("empty secret = %x, %v; want nil, nil", k, err)
	}
	key, _ := vectorKeyAndPacket()
	if k, err := parsePairingSecret(hex.EncodeToString(key)); err != nil || hex.EncodeToString(k) != hex.EncodeToString(key) {
		t.Fatalf("valid secret = %x, %v", k, err)
	}
	for _, bad := range []string{"abc", vectorSealed[:64] + "0", "zz" + vectorSealed[2:64]} {
		if _, err := parsePairingSecret(bad); err == nil {
			t.Errorf("parsePairingSecret(%q) accepted a malformed secret", bad)
		}
	}
	setPairingKey(nil)
	if currentPairingKey() != nil {
		t.Fatalf("currentPairingKey after setPairingKey(nil) is not nil")
	}
}

func TestReplayGuard(t *testing.T) {
	var g replayGuard
	steps := []struct {
		session, seq uint32
		want         bool
	}{
		{1, 100, true},
		{1, 100, false}, // duplicate (redundant ENTER copy or replay)
		{1, 101, true},
		{1, 99, true}, // late but inside the window, first time seen
		{1, 99, false},
		{1, 101 + replayWindowBits, true},
		{1, 101, false}, // fell out of the window
		{2, 101, true},  // other sessions are independent
		{1, ^uint32(0), false},
	}
	for i, s := range steps {
		if got := g.accept(s.session, s.seq, 1000); got != s.want {
			t.Fatalf("step %d accept(%d, %d) = %v, want %v", i, s.session, s.seq, got, s.want)
		}
	}
	var w replayGuard
	if !w.accept(9, ^uint32(0), 0) || !w.accept(9, 0, 0) || w.accept(9, ^uint32(0), 0) {
		t.Fatalf("replayGuard mishandles uint32 wraparound")
	}
	var p replayGuard
	for s := uint32(0); s < replayMaxSessions; s++ {
		p.accept(s, 1, 0)
	}
	if !p.accept(replayMaxSessions, 1, 1) || len(p.entries) > replayMaxSessions {
		t.Fatalf("replayGuard table grew past %d sessions: %d", replayMaxSessions, len(p.entries))
	}
}

func TestAgentAdmitsOnlyConfiguredAuthenticatedPeers(t *testing.T) {
	key, pkt := vectorKeyAndPacket()
	peer := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 10), Port: DefaultPort}
	stranger := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 99), Port: DefaultPort}
	a := &Agent{}
	a.setAllowedPeers([]PeerEndpoint{{Addr: &net.UDPAddr{IP: net.IPv4(192, 0, 2, 10), Port: DefaultPort}, Tag: TransportLAN}})

	setPairingKey(nil)
	defer setPairingKey(nil)
	if _, ok := a.admitPacket(append([]byte(nil), pkt...), stranger, vectorWallMs); ok {
		t.Fatalf("plain packet from an unconfigured address was admitted")
	}
	if _, ok := a.admitPacket(append([]byte(nil), pkt...), peer, vectorWallMs); !ok {
		t.Fatalf("plain packet from the configured peer was dropped without a PairingSecret")
	}

	setPairingKey(key)
	sealed := sealPacket(pkt, key, vectorWallMs)
	if _, ok := a.admitPacket(append([]byte(nil), pkt...), peer, vectorWallMs); ok {
		t.Fatalf("plain packet admitted although a PairingSecret is configured")
	}
	if _, ok := a.admitPacket(append([]byte(nil), sealed...), stranger, vectorWallMs); ok {
		t.Fatalf("authenticated packet from an unconfigured address was admitted")
	}
	data, ok := a.admitPacket(append([]byte(nil), sealed...), peer, vectorWallMs)
	if !ok || len(data) != len(pkt) || data[2] != ProtoVersion {
		t.Fatalf("authenticated packet from the peer: ok=%v data=%x", ok, data)
	}
	if _, ok := a.admitPacket(append([]byte(nil), sealed...), peer, vectorWallMs); ok {
		t.Fatalf("replayed authenticated packet was admitted")
	}
}

func TestAgentDropsReflectedOwnDatagrams(t *testing.T) {
	key, pkt := vectorKeyAndPacket() // session 0xCAFEBABE
	peer := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 10), Port: DefaultPort}
	a := &Agent{sessionID: 0xCAFEBABE}
	a.setAllowedPeers([]PeerEndpoint{{Addr: &net.UDPAddr{IP: net.IPv4(192, 0, 2, 10), Port: DefaultPort}, Tag: TransportLAN}})

	setPairingKey(key)
	defer setPairingKey(nil)
	sealed := sealPacket(pkt, key, vectorWallMs)
	if _, ok := a.admitPacket(append([]byte(nil), sealed...), peer, vectorWallMs); ok {
		t.Fatalf("authenticated datagram carrying this agent's own session was admitted")
	}
	a.sessionID = 0x12345678
	if _, ok := a.admitPacket(append([]byte(nil), sealed...), peer, vectorWallMs); !ok {
		t.Fatalf("authenticated datagram from another session was dropped")
	}
}

func TestAgentDropsDatagramsFromThisMachine(t *testing.T) {
	_, pkt := vectorKeyAndPacket()
	loopback := &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: DefaultPort}
	own := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 10), Port: DefaultPort}
	a := &Agent{}
	// Even a configured peer address is dropped when it is this machine (SEC-3).
	a.setAllowedPeers([]PeerEndpoint{{Addr: loopback, Tag: TransportLAN}, {Addr: own, Tag: TransportLAN}})
	local := map[[4]byte]struct{}{{192, 0, 2, 10}: {}}
	a.localAddrs.Store(&local)

	setPairingKey(nil)
	defer setPairingKey(nil)
	for _, src := range []*net.UDPAddr{loopback, own} {
		if _, ok := a.admitPacket(append([]byte(nil), pkt...), src, vectorWallMs); ok {
			t.Fatalf("datagram from this machine (%v) was admitted", src)
		}
	}
	a.allowLocalPeers = true
	for _, src := range []*net.UDPAddr{loopback, own} {
		if _, ok := a.admitPacket(append([]byte(nil), pkt...), src, vectorWallMs); !ok {
			t.Fatalf("datagram from %v was dropped although WARPKM_ALLOW_LOCAL_PEERS is set", src)
		}
	}
}

func TestRoleSyncNeedsOptInAndAuthentication(t *testing.T) {
	key, _ := vectorKeyAndPacket()
	peer := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 10), Port: DefaultPort}
	a := &Agent{}
	a.setAllowedPeers([]PeerEndpoint{{Addr: peer, Tag: TransportLAN}})
	a.role.Store(uint32(RoleClient))
	roleSync := func(seq uint32, role, edge uint8) []byte {
		buf := make([]byte, 22)
		encodeHeader(buf, Header{MsgType: MsgRoleSync, Seq: seq, SessionID: 0x1234})
		buf[20], buf[21] = role, edge
		return buf
	}
	defer setPairingKey(nil)

	setPairingKey(nil)
	a.allowRemoteRole = true
	a.handlePacket(roleSync(1, RoleHost, EdgeRight), peer)
	if a.role.Load() != uint32(RoleClient) {
		t.Fatalf("unauthenticated ROLE_SYNC switched the role")
	}

	setPairingKey(key)
	a.allowRemoteRole = false
	a.handlePacket(sealPacket(roleSync(2, RoleHost, EdgeRight), key, time.Now().UnixMilli()), peer)
	if a.role.Load() != uint32(RoleClient) {
		t.Fatalf("ROLE_SYNC switched the role without -allow-remote-role")
	}

	a.allowRemoteRole = true
	a.handlePacket(sealPacket(roleSync(3, 7, EdgeRight), key, time.Now().UnixMilli()), peer)
	a.handlePacket(sealPacket(roleSync(4, RoleHost, 9), key, time.Now().UnixMilli()), peer)
	if a.role.Load() != uint32(RoleClient) {
		t.Fatalf("ROLE_SYNC with an invalid role or edge byte was applied")
	}
}

func TestClipboardOnlyFromSessionPeerAndRateLimited(t *testing.T) {
	peer := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 10), Port: DefaultPort}
	other := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 11), Port: DefaultPort}
	a := &Agent{}
	a.setAllowedPeers([]PeerEndpoint{{Addr: peer, Tag: TransportLAN}, {Addr: other, Tag: TransportLAN}})
	a.clipboardSync.Store(true)
	setPairingKey(nil)
	defer setPairingKey(nil)
	seq := uint32(0)
	clip := func(src *net.UDPAddr, text string) string {
		seq++
		buf := make([]byte, HeaderSize+len(text))
		encodeHeader(buf, Header{MsgType: MsgClipboardText, Seq: seq, SessionID: 0x1234})
		copy(buf[HeaderSize:], text)
		a.handlePacket(buf, src)
		a.mu.Lock()
		defer a.mu.Unlock()
		return a.lastClipSent
	}

	if got := clip(peer, "outside"); got != "" {
		t.Fatalf("clipboard accepted outside a control session: %q", got)
	}
	a.mu.Lock()
	a.controlled = true
	a.controllingPeer = peer
	a.mu.Unlock()
	if got := clip(other, "other peer"); got != "" {
		t.Fatalf("clipboard accepted from a peer that is not controlling us: %q", got)
	}
	if got := clip(peer, "first"); got != "first" {
		t.Fatalf("clipboard from the controlling peer was dropped: %q", got)
	}
	if got := clip(peer, "flood"); got != "first" {
		t.Fatalf("clipboard within %v of the previous one was accepted", clipboardMinInterval)
	}

	// Host side: the client that just handed control back keeps a short window.
	a.mu.Lock()
	a.controlled = false
	a.controllingPeer = nil
	a.lastClipRx = time.Time{}
	a.clipGracePeer = other.IP
	a.clipGraceUntil = time.Now().Add(time.Second)
	a.mu.Unlock()
	if got := clip(other, "after leave"); got != "after leave" {
		t.Fatalf("clipboard from the client right after LEAVE was dropped: %q", got)
	}

	// ClipboardSync off (SEC-V1): even the session peer cannot set the clipboard.
	a.mu.Lock()
	a.lastClipRx = time.Time{}
	a.clipGraceUntil = time.Now().Add(time.Second)
	a.mu.Unlock()
	a.clipboardSync.Store(false)
	if got := clip(other, "sync off"); got != "after leave" {
		t.Fatalf("clipboard accepted although ClipboardSync is off: %q", got)
	}
}

func TestReadClipboardSyncSetting(t *testing.T) {
	dir := t.TempDir()
	write := func(name, body string) string {
		p := filepath.Join(dir, name)
		if err := os.WriteFile(p, []byte(body), 0600); err != nil {
			t.Fatal(err)
		}
		return p
	}
	if on, ok := readClipboardSyncSetting(write("off.json", `{"ClipboardSync": false}`)); !ok || on {
		t.Fatalf("ClipboardSync=false read as on=%v ok=%v", on, ok)
	}
	if on, ok := readClipboardSyncSetting(write("on.json", `{"ClipboardSync": true}`)); !ok || !on {
		t.Fatalf("ClipboardSync=true read as on=%v ok=%v", on, ok)
	}
	if on, ok := readClipboardSyncSetting(write("absent.json", `{"Role": "Client"}`)); !ok || !on {
		t.Fatalf("absent ClipboardSync read as on=%v ok=%v, want the default (on)", on, ok)
	}
	if _, ok := readClipboardSyncSetting(write("broken.json", `{"ClipboardSync": fal`)); ok {
		t.Fatalf("unparsable config reported ok: the current setting must be kept")
	}
	if _, ok := readClipboardSyncSetting(filepath.Join(dir, "missing.json")); ok {
		t.Fatalf("missing config reported ok")
	}

	a := &Agent{cfgPath: filepath.Join(dir, "off.json")}
	a.clipboardSync.Store(true)
	a.refreshClipboardSync()
	if a.clipboardSync.Load() {
		t.Fatalf("refreshClipboardSync did not pick up ClipboardSync=false")
	}
	a.cfgPath = filepath.Join(dir, "broken.json")
	a.refreshClipboardSync()
	if a.clipboardSync.Load() {
		t.Fatalf("an unparsable config switched ClipboardSync back on")
	}
}

func TestHostTargetStaysOnOnePeer(t *testing.T) {
	macLAN := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 20), Port: DefaultPort}
	macTS := &net.UDPAddr{IP: net.IPv4(100, 64, 0, 20), Port: DefaultPort}
	phone := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 30), Port: DefaultPort}
	a := &Agent{endpoints: []PeerEndpoint{{Addr: macLAN, Tag: TransportLAN}, {Addr: macTS, Tag: TransportTailscale}, {Addr: phone, Tag: TransportLAN}}}
	t0 := time.Unix(1000, 0)
	ephemeral := func(ep *net.UDPAddr) *net.UDPAddr { return &net.UDPAddr{IP: ep.IP, Port: 50123} }

	a.selectHostTargetLocked(ephemeral(macLAN), 0xA1, t0)
	if a.activePeer != macLAN {
		t.Fatalf("first peer heard: target = %v, want %v", a.activePeer, macLAN)
	}
	a.selectHostTargetLocked(ephemeral(phone), 0xB2, t0.Add(time.Second))
	if a.activePeer != macLAN {
		t.Fatalf("another peer's beacon took the host target: %v", a.activePeer)
	}
	a.selectHostTargetLocked(ephemeral(macTS), 0xA1, t0.Add(2*time.Second))
	if a.activePeer != macTS {
		t.Fatalf("same peer on another route: target = %v, want %v", a.activePeer, macTS)
	}
	a.selectHostTargetLocked(ephemeral(macTS), 0xA9, t0.Add(3*time.Second))
	if a.activePeer != macTS || a.activePeerSession != 0xA9 {
		t.Fatalf("restarted peer (new session, same address) lost the target: %v %08x", a.activePeer, a.activePeerSession)
	}
	a.selectHostTargetLocked(ephemeral(phone), 0xB2, t0.Add(3*time.Second+hostTargetFailover+time.Millisecond))
	if a.activePeer != phone {
		t.Fatalf("silent target was not replaced after %v: %v", hostTargetFailover, a.activePeer)
	}
}

func TestEndpointForUsesConfiguredAddress(t *testing.T) {
	configured := &net.UDPAddr{IP: net.IPv4(192, 0, 2, 10), Port: DefaultPort}
	a := &Agent{endpoints: []PeerEndpoint{{Addr: configured, Tag: TransportLAN}}}
	if got := a.endpointFor(&net.UDPAddr{IP: net.IPv4(192, 0, 2, 10), Port: 50123}); got != configured {
		t.Fatalf("endpointFor(ephemeral port) = %v, want the configured endpoint %v", got, configured)
	}
}
