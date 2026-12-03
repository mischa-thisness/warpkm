package main

import (
	"crypto/rand"
	"encoding/binary"
	"encoding/json"
	"flag"
	"log"
	"net"
	"os"
	"os/signal"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"time"
)

type PeerEndpoint struct {
	Addr *net.UDPAddr
	Tag  uint8
	Name string
}

type Agent struct {
	conn      *net.UDPConn
	sessionID uint32
	seq       atomic.Uint32

	role atomic.Uint32 // RoleClient or RoleHost

	endpoints []PeerEndpoint
	txPackets atomic.Uint64
	rxPackets atomic.Uint64
	boundPort int
	paused    atomic.Bool
	locked    atomic.Bool // LockToCurrent: host mode starts no new capture while set
	cfgPath   string

	// plat is the machine this agent injects into and captures from; nil means newPlatform().
	plat Platform
	// cannotInject is set at startup when this build has no input injection (the Linux stub,
	// COR-21): ENTERs are then refused and HELLO says the peer does not accept control, so a host
	// never crosses into a machine where its input would vanish.
	cannotInject bool

	// allowedPeers holds the IPv4 addresses of the configured endpoints: WKM1 from any other
	// source is dropped. replay rejects repeated authenticated (session, seq) pairs. All four
	// are only touched by the receive loop.
	allowedPeers map[[4]byte]struct{}
	replay       replayGuard
	lastDropLog  time.Time
	droppedSince int

	// allowLocalPeers (WARPKM_ALLOW_LOCAL_PEERS=1, development only) admits WKM1 whose source is
	// this machine. localAddrs holds this machine's IPv4 addresses; the beacon loop refreshes it.
	allowLocalPeers bool
	localAddrs      atomic.Pointer[map[[4]byte]struct{}]
	// allowRemoteRole (-allow-remote-role) lets an authenticated peer switch this daemon between
	// client and host with ROLE_SYNC. Off by default: host mode installs global input hooks.
	allowRemoteRole bool
	// clipboardSync mirrors the ClipboardSync setting (SEC-V1): when false the local clipboard is
	// neither sent on LEAVE nor overwritten by CLIPBOARD_TEXT. Loaded at startup, refreshed from
	// config.json by the beacon loop and set directly by warp_preferences.
	clipboardSync atomic.Bool
	// Control session of the embedded MCP server's warp_switch_target (COR-16): the configured
	// endpoint it sent an ENTER to (nil when none), the sequence number of the last ENTER_ACK
	// received, and whether that peer refused the ENTER.
	mcpTarget   atomic.Pointer[net.UDPAddr]
	mcpEnterAck atomic.Uint32
	mcpRejected atomic.Bool

	mu                   sync.Mutex
	activePeer           *net.UDPAddr
	controllingPeer      *net.UDPAddr
	controllingSessionID uint32
	activeTransport      uint8
	lastPeerRx           time.Time
	controlled         bool  // true when remote host is currently controlling our cursor
	returnEdge         uint8 // edge on OUR screen that hands control back to remote host
	returnEdgeKnown    bool  // returnEdge was set by an ENTER (for the HELLO screen size)
	edgePushAccum      int32 // pixels pushed past returnEdge to confirm intentional return
	enteredAt          time.Time
	lastMoveAt         time.Time
	lastClipSent       string
	lastPeerSessionID  uint32
	lastEnterSessionID uint32
	lastEnterSeq       uint32
	lastMouseSeq       uint32
	hasMouseSeq        bool
	virtX              float64
	virtY              float64
	lastRealX          int32
	lastRealY          int32
	stuckMoves         int32

	// CLIPBOARD_TEXT (SEC-8) is accepted only from the peer of a current control session (the
	// host controlling us, or the client our host mode is sending input to) or from the client
	// that handed control back less than clipboardSessionGrace ago, at most once per
	// clipboardMinInterval. hostSessionPeer and hostSessionID identify the client of the current
	// host-mode capture: its address when the ENTER went out and its session ID. Guarded by mu.
	hostSessionPeer net.IP
	hostSessionID   uint32
	hostCapturing   bool
	clipGracePeer   net.IP
	clipGraceUntil  time.Time
	lastClipRx      time.Time

	// Session ID of the peer activePeer belongs to, and when it was last heard (COR-12).
	// Guarded by mu.
	activePeerSession uint32
	activePeerSeen    time.Time

	// Host-mode capture safety (COR-1, COR-2). activePeerFlags is the HELLO flags byte of the
	// host target; hostEdge is the crossing edge; hostAwaitAck is set while an ENTER to a peer
	// that advertises flags has not been acknowledged since hostEnterAt. Guarded by mu.
	activePeerFlags uint8
	hostEdge        uint8
	hostAwaitAck    bool
	hostEnterAt     time.Time
	hostSafetyOnce  sync.Once
}

const (
	// hostPeerFresh: capture starts only if the host target was heard this recently.
	hostPeerFresh = 2 * time.Second
	// hostPeerTimeout: capture ends when the host target has been silent this long.
	hostPeerTimeout = 2500 * time.Millisecond
	// hostEnterAckTimeout: capture ends when a peer that advertises flags has not acknowledged
	// the ENTER within this time.
	hostEnterAckTimeout = 300 * time.Millisecond
)

// hostTargetFailover is how long the current host-mode target must be silent before another
// configured peer can take its place.
const hostTargetFailover = 3 * time.Second

// selectHostTargetLocked keeps host-mode input on one configured peer (COR-12). The target's
// address follows that peer across its configured routes (same session ID, or same address after
// a restart), but a different peer, such as an Android daemon that also beacons here, takes over
// only once the current target has been silent for hostTargetFailover. Input always goes to the
// configured endpoint, never to the datagram's source port (SEC-2). Caller holds mu.
func (a *Agent) selectHostTargetLocked(src *net.UDPAddr, session uint32, now time.Time) {
	ep := a.endpointFor(src)
	if ep == nil {
		return
	}
	samePeer := a.activePeer != nil &&
		((session != 0 && session == a.activePeerSession) || a.activePeer.IP.Equal(ep.IP))
	if a.activePeer == nil || samePeer || now.Sub(a.activePeerSeen) > hostTargetFailover {
		a.activePeer = ep
		a.activePeerSession = session
		a.activePeerSeen = now
	}
}

const (
	clipboardSessionGrace = 3 * time.Second
	clipboardMinInterval  = 200 * time.Millisecond
)

// fromHostClientLocked reports whether a datagram from src carrying session belongs to the client
// of the current host-mode capture. The client may answer over another of its configured routes
// than the one the ENTER went to, so its session ID counts as well as its address. Caller holds mu.
func (a *Agent) fromHostClientLocked(src *net.UDPAddr, session uint32) bool {
	if src == nil {
		return false
	}
	return (a.hostSessionPeer != nil && a.hostSessionPeer.Equal(src.IP)) ||
		(session != 0 && session == a.hostSessionID)
}

// clipboardAllowedLocked reports whether src may set the local clipboard now and, if so, starts
// the rate-limit interval. Caller holds mu.
func (a *Agent) clipboardAllowedLocked(src *net.UDPAddr, session uint32, now time.Time) bool {
	if src == nil {
		return false
	}
	inSession := (a.controlled && a.controllingPeer != nil && a.controllingPeer.IP.Equal(src.IP)) ||
		(a.hostCapturing && a.fromHostClientLocked(src, session)) ||
		(a.clipGracePeer != nil && a.clipGracePeer.Equal(src.IP) && now.Before(a.clipGraceUntil))
	if !inSession {
		return false
	}
	if !a.lastClipRx.IsZero() && now.Sub(a.lastClipRx) < clipboardMinInterval {
		return false
	}
	a.lastClipRx = now
	return true
}

func clampFloat(v, lo, hi float64) float64 {
	if v < lo {
		return lo
	}
	if v > hi {
		return hi
	}
	return v
}

func clampInt32(v, lo, hi int32) int32 {
	if v < lo {
		return lo
	}
	if v > hi {
		return hi
	}
	return v
}

func randUint32() uint32 {
	var b [4]byte
	_, _ = rand.Read(b[:])
	v := binary.LittleEndian.Uint32(b[:])
	if v == 0 {
		return 1
	}
	return v
}

func clampNorm(val, span int32) uint16 {
	if span <= 1 {
		return 32768
	}
	if val < 0 {
		val = 0
	}
	if val >= span {
		val = span - 1
	}
	return uint16((int64(val) * 65535) / int64(span-1))
}

func edgeEntryPoint(b ScreenBounds, edge uint8, norm uint16, inset int32) (int32, int32) {
	frac := float64(norm) / 65535.0
	switch edge {
	case EdgeRight:
		return b.X + b.W - 1 - inset, b.Y + int32(frac*float64(b.H-1))
	case EdgeLeft:
		return b.X + inset, b.Y + int32(frac*float64(b.H-1))
	case EdgeTop:
		return b.X + int32(frac*float64(b.W-1)), b.Y + inset
	case EdgeBottom:
		return b.X + int32(frac*float64(b.W-1)), b.Y + b.H - 1 - inset
	default:
		return b.X + b.W/2, b.Y + b.H/2
	}
}

// mouseSeqResyncGap is how far back a MOUSE_REL sequence number may jump before it is taken as
// a sender that restarted its counter rather than a late datagram.
const mouseSeqResyncGap = 10000

// mouseSeqStale reports whether a MOUSE_REL numbered seq is a duplicate of, or older than, the
// last one injected (last), so it must be dropped. Comparison is modulo 2^32, so the counter
// may wrap; a jump back of mouseSeqResyncGap or more resynchronises instead of stalling.
func mouseSeqStale(last, seq uint32) bool {
	d := int32(seq - last)
	return d <= 0 && d > -mouseSeqResyncGap
}

func (a *Agent) nextSeq() uint32 {
	return a.seq.Add(1)
}

func (a *Agent) sendTo(addr *net.UDPAddr, pkt []byte) {
	if addr == nil || a.conn == nil {
		return
	}
	if _, err := a.conn.WriteToUDP(sealPacket(pkt, currentPairingKey(), time.Now().UnixMilli()), addr); err == nil {
		a.txPackets.Add(1)
	}
}

func ipv4Key(ip net.IP) ([4]byte, bool) {
	v4 := ip.To4()
	if v4 == nil {
		return [4]byte{}, false
	}
	return [4]byte{v4[0], v4[1], v4[2], v4[3]}, true
}

func (a *Agent) setAllowedPeers(eps []PeerEndpoint) {
	allowed := make(map[[4]byte]struct{}, len(eps))
	for _, ep := range eps {
		if ep.Addr == nil {
			continue
		}
		if k, ok := ipv4Key(ep.Addr.IP); ok {
			allowed[k] = struct{}{}
		}
	}
	a.allowedPeers = allowed
}

// endpointFor returns the configured endpoint with src's address. admitPacket only lets
// configured addresses through, so the fallback to src is never taken for admitted datagrams.
func (a *Agent) endpointFor(src *net.UDPAddr) *net.UDPAddr {
	if src == nil {
		return nil
	}
	for _, ep := range a.endpoints {
		if ep.Addr != nil && ep.Addr.IP.Equal(src.IP) {
			return ep.Addr
		}
	}
	return src
}

// configuredEndpoint returns the configured endpoint with address ip, or nil when ip is not a peer.
func (a *Agent) configuredEndpoint(ip net.IP) *net.UDPAddr {
	if ip == nil {
		return nil
	}
	for _, ep := range a.endpoints {
		if ep.Addr != nil && ep.Addr.IP.Equal(ip) {
			return ep.Addr
		}
	}
	return nil
}

func (a *Agent) isAllowedPeer(src *net.UDPAddr) bool {
	if src == nil {
		return false
	}
	k, ok := ipv4Key(src.IP)
	if !ok {
		return false
	}
	_, allowed := a.allowedPeers[k]
	return allowed
}

// allowLocalPeersFromEnv reports whether WARPKM_ALLOW_LOCAL_PEERS=1 asks to accept WKM1 from this
// machine's own addresses. Development only: any local process could then inject input (SEC-3).
func allowLocalPeersFromEnv() bool {
	return strings.TrimSpace(os.Getenv("WARPKM_ALLOW_LOCAL_PEERS")) == "1"
}

// refreshLocalAddrs records this machine's IPv4 addresses, so a datagram that a local process
// sends to one of them is recognised as local. On error the previous set is kept.
func (a *Agent) refreshLocalAddrs() {
	addrs, err := net.InterfaceAddrs()
	if err != nil {
		return
	}
	set := make(map[[4]byte]struct{}, len(addrs))
	for _, ad := range addrs {
		var ip net.IP
		switch v := ad.(type) {
		case *net.IPNet:
			ip = v.IP
		case *net.IPAddr:
			ip = v.IP
		}
		if k, ok := ipv4Key(ip); ok {
			set[k] = struct{}{}
		}
	}
	a.localAddrs.Store(&set)
}

// isLocalSource reports whether src is this machine: a loopback or unspecified address, or one of
// its own interface addresses.
func (a *Agent) isLocalSource(src *net.UDPAddr) bool {
	if src == nil {
		return false
	}
	if src.IP.IsLoopback() || src.IP.IsUnspecified() {
		return true
	}
	k, ok := ipv4Key(src.IP)
	if !ok {
		return false
	}
	if set := a.localAddrs.Load(); set != nil {
		_, local := (*set)[k]
		return local
	}
	return false
}

// readClipboardSyncSetting returns the ClipboardSync value in the config file at path. ok is
// false when the file cannot be read or parsed, so the caller keeps its current value instead
// of falling back to a default that might switch sync back on.
func readClipboardSyncSetting(path string) (enabled bool, ok bool) {
	if strings.TrimSpace(path) == "" {
		return true, false
	}
	raw, err := os.ReadFile(path)
	if err != nil {
		return true, false
	}
	var v struct {
		ClipboardSync *bool `json:"ClipboardSync"`
	}
	if err := json.Unmarshal(raw, &v); err != nil {
		return true, false
	}
	if v.ClipboardSync == nil {
		return true, true // key absent: the documented default (on)
	}
	return *v.ClipboardSync, true
}

// refreshClipboardSync reloads ClipboardSync from the agent's config file and logs changes.
func (a *Agent) refreshClipboardSync() {
	enabled, ok := readClipboardSyncSetting(a.cfgPath)
	if !ok {
		return
	}
	if old := a.clipboardSync.Swap(enabled); old != enabled {
		log.Printf("[clipboard] ClipboardSync is now %v", enabled)
	}
}

// noteDrop logs dropped datagrams at most every 10 s so a flood cannot fill the log.
func (a *Agent) noteDrop(src *net.UDPAddr, reason string, now time.Time) {
	a.droppedSince++
	if now.Sub(a.lastDropLog) < 10*time.Second {
		return
	}
	log.Printf("[auth] dropped WKM1 datagram from %v: %s (%d dropped since last report)", src, reason, a.droppedSince)
	a.lastDropLog = now
	a.droppedSince = 0
}

// admitPacket is the only way into handlePacket: it drops datagrams from addresses that are
// not configured peers or that belong to this machine (any local process could send those,
// SEC-3), verifies the PairingSecret framing (see wireauth.go) and rejects replayed
// authenticated datagrams. It returns the datagram as plain version 1.
func (a *Agent) admitPacket(raw []byte, src *net.UDPAddr, nowMs int64) ([]byte, bool) {
	if !a.isAllowedPeer(src) {
		a.noteDrop(src, "source address is not a configured peer", time.UnixMilli(nowMs))
		return nil, false
	}
	if !a.allowLocalPeers && a.isLocalSource(src) {
		a.noteDrop(src, "source is this machine (loopback or a local address)", time.UnixMilli(nowMs))
		return nil, false
	}
	key := currentPairingKey()
	data, err := openPacket(raw, key, nowMs)
	if err != nil {
		a.noteDrop(src, err.Error(), time.UnixMilli(nowMs))
		return nil, false
	}
	// Every peer shares one key, so an authenticated datagram this agent sent could be reflected
	// back to it from a peer's address (e.g. its own ROLE_SYNC). Its session ID gives it away.
	if len(key) != 0 && a.sessionID != 0 && binary.LittleEndian.Uint32(data[16:20]) == a.sessionID {
		a.noteDrop(src, "datagram carries this agent's own session (reflected)", time.UnixMilli(nowMs))
		return nil, false
	}
	// PONG echoes the PING's sequence number, so it is not part of the sender's sequence space.
	if len(key) != 0 && data[3] != MsgPong {
		if !a.replay.accept(binary.LittleEndian.Uint32(data[16:20]), binary.LittleEndian.Uint32(data[4:8]), nowMs) {
			return nil, false
		}
	}
	return data, true
}

// sendThrice sends pkt now and again after 1 ms and 3 ms, so one dropped Wi-Fi packet never
// leaves a hand-off half done. Receivers deduplicate by (session, seq).
func (a *Agent) sendThrice(addr *net.UDPAddr, pkt []byte) {
	a.sendTo(addr, pkt)
	go func(dst *net.UDPAddr, payload []byte) {
		time.Sleep(1 * time.Millisecond)
		a.sendTo(dst, payload)
		time.Sleep(2 * time.Millisecond)
		a.sendTo(dst, payload)
	}(addr, append([]byte(nil), pkt...))
}

// acceptsControl reports whether this peer would take an ENTER now (COR-1): not paused and not
// itself capturing input for another peer in host mode.
func (a *Agent) acceptsControl() bool {
	if a.cannotInject || a.paused.Load() {
		return false
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	return !a.hostCapturing
}

// sendEnterAck tells the host that its ENTER (enterSeq) was accepted.
func (a *Agent) sendEnterAck(addr *net.UDPAddr, enterSeq uint32) {
	var buf [24]byte
	n := encodeEnterAck(buf[:], Header{
		MsgType:     MsgEnterAck,
		Seq:         a.nextSeq(),
		TimestampNs: uint64(time.Now().UnixNano()),
		SessionID:   a.sessionID,
	}, enterSeq)
	a.sendThrice(addr, buf[:n])
}

// rejectEnter answers an ENTER this peer will not take with a LEAVE flagged as a rejection, so
// the host releases its capture at once instead of sending input nobody injects (COR-1). ourEdge
// is the edge the host's cursor would have entered on; normPos is the ENTER's position.
func (a *Agent) rejectEnter(addr *net.UDPAddr, ourEdge uint8, normPos uint16) {
	var buf [24]byte
	n := encodeEdgeEvent(buf[:], Header{
		MsgType:     MsgLeave,
		Seq:         a.nextSeq(),
		TimestampNs: uint64(time.Now().UnixNano()),
		SessionID:   a.sessionID,
	}, ourEdge, normPos)
	buf[21] = LeaveFlagRejected
	a.sendThrice(addr, buf[:n])
}

func (a *Agent) sendLeave(addr *net.UDPAddr, edge uint8, norm uint16) {
	var buf [32]byte
	h := Header{
		MsgType:     MsgLeave,
		Seq:         a.nextSeq(),
		TimestampNs: uint64(time.Now().UnixNano()),
		SessionID:   a.sessionID,
	}
	n := encodeEdgeEvent(buf[:], h, edge, norm)
	// Send 3 copies (0ms, 1ms, 3ms) so a dropped Wi-Fi packet never traps the cursor!
	a.sendThrice(addr, buf[:n])

	// Also push local clipboard text back to host on return if changed (only with ClipboardSync on)
	if !a.clipboardSync.Load() {
		return
	}
	if clip := a.platform().ClipboardText(); clip != "" {
		a.mu.Lock()
		changed := clip != a.lastClipSent
		if changed {
			a.lastClipSent = clip
		}
		a.mu.Unlock()
		// Never replace the host's clipboard with a cut-off copy (COR-18): text over the
		// CLIPBOARD_TEXT limit is not synced automatically; say so once per clipboard change.
		if changed && len(clip) > MaxClipboardBytes {
			log.Printf("[clipboard] not synced: %d bytes exceeds the %d-byte limit", len(clip), MaxClipboardBytes)
			changed = false
		}
		if changed {
			cbuf := make([]byte, HeaderSize+len(clip))
			encodeHeader(cbuf, Header{
				MsgType:     MsgClipboardText,
				Seq:         a.nextSeq(),
				TimestampNs: uint64(time.Now().UnixNano()),
				SessionID:   a.sessionID,
			})
			copy(cbuf[HeaderSize:], clip)
			a.sendTo(addr, cbuf)
		}
	}
}

func (a *Agent) handlePacket(raw []byte, src *net.UDPAddr) {
	recvStart := time.Now()
	data, ok := a.admitPacket(raw, src, recvStart.UnixMilli())
	if !ok {
		return
	}
	h, err := decodeHeader(data)
	if err != nil {
		return
	}
	a.rxPackets.Add(1)

	// Instant ultra-low-latency PING -> PONG echo (zero lock!)
	if h.MsgType == MsgPing && len(data) >= 32 {
		benchID := binary.LittleEndian.Uint32(data[20:24])
		clientSendNs := binary.LittleEndian.Uint64(data[24:32])
		procUs := uint32(time.Since(recvStart).Microseconds())
		var resp [36]byte
		n := encodePong(resp[:], Header{
			MsgType:     MsgPong,
			Seq:         h.Seq,
			TimestampNs: uint64(time.Now().UnixNano()),
			SessionID:   a.sessionID,
		}, benchID, clientSendNs, procUs)
		a.sendTo(src, resp[:n])
		// The controlling host's once-a-second PINGs are a heartbeat too: without them two lost
		// HELLOs while the user is idle released control (COR-8).
		a.mu.Lock()
		if a.controlled && a.controllingSessionID != 0 && h.SessionID == a.controllingSessionID {
			a.lastPeerRx = recvStart
		}
		// Likewise for the host-mode target's liveness (COR-2).
		if !a.controlled && a.activePeer != nil && h.SessionID != 0 && h.SessionID == a.activePeerSession {
			a.activePeerSeen = recvStart
		}
		a.mu.Unlock()
		return
	}

	a.mu.Lock()
	if a.controlled && a.controllingPeer != nil {
		if a.controllingSessionID != 0 && h.SessionID == a.controllingSessionID {
			// Any packet of the controlling session counts as a heartbeat, whichever configured
			// route it came over; follow the host when it moves (LAN to Tailscale failover, COR-8).
			a.lastPeerRx = recvStart
			if !src.IP.Equal(a.controllingPeer.IP) {
				log.Printf("[client] controlling host moved from %v to %v", a.controllingPeer, src)
				a.controllingPeer = src
				a.activePeer = a.endpointFor(src)
				a.activePeerSeen = recvStart
			}
		} else if src.IP.Equal(a.controllingPeer.IP) {
			a.lastPeerRx = recvStart
			if a.controllingSessionID != 0 && h.SessionID != a.controllingSessionID && h.MsgType != MsgEnter {
				// Active controlling host restarted while controlling us — release everything safely
				a.controlled = false
				a.controllingSessionID = 0
				a.hasMouseSeq = false
				a.mu.Unlock()
				a.platform().ReleaseAllInjected()
				a.mu.Lock()
			}
		}
	} else {
		a.lastPeerRx = recvStart
		a.lastPeerSessionID = h.SessionID
		a.selectHostTargetLocked(src, h.SessionID, recvStart)
	}
	a.mu.Unlock()

	switch h.MsgType {
	case MsgHello:
		// Reply with HELLO_ACK carrying our current screen dimensions and role
		sw, sh := a.helloScreenSize()
		var resp [32]byte
		tag := TransportLAN
		if len(data) >= 22 {
			tag = data[21]
		}
		n := encodeHello(resp[:], Header{
			MsgType:     MsgHelloAck,
			Seq:         a.nextSeq(),
			TimestampNs: uint64(time.Now().UnixNano()),
			SessionID:   a.sessionID,
		}, uint8(a.role.Load()), tag, sw, sh, a.platform().OSCode(), helloFlags(a.acceptsControl()))
		a.sendTo(src, resp[:n])
		a.noteTargetFlags(src, h.SessionID, data)

	case MsgHelloAck:
		// Peer alive; remember whether it takes control.
		a.noteTargetFlags(src, h.SessionID, data)

	case MsgEnterAck:
		// The client took our ENTER (COR-1), possibly answering over another of its routes.
		if len(data) >= 24 {
			a.mcpEnterAck.Store(binary.LittleEndian.Uint32(data[20:24]))
		}
		a.mu.Lock()
		if a.hostCapturing && a.fromHostClientLocked(src, h.SessionID) {
			a.hostAwaitAck = false
		}
		a.mu.Unlock()

	case MsgEnter:
		if len(data) < 24 {
			return
		}
		hostEdge := data[20]
		if hostEdge > EdgeBottom {
			a.noteDrop(src, "ENTER ignored: invalid edge", recvStart)
			return
		}
		normPos := binary.LittleEndian.Uint16(data[22:24])
		ourEdge := oppositeEdge(hostEdge)

		// Unconditionally deduplicate 3x redundant Wi-Fi ENTER copies by (sessionID, seq),
		// even if a fast bounce already cleared a.controlled!
		a.mu.Lock()
		if h.SessionID == a.lastEnterSessionID && h.Seq == a.lastEnterSeq {
			a.mu.Unlock()
			return
		}
		a.lastEnterSessionID = h.SessionID
		a.lastEnterSeq = h.Seq
		// Paused, or capturing for another peer in host mode: say so instead of dropping the
		// ENTER silently, which would leave the host capturing into the void (COR-1).
		if a.cannotInject || a.paused.Load() || a.hostCapturing {
			a.mu.Unlock()
			a.rejectEnter(a.endpointFor(src), ourEdge, normPos)
			log.Printf("[client] ENTER from %v rejected: not accepting control (paused, in host capture, or no input injection on this platform)", src)
			return
		}
		if a.controlled && a.returnEdge == ourEdge && time.Since(a.enteredAt) < 120*time.Millisecond {
			a.mu.Unlock()
			a.sendEnterAck(a.endpointFor(src), h.Seq) // already controlled by this host: the session stands
			return
		}
		a.mu.Unlock()

		b := a.platform().ScreenBounds()
		ex, ey := edgeEntryPoint(b, ourEdge, normPos, a.platform().EntryInset())
		a.platform().SetCursorPos(ex, ey)
		rx, ry, posOK := a.platform().CursorPos()
		if !posOK {
			rx, ry = ex, ey
		}

		now := time.Now()
		a.mu.Lock()
		a.controlled = true
		a.controllingPeer = src
		a.controllingSessionID = h.SessionID
		a.activePeer = a.endpointFor(src)
		a.activePeerSession = h.SessionID
		a.activePeerSeen = now
		a.lastPeerRx = now
		a.returnEdge = ourEdge
		a.returnEdgeKnown = true
		a.edgePushAccum = 0
		a.enteredAt = now
		a.lastMoveAt = now
		a.hasMouseSeq = false
		a.virtX = float64(ex)
		a.virtY = float64(ey)
		a.lastRealX = rx
		a.lastRealY = ry
		a.stuckMoves = 0
		a.mu.Unlock()
		a.sendEnterAck(a.endpointFor(src), h.Seq)
		log.Printf("[client] ENTER from %v hostEdge=%d -> ourEdge=%d pos=(%d,%d) screen=%dx%d", src, hostEdge, ourEdge, ex, ey, b.W, b.H)

	case MsgLeave:
		// The target of the MCP control session refused its ENTER or handed control back (COR-16).
		// Outside a host-mode capture that is all the LEAVE means: the cursor here stays put.
		if t := a.mcpTarget.Load(); t != nil && len(data) >= 24 && t.IP.Equal(src.IP) {
			if data[21]&LeaveFlagRejected != 0 {
				a.mcpRejected.Store(true)
			}
			a.mcpTarget.CompareAndSwap(t, nil)
			a.mu.Lock()
			capturing := a.hostCapturing
			a.mu.Unlock()
			if !capturing {
				return
			}
		}
		// Only relevant when we are Host and remote client returns cursor to us
		if a.role.Load() == uint32(RoleHost) && len(data) >= 24 {
			remoteEdge := data[20]
			if remoteEdge > EdgeBottom {
				a.noteDrop(src, "LEAVE ignored: invalid edge", recvStart)
				return
			}
			normPos := binary.LittleEndian.Uint16(data[22:24])
			rejected := data[21]&LeaveFlagRejected != 0
			a.mu.Lock()
			// hostReleaseToLocal below ends the hook's capture whoever sent the LEAVE, so the
			// capture state must end with it; a stale flag would later refuse ENTERs and let the
			// safety loop warp the cursor back to the edge.
			a.hostCapturing = false
			a.hostAwaitAck = false
			if a.fromHostClientLocked(src, h.SessionID) {
				// The client pushes its clipboard around LEAVE: keep its window open briefly.
				a.clipGracePeer = src.IP
				a.clipGraceUntil = recvStart.Add(clipboardSessionGrace)
			}
			if rejected && a.activePeer != nil &&
				(a.activePeer.IP.Equal(src.IP) || (h.SessionID != 0 && h.SessionID == a.activePeerSession)) {
				// The client refused our ENTER (COR-1): do not cross again until its next HELLO
				// says it accepts control.
				a.activePeerFlags = HelloFlagAdvertised
			}
			a.mu.Unlock()
			if rejected {
				log.Printf("[host] %v refused ENTER (not accepting control): input stays here", src)
			}
			a.platform().HostReleaseToLocal(oppositeEdge(remoteEdge), normPos)
		}

	case MsgMouseRel:
		if len(data) < 26 {
			return
		}
		dx := int16(binary.LittleEndian.Uint16(data[20:22]))
		dy := int16(binary.LittleEndian.Uint16(data[22:24]))

		a.mu.Lock()
		ctrl := a.controlled && (a.controllingSessionID == 0 || h.SessionID == a.controllingSessionID)
		if !ctrl {
			a.mu.Unlock()
			return
		}
		if a.hasMouseSeq && mouseSeqStale(a.lastMouseSeq, h.Seq) {
			a.mu.Unlock()
			return
		}
		a.lastMouseSeq = h.Seq
		a.hasMouseSeq = true
		rEdge := a.returnEdge
		enteredAt := a.enteredAt
		prevMoveAt := a.lastMoveAt
		now := time.Now()
		a.lastMoveAt = now
		a.mu.Unlock()

		// Defense-in-depth: drop any giant host warp-jump spike right after ENTER before injecting!
		if now.Sub(enteredAt) < 80*time.Millisecond && (dx > 400 || dx < -400 || dy > 400 || dy < -400) {
			return
		}

		injOK := a.platform().InjectMouseRel(dx, dy)
		cx, cy, posOK := a.platform().CursorPos()
		b := a.platform().ScreenBounds()
		dtSec := now.Sub(prevMoveAt).Seconds()
		vGain := a.platform().VirtualGain(dx, dy, dtSec)

		// Hybrid real + calibrated virtual cursor tracking
		a.mu.Lock()
		useVirtual := false
		minX, maxX := float64(b.X), float64(b.X+b.W-1)
		minY, maxY := float64(b.Y), float64(b.Y+b.H-1)
		if !injOK || !posOK {
			a.stuckMoves++
			a.virtX = clampFloat(a.virtX+float64(dx)*vGain, minX, maxX)
			a.virtY = clampFloat(a.virtY+float64(dy)*vGain, minY, maxY)
			useVirtual = true
		} else if cx != a.lastRealX || cy != a.lastRealY {
			a.stuckMoves = 0
			a.lastRealX = cx
			a.lastRealY = cy
			a.virtX = float64(cx)
			a.virtY = float64(cy)
		} else if dx != 0 || dy != 0 {
			// Real cursor did not move: either pinned at an outer screen border, async lag, or UIPI drop
			pinnedAtBorder := (cx <= b.X && dx < 0) || (cx >= b.X+b.W-1 && dx > 0) ||
				(cy <= b.Y && dy < 0) || (cy >= b.Y+b.H-1 && dy > 0)
			if !pinnedAtBorder {
				a.stuckMoves++
				a.virtX = clampFloat(a.virtX+float64(dx)*vGain, minX, maxX)
				a.virtY = clampFloat(a.virtY+float64(dy)*vGain, minY, maxY)
				if a.stuckMoves >= 3 {
					useVirtual = true
				}
			}
		}
		effX, effY := cx, cy
		if useVirtual {
			effX, effY = int32(a.virtX+0.5), int32(a.virtY+0.5)
		}
		a.mu.Unlock()

		// 100ms grace window after entry prevents accidental double-bounce across the seam
		if now.Sub(enteredAt) < 100*time.Millisecond {
			return
		}

		// Check if cursor pushed into our return edge to seamlessly hand control back to host
		atEdge := false
		var push int32
		var norm uint16

		switch rEdge {
		case EdgeRight:
			if effX >= b.X+b.W-1 && dx > 0 {
				atEdge = true
				push = int32(dx)
				norm = clampNorm(effY-b.Y, b.H)
			}
		case EdgeLeft:
			if effX <= b.X && dx < 0 {
				atEdge = true
				push = int32(-dx)
				norm = clampNorm(effY-b.Y, b.H)
			}
		case EdgeTop:
			if effY <= b.Y && dy < 0 {
				atEdge = true
				push = int32(-dy)
				norm = clampNorm(effX-b.X, b.W)
			}
		case EdgeBottom:
			if effY >= b.Y+b.H-1 && dy > 0 {
				atEdge = true
				push = int32(dy)
				norm = clampNorm(effX-b.X, b.W)
			}
		}

		a.mu.Lock()
		if atEdge {
			a.edgePushAccum += push
			if a.edgePushAccum >= a.platform().ReturnPush() {
				leaveDst := a.controllingPeer
				if leaveDst == nil {
					leaveDst = src
				}
				a.controlled = false
				a.controllingSessionID = 0
				a.edgePushAccum = 0
				a.stuckMoves = 0
				a.mu.Unlock()
				a.platform().ReleaseAllInjected()
				a.platform().OnClientLeave()
				a.sendLeave(leaveDst, rEdge, norm)
				log.Printf("[client] LEAVE back to %v edge=%d norm=%d virtual=%v", src, rEdge, norm, useVirtual)
				return
			}
		} else {
			a.edgePushAccum = 0
		}
		a.mu.Unlock()

	case MsgMouseBtn:
		if len(data) < 22 {
			return
		}
		btn := data[20]
		down := data[21] != 0
		a.mu.Lock()
		ctrl := a.controlled && (a.controllingSessionID == 0 || h.SessionID == a.controllingSessionID)
		a.mu.Unlock()
		if down && !ctrl {
			return
		}
		a.platform().TrackMouseBtn(btn, down)

	case MsgMouseWheel:
		if len(data) < 25 {
			return
		}
		a.mu.Lock()
		ctrl := a.controlled && (a.controllingSessionID == 0 || h.SessionID == a.controllingSessionID)
		a.mu.Unlock()
		if !ctrl {
			return
		}
		dx := int16(binary.LittleEndian.Uint16(data[20:22]))
		dy := int16(binary.LittleEndian.Uint16(data[22:24]))
		flags := data[24]
		a.platform().InjectMouseWheel(dx, dy, flags)

	case MsgKey:
		if len(data) < 24 {
			return
		}
		hid := binary.LittleEndian.Uint16(data[20:22])
		down := data[22] != 0
		a.mu.Lock()
		ctrl := a.controlled && (a.controllingSessionID == 0 || h.SessionID == a.controllingSessionID)
		a.mu.Unlock()
		if down && !ctrl {
			return
		}
		a.platform().InjectKey(hid, down)

	case MsgReleaseAll:
		a.mu.Lock()
		if a.controlled && a.controllingSessionID != 0 && h.SessionID != a.controllingSessionID {
			a.mu.Unlock()
			return
		}
		wasCtrl := a.controlled
		a.controlled = false
		a.controllingSessionID = 0
		a.edgePushAccum = 0
		a.mu.Unlock()
		a.platform().ReleaseAllInjected()
		if wasCtrl {
			a.platform().OnClientLeave()
		}

	case MsgClipboardText:
		if len(data) > HeaderSize {
			if !a.clipboardSync.Load() {
				a.noteDrop(src, "CLIPBOARD_TEXT ignored: ClipboardSync is off", recvStart)
				return
			}
			txt := string(data[HeaderSize:])
			a.mu.Lock()
			allowed := a.clipboardAllowedLocked(src, h.SessionID, recvStart)
			if allowed {
				a.lastClipSent = txt
			}
			a.mu.Unlock()
			if !allowed {
				a.noteDrop(src, "CLIPBOARD_TEXT outside a control session with this peer, or too frequent", recvStart)
				return
			}
			a.platform().SetClipboardText(txt)
		}

	case MsgRoleSync:
		// Peer tells us what role WE should adopt (0=Client, 1=Host) and crossing edge.
		// Host mode installs global hooks that forward local input to the peer, so a role
		// change is accepted only with -allow-remote-role and from an authenticated peer (SEC-7).
		if len(data) >= 22 {
			if !a.allowRemoteRole || len(currentPairingKey()) == 0 {
				a.noteDrop(src, "ROLE_SYNC ignored: needs -allow-remote-role and a PairingSecret", recvStart)
				return
			}
			newRole := data[20]
			newEdge := data[21]
			if newRole == RoleDual {
				// A desktop in Dual mode asks its peer to be Dual too. That role does not exist
				// here; storing it would turn off host-side LEAVE handling and misreport the role.
				current := "client"
				if a.role.Load() == uint32(RoleHost) {
					current = "host"
				}
				log.Printf("[role] ROLE_SYNC to Dual ignored: warpkm-peer supports only client or host, keeping %s", current)
				return
			}
			if newRole > RoleHost || newEdge > EdgeBottom {
				a.noteDrop(src, "ROLE_SYNC ignored: invalid role or edge", recvStart)
				return
			}
			a.setRole(newRole, newEdge)
		}
	}
}

// setRole switches this daemon between client and host, for ROLE_SYNC and for the MCP tools
// (COR-15): host mode installs the capture hooks for edge; leaving host mode removes them and
// ends a capture in progress.
func (a *Agent) setRole(newRole, edge uint8) {
	oldRole := uint8(a.role.Swap(uint32(newRole)))
	if newRole == RoleHost {
		a.mu.Lock()
		a.controlled = false
		a.mu.Unlock()
		a.platform().ReleaseAllInjected()
		a.enableHostMode(edge)
		log.Printf("[role] Switched to HOST mode (edge=%d)", edge)
	} else if oldRole == RoleHost {
		a.mu.Lock()
		wasCapturing := a.hostCapturing
		dst := a.activePeer
		a.hostCapturing = false
		a.hostAwaitAck = false
		a.mu.Unlock()
		a.platform().StopHostCapture()
		if wasCapturing {
			a.sendReleaseAll(dst)
		}
		log.Printf("[role] Switched to CLIENT mode")
	}
}

// applyConfiguredRole applies a Role value ("host", "client" or "dual") set through the MCP tools
// and returns the role in effect. Dual exists only in the desktop apps: the daemon keeps its role.
func (a *Agent) applyConfiguredRole(role, crossingEdge string) string {
	switch strings.ToLower(role) {
	case "host":
		if a.role.Load() != uint32(RoleHost) {
			a.setRole(RoleHost, edgeFromName(crossingEdge))
		}
	case "client":
		if a.role.Load() == uint32(RoleHost) {
			a.setRole(RoleClient, EdgeRight)
		}
	}
	if a.role.Load() == uint32(RoleHost) {
		return "host"
	}
	return "client"
}

// edgeFromName maps a CrossingEdge value to its wire edge; anything else is the default, right.
func edgeFromName(name string) uint8 {
	switch strings.ToLower(strings.TrimSpace(name)) {
	case "left":
		return EdgeLeft
	case "top":
		return EdgeTop
	case "bottom":
		return EdgeBottom
	}
	return EdgeRight
}

// setPaused pauses or resumes this peer (COR-15). Pausing also ends a host-mode capture and hands
// a control session of a remote host back at once, instead of only refusing the next ENTER.
func (a *Agent) setPaused(paused bool) {
	if a.paused.Swap(paused) == paused || !paused {
		return
	}
	a.hostReleaseCapture("paused")
	a.controlWatchdog(time.Now())
}

// noteTargetFlags records the HELLO / HELLO_ACK flags byte when it comes from the host-mode
// target, so host mode crosses only to a peer that accepts control (COR-1).
func (a *Agent) noteTargetFlags(src *net.UDPAddr, session uint32, data []byte) {
	if len(data) < 28 || src == nil {
		return
	}
	a.mu.Lock()
	if a.activePeer != nil && (a.activePeer.IP.Equal(src.IP) || (session != 0 && session == a.activePeerSession)) {
		a.activePeerFlags = data[27]
	}
	a.mu.Unlock()
}

func (a *Agent) sendReleaseAll(dst *net.UDPAddr) {
	var buf [HeaderSize]byte
	encodeHeader(buf[:], Header{
		MsgType: MsgReleaseAll, Seq: a.nextSeq(), TimestampNs: uint64(time.Now().UnixNano()), SessionID: a.sessionID,
	})
	a.sendTo(dst, buf[:])
}

// hostCanEnter reports whether host mode may start capturing now (COR-2): not paused, not locked
// to this machine (LockToCurrent), not controlled ourselves, and the host target was heard within
// hostPeerFresh and accepts control.
func (a *Agent) hostCanEnter(now time.Time) bool {
	if a.paused.Load() || a.locked.Load() {
		return false
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	return a.activePeer != nil && !a.controlled &&
		!a.activePeerSeen.IsZero() && now.Sub(a.activePeerSeen) < hostPeerFresh &&
		peerAcceptsControl(a.activePeerFlags)
}

// hostReleaseCapture ends host-mode capture from this side: input goes back to this machine and
// the peer is told to release whatever it still holds (COR-2).
func (a *Agent) hostReleaseCapture(reason string) {
	a.mu.Lock()
	if !a.hostCapturing {
		a.mu.Unlock()
		return
	}
	dst := a.activePeer
	edge := a.hostEdge
	a.hostCapturing = false
	a.hostAwaitAck = false
	a.mu.Unlock()
	log.Printf("[host] %s — input returned to this machine", reason)
	a.platform().HostReleaseToLocal(edge, 32768)
	a.platform().ReleaseAllInjected()
	a.sendReleaseAll(dst)
}

// hostSafetyLoop ends a capture whose ENTER was never acknowledged or whose peer went silent, so
// host mode can never keep this machine's mouse and keyboard with nobody on the other end (COR-2).
func (a *Agent) hostSafetyLoop() {
	ticker := time.NewTicker(100 * time.Millisecond)
	defer ticker.Stop()
	for now := range ticker.C {
		a.mu.Lock()
		capturing := a.hostCapturing
		noAck := capturing && a.hostAwaitAck && now.Sub(a.hostEnterAt) > hostEnterAckTimeout
		silent := capturing && now.Sub(a.activePeerSeen) > hostPeerTimeout
		if noAck {
			a.activePeerFlags = HelloFlagAdvertised // do not cross again before its next HELLO
		}
		a.mu.Unlock()
		switch {
		case noAck:
			a.hostReleaseCapture("peer did not acknowledge ENTER")
		case silent:
			a.hostReleaseCapture("peer heartbeat timeout while capturing")
		}
	}
}

func (a *Agent) enableHostMode(edge uint8) {
	a.mu.Lock()
	a.hostEdge = edge
	a.mu.Unlock()
	a.hostSafetyOnce.Do(func() { go a.hostSafetyLoop() })
	a.platform().StartHostCapture(edge, hostEventHandler{
		canEnter: func() bool { return a.hostCanEnter(time.Now()) },
		onEnter: func(e uint8, norm uint16) {
			now := time.Now()
			seq := a.nextSeq()
			a.mu.Lock()
			dst := a.activePeer
			if dst != nil {
				a.hostSessionPeer = dst.IP
				a.hostSessionID = a.activePeerSession
				a.hostCapturing = true
				a.hostAwaitAck = peerAcksEnter(a.activePeerFlags)
				a.hostEnterAt = now
			}
			a.mu.Unlock()
			if dst == nil {
				// No peer to send to: never keep the capture the hook just started.
				a.platform().HostReleaseToLocal(e, norm)
				return
			}
			var buf [24]byte
			n := encodeEdgeEvent(buf[:], Header{
				MsgType: MsgEnter, Seq: seq, TimestampNs: uint64(now.UnixNano()), SessionID: a.sessionID,
			}, e, norm)
			// Three copies like the other engines, so one lost datagram does not strand the capture.
			a.sendThrice(dst, buf[:n])
		},
		onRel: func(dx, dy int16) {
			a.mu.Lock()
			dst := a.activePeer
			a.mu.Unlock()
			var buf [26]byte
			n := encodeMouseRel(buf[:], Header{
				MsgType: MsgMouseRel, Seq: a.nextSeq(), TimestampNs: uint64(time.Now().UnixNano()), SessionID: a.sessionID,
			}, dx, dy, 0)
			a.sendTo(dst, buf[:n])
		},
		onBtn: func(btn uint8, down bool) {
			a.mu.Lock()
			dst := a.activePeer
			a.mu.Unlock()
			var buf [22]byte
			n := encodeMouseBtn(buf[:], Header{
				MsgType: MsgMouseBtn, Seq: a.nextSeq(), TimestampNs: uint64(time.Now().UnixNano()), SessionID: a.sessionID,
			}, btn, down)
			a.sendTo(dst, buf[:n])
		},
		onWheel: func(dx, dy int16, flags uint8) {
			a.mu.Lock()
			dst := a.activePeer
			a.mu.Unlock()
			var buf [25]byte
			n := encodeMouseWheel(buf[:], Header{
				MsgType: MsgMouseWheel, Seq: a.nextSeq(), TimestampNs: uint64(time.Now().UnixNano()), SessionID: a.sessionID,
			}, dx, dy, flags)
			a.sendTo(dst, buf[:n])
		},
		onKey: func(hid uint16, down bool) {
			a.mu.Lock()
			dst := a.activePeer
			a.mu.Unlock()
			var buf [24]byte
			n := encodeKey(buf[:], Header{
				MsgType: MsgKey, Seq: a.nextSeq(), TimestampNs: uint64(time.Now().UnixNano()), SessionID: a.sessionID,
			}, hid, down, 0)
			a.sendTo(dst, buf[:n])
		},
		// The local panic chord ended capture: make the peer release everything it holds.
		onRelease: func() {
			a.mu.Lock()
			dst := a.activePeer
			a.hostCapturing = false
			a.hostAwaitAck = false
			a.mu.Unlock()
			a.sendReleaseAll(dst)
		},
	})
}

// helloScreenSize is the screen_w/screen_h advertised in HELLO and HELLO_ACK: the local display
// adjoining the crossing edge (spec/wkm1.md, COR-32). As host that is the host edge; as client the
// edge the last ENTER came in on, or the primary display before the first ENTER.
func (a *Agent) helloScreenSize() (uint16, uint16) {
	edge := EdgeUnknown
	a.mu.Lock()
	if a.role.Load() == uint32(RoleHost) {
		edge = a.hostEdge
	} else if a.returnEdgeKnown {
		edge = a.returnEdge
	}
	a.mu.Unlock()
	w, h := a.platform().EdgeDisplaySize(edge)
	return uint16(clampInt32(w, 0, 65535)), uint16(clampInt32(h, 0, 65535))
}

func (a *Agent) beaconLoop(stop <-chan struct{}) {
	ticker := time.NewTicker(1 * time.Second)
	defer ticker.Stop()

	sendAll := func() {
		sw, sh := a.helloScreenSize()
		var buf [32]byte
		for _, ep := range a.endpoints {
			n := encodeHello(buf[:], Header{
				MsgType:     MsgHello,
				Seq:         a.nextSeq(),
				TimestampNs: uint64(time.Now().UnixNano()),
				SessionID:   a.sessionID,
			}, uint8(a.role.Load()), ep.Tag, sw, sh, a.platform().OSCode(), helloFlags(a.acceptsControl()))
			a.sendTo(ep.Addr, buf[:n])
		}
	}

	sendAll()
	ticks := 0
	for {
		select {
		case <-stop:
			return
		case <-ticker.C:
			sendAll()
			// Interface addresses change with DHCP, Wi-Fi roaming and VPNs (SEC-3 local-source check).
			ticks++
			if ticks%30 == 0 {
				a.refreshLocalAddrs()
			}
			// The GUI or another tool may change ClipboardSync in config.json while we run.
			if ticks%5 == 0 {
				a.refreshClipboardSync()
			}
			a.controlWatchdog(time.Now())
		}
	}
}

// controlHeartbeatTimeout: a controlled client releases everything when the controlling host has
// been silent this long.
const controlHeartbeatTimeout = 2500 * time.Millisecond

// controlWatchdog runs once a second from beaconLoop. It ends a control session whose host went
// silent (heartbeat timeout) or that arrives while this peer is paused, releasing every injected
// key and button and telling the host with a LEAVE.
func (a *Agent) controlWatchdog(now time.Time) {
	// Safety timeout: if remote host disappeared while controlling us, release stuck keys
	a.mu.Lock()
	stuck := a.controlled && !a.lastPeerRx.IsZero() && now.Sub(a.lastPeerRx) > controlHeartbeatTimeout
	stuckDst := a.endpointFor(a.controllingPeer)
	stuckEdge := a.returnEdge
	if stuck {
		a.controlled = false
		a.controllingSessionID = 0
		a.edgePushAccum = 0
	}
	a.mu.Unlock()
	if stuck {
		log.Println("[safety] Host heartbeat timeout while controlled — releasing all keys/buttons")
		a.platform().ReleaseAllInjected()
		a.platform().OnClientLeave()
		// Tell the host too, in case only its packets to us are being lost: otherwise it
		// keeps capturing while we no longer inject anything (COR-8).
		a.sendLeave(stuckDst, stuckEdge, 32768)
	}
	// Paused while a host controls us: hand control back instead of ignoring its input
	// while it keeps capturing (COR-1).
	if a.paused.Load() {
		a.mu.Lock()
		wasCtrl := a.controlled
		leaveDst := a.endpointFor(a.controllingPeer)
		rEdge := a.returnEdge
		a.controlled = false
		a.controllingSessionID = 0
		a.edgePushAccum = 0
		a.mu.Unlock()
		if wasCtrl {
			log.Println("[client] paused while controlled — handing control back to the host")
			a.platform().ReleaseAllInjected()
			a.platform().OnClientLeave()
			a.sendLeave(leaveDst, rEdge, 32768)
		}
	}
}

func parseEndpoints(raw string) []PeerEndpoint {
	var out []PeerEndpoint
	for _, part := range strings.Split(raw, ",") {
		part = strings.TrimSpace(part)
		if part == "" {
			continue
		}
		// Format: tag:host:port or host:port
		tag := TransportLAN
		name := "lan"
		addrStr := part
		if strings.HasPrefix(part, "usb4:") {
			tag = TransportUSB4
			name = "usb4"
			addrStr = strings.TrimPrefix(part, "usb4:")
		} else if strings.HasPrefix(part, "lan:") {
			tag = TransportLAN
			name = "lan"
			addrStr = strings.TrimPrefix(part, "lan:")
		} else if strings.HasPrefix(part, "ts:") {
			tag = TransportTailscale
			name = "tailscale"
			addrStr = strings.TrimPrefix(part, "ts:")
		}
		if !strings.Contains(addrStr, ":") {
			addrStr = addrStr + ":48890"
		}
		ua, err := net.ResolveUDPAddr("udp4", addrStr)
		if err != nil {
			log.Printf("skipping bad endpoint %q: %v", part, err)
			continue
		}
		out = append(out, PeerEndpoint{Addr: ua, Tag: tag, Name: name})
	}
	return out
}

func main() {
	listenAddr := flag.String("listen", ":48890", "UDP listen address")
	peersFlag := flag.String("peers", "", "Comma-separated host endpoints (tag:ip:port); defaults to WARPKM_PEERS or config.json")
	roleFlag := flag.String("role", "client", "Initial role: client or host")
	edgeFlag := flag.String("edge", "right", "Host crossing edge when role=host (left/right/top/bottom)")
	logFile := flag.String("log", "", "Optional log file path")
	cfgFlag := flag.String("config", "", "Optional config.json path (overrides WARPKM_CONFIG_PATH / ~/.config/warpkm/config.json)")
	mcpHttpFlag := flag.String("mcp-http", "", "Optional embedded MCP/REST/SSE HTTP listen address (e.g. 127.0.0.1:18433)")
	mcpStdioFlag := flag.Bool("mcp-stdio", false, "Run as stdio MCP JSON-RPC 2.0 server (zero dependencies)")
	mcpConfigFlag := flag.String("mcp-config", "", "Print MCP client JSON config snippet (http|stdio|claude|cursor|antigravity|codex|vscode) and exit")
	secretFileFlag := flag.String("pairing-secret-file", "", "File holding the 64-hex-digit PairingSecret (overrides WARPKM_PAIRING_SECRET and config.json)")
	allowRemoteRoleFlag := flag.Bool("allow-remote-role", false, "Let a peer switch this daemon between client and host with ROLE_SYNC (requires a PairingSecret)")
	flag.Parse()

	if *cfgFlag != "" {
		_ = os.Setenv("WARPKM_CONFIG_PATH", *cfgFlag)
	}

	if *mcpConfigFlag != "" {
		attachParentConsole()
		printMcpClientConfig(*mcpConfigFlag)
		return
	}

	if *mcpStdioFlag {
		setPairingKey(resolvePairingKey(*secretFileFlag, loadWarpPeerConfig(resolveConfigPath())))
		srv := newMCPServer(nil, resolveConfigPath())
		srv.serveStdio()
		return
	}

	if *logFile != "" {
		// 0600: the log names peer addresses (SEC-19). Chmod also tightens a file an
		// older build created 0644.
		if f, err := os.OpenFile(*logFile, os.O_CREATE|os.O_WRONLY|os.O_APPEND, 0600); err == nil {
			_ = f.Chmod(0600)
			log.SetOutput(f)
		}
	}

	cleanup := platformInit()
	defer cleanup()

	laddr, err := net.ResolveUDPAddr("udp4", *listenAddr)
	if err != nil {
		log.Fatalf("resolve listen: %v", err)
	}
	conn, err := listenUDPExclusive(laddr.String())
	if err != nil {
		log.Fatalf("listen udp %s: %v (is another WarpKM peer or WarpKMWin already using this port?)", *listenAddr, err)
	}
	defer conn.Close()
	_ = conn.SetReadBuffer(1 << 20)
	_ = conn.SetWriteBuffer(1 << 20)

	rawPeers := strings.TrimSpace(*peersFlag)
	if rawPeers == "" {
		rawPeers = strings.TrimSpace(os.Getenv("WARPKM_PEERS"))
	}
	cfgPath := resolveConfigPath()
	var eps []PeerEndpoint
	if rawPeers != "" {
		eps = parseEndpoints(rawPeers)
	} else {
		eps = loadEndpointsFromConfig(cfgPath)
	}

	boundPort := DefaultPort
	if ua, ok := conn.LocalAddr().(*net.UDPAddr); ok {
		boundPort = ua.Port
	}
	peerCfg := loadWarpPeerConfig(cfgPath)
	setPairingKey(resolvePairingKey(*secretFileFlag, peerCfg))

	agent := &Agent{
		conn:      conn,
		sessionID: randUint32(),
		endpoints: eps,
		boundPort: boundPort,
		cfgPath:   cfgPath,
		plat:      newPlatform(),
	}
	agent.cannotInject = !platformCanInject()
	if agent.cannotInject {
		log.Printf("[control] this build cannot inject input (Linux support is build-only): ENTERs are refused and host mode captures nothing")
	}
	agent.clipboardSync.Store(peerCfg.ClipboardSync)
	agent.locked.Store(peerCfg.LockToCurrent)
	agent.paused.Store(!peerCfg.Enabled) // a pause persisted in config.json holds across restarts
	if !peerCfg.Enabled {
		log.Printf("[control] paused (Enabled=false in config.json): ENTERs are refused and host mode does not cross")
	}
	if !peerCfg.ClipboardSync {
		log.Printf("[clipboard] ClipboardSync is off: the clipboard is neither sent nor accepted")
	}
	agent.setAllowedPeers(eps)
	agent.allowRemoteRole = *allowRemoteRoleFlag
	if agent.allowRemoteRole && len(currentPairingKey()) == 0 {
		log.Printf("[auth] -allow-remote-role has no effect without a PairingSecret: ROLE_SYNC is ignored")
	}
	agent.allowLocalPeers = allowLocalPeersFromEnv()
	agent.refreshLocalAddrs()
	if agent.allowLocalPeers {
		log.Printf("[auth] WARPKM_ALLOW_LOCAL_PEERS=1: WKM1 from this machine's own addresses is accepted (development only)")
	} else {
		for _, ep := range eps {
			if agent.isLocalSource(ep.Addr) {
				log.Printf("[auth] configured peer %v is this machine: its WKM1 datagrams are dropped (WARPKM_ALLOW_LOCAL_PEERS=1 allows it for development)", ep.Addr)
			}
		}
	}
	if len(eps) == 0 {
		log.Printf("[auth] no peers configured (-peers, WARPKM_PEERS or config.json): every WKM1 datagram will be dropped")
	}
	if len(currentPairingKey()) == 0 {
		log.Printf("[auth] no PairingSecret configured: WKM1 is accepted from the configured peer addresses without authentication")
	}
	if strings.EqualFold(*roleFlag, "host") {
		agent.role.Store(uint32(RoleHost))
		var e uint8 = EdgeRight
		switch strings.ToLower(*edgeFlag) {
		case "left":
			e = EdgeLeft
		case "top":
			e = EdgeTop
		case "bottom":
			e = EdgeBottom
		}
		agent.enableHostMode(e)
	} else {
		agent.role.Store(uint32(RoleClient))
	}

	b := agent.platform().ScreenBounds()
	log.Printf("WarpKM peer started (session=%08x listen=%s screen=%dx%d role=%s endpoints=%d)",
		agent.sessionID, *listenAddr, b.W, b.H, *roleFlag, len(agent.endpoints))

	stop := make(chan struct{})
	go agent.beaconLoop(stop)

	mcpBind := strings.TrimSpace(*mcpHttpFlag)
	if mcpBind == "" && strings.TrimSpace(os.Getenv("WARPKM_MCP_PORT")) != "" {
		mcpBind = "127.0.0.1:" + strings.TrimSpace(os.Getenv("WARPKM_MCP_PORT"))
	}
	var mcpSrv *MCPServer
	if mcpBind != "" {
		mcpSrv = newMCPServer(agent, cfgPath)
		go func() {
			if err := mcpSrv.serveHTTP(mcpBind); err != nil {
				log.Printf("[mcp] HTTP server stopped: %v", err)
			}
		}()
	}

	sigCh := make(chan os.Signal, 1)
	signal.Notify(sigCh, os.Interrupt, syscall.SIGTERM)
	go func() {
		<-sigCh
		close(stop)
		if mcpSrv != nil {
			mcpSrv.close()
		}
		agent.platform().StopHostCapture()
		agent.platform().ReleaseAllInjected()
		_ = conn.Close()
		os.Exit(0)
	}()

	buf := make([]byte, 2048)
	for {
		n, src, err := conn.ReadFromUDP(buf)
		if err != nil {
			select {
			case <-stop:
				return
			default:
				continue
			}
		}
		agent.handlePacket(buf[:n], src)
	}
}
