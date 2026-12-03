package main

import (
	"encoding/binary"
	"errors"
	"fmt"
	"log"
	"net"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// Control sessions of warp_switch_target and warp_send_input (COR-16, PERF-17).
//
// A receiver injects key and button presses only from the session that sent the accepted ENTER,
// and a packet with another session from the controlling host's address ends that host's session.
// So every packet these tools send to one target carries one session ID and a rising sequence
// number, goes out of one socket, and the ENTER counts only once the target acknowledged it:
//
//   - With a running agent (warpkm-peer -mcp-http) the packets use the agent's socket and session.
//     The agent's HELLO beacons keep the session alive; the target must be one of its peers.
//   - Without one (-mcp-stdio) the server opens its own control session: a socket bound
//     exclusively to the WKM1 port, so peers' answers (sent to that port) reach it and a bind error
//     proves that a WarpKM engine on this machine owns the port, whose live session an ENTER from
//     here would take over. A HELLO each second keeps the session alive until it is released.

const (
	controlHelloWait = 300 * time.Millisecond
	controlAckWait   = 500 * time.Millisecond
	controlKeepalive = 1 * time.Second

	// Screen size advertised in the standalone control session's HELLO: it captures no display.
	controlHelloScreenW = 1920
	controlHelloScreenH = 1080
)

// wireSend sends one packet of the current control session; build fills in the payload and the
// message type of the header it is given (sequence, timestamp and session are set).
type wireSend func(build func(h Header) []byte) error

var errControlPortBusy = errors.New("control port busy")

// standaloneControl is the control session of a server without an agent.
type standaloneControl struct {
	conn   *net.UDPConn
	target *net.UDPAddr
	name   string
	sid    uint32
	seq    *atomic.Uint32
	sendMu sync.Mutex // sequence numbers go on the wire in order

	helloCh chan uint8
	ackCh   chan uint32
	rejCh   chan struct{}
	ended   atomic.Bool
	done    chan struct{}
	once    sync.Once
}

func (c *standaloneControl) send(build func(h Header) []byte) error {
	c.sendMu.Lock()
	defer c.sendMu.Unlock()
	h := Header{Seq: c.seq.Add(1), TimestampNs: uint64(time.Now().UnixNano()), SessionID: c.sid}
	_, err := c.conn.WriteToUDP(sealPacket(build(h), currentPairingKey(), time.Now().UnixMilli()), c.target)
	return err
}

func (c *standaloneControl) sendHello() {
	_ = c.send(func(h Header) []byte {
		h.MsgType = MsgHello
		var buf [32]byte
		n := encodeHello(buf[:], h, RoleHost, TransportLAN, controlHelloScreenW, controlHelloScreenH, platformOSCode(), helloFlags(false))
		return buf[:n]
	})
}

// close ends the session; with release the target is first told to release everything it holds.
func (c *standaloneControl) close(release bool) {
	c.once.Do(func() {
		if release && !c.ended.Load() {
			_ = c.send(func(h Header) []byte {
				h.MsgType = MsgReleaseAll
				var buf [HeaderSize]byte
				encodeHeader(buf[:], h)
				return buf[:]
			})
		}
		c.ended.Store(true)
		close(c.done)
		_ = c.conn.Close()
	})
}

func (c *standaloneControl) keepaliveLoop() {
	t := time.NewTicker(controlKeepalive)
	defer t.Stop()
	for {
		select {
		case <-c.done:
			return
		case <-t.C:
			c.sendHello()
		}
	}
}

// readLoop handles the target's answers: HELLO_ACK flags, ENTER_ACK, a refusing LEAVE, and a LEAVE
// that hands control back (the user crossed back), which ends the session.
func (c *standaloneControl) readLoop(onLeave func(*standaloneControl)) {
	buf := make([]byte, 2048)
	for {
		select {
		case <-c.done:
			return
		default:
		}
		_ = c.conn.SetReadDeadline(time.Now().Add(250 * time.Millisecond))
		n, src, err := c.conn.ReadFromUDP(buf)
		if err != nil {
			select {
			case <-c.done:
				return
			default:
			}
			var ne net.Error
			if !errors.As(err, &ne) || !ne.Timeout() {
				time.Sleep(10 * time.Millisecond) // e.g. an ICMP port-unreachable report; keep reading
			}
			continue
		}
		if src == nil || !src.IP.Equal(c.target.IP) {
			continue
		}
		data, err := openPacket(buf[:n], currentPairingKey(), time.Now().UnixMilli())
		if err != nil {
			continue
		}
		h, err := decodeHeader(data)
		if err != nil {
			continue
		}
		switch h.MsgType {
		case MsgHelloAck:
			if len(data) >= 28 {
				select {
				case c.helloCh <- data[27]:
				default:
				}
			}
		case MsgEnterAck:
			if len(data) >= 24 {
				select {
				case c.ackCh <- binary.LittleEndian.Uint32(data[20:24]):
				default:
				}
			}
		case MsgLeave:
			if len(data) < 24 {
				continue
			}
			if data[21]&LeaveFlagRejected != 0 {
				select {
				case c.rejCh <- struct{}{}:
				default:
				}
				continue
			}
			if !c.ended.Swap(true) {
				onLeave(c)
			}
		}
	}
}

// openStandaloneControl binds the control socket and starts its reader and keepalive.
func (s *MCPServer) openStandaloneControl(ip string, port int, name string) (*standaloneControl, error) {
	dst, err := net.ResolveUDPAddr("udp4", net.JoinHostPort(strings.TrimSpace(ip), strconv.Itoa(port)))
	if err != nil {
		return nil, err
	}
	conn, err := listenUDPExclusive(fmt.Sprintf(":%d", s.standalonePort))
	if err != nil {
		return nil, fmt.Errorf("%w: %v", errControlPortBusy, err)
	}
	c := &standaloneControl{
		conn:    conn,
		target:  dst,
		name:    name,
		sid:     s.wireSession,
		seq:     &s.wireSeq,
		helloCh: make(chan uint8, 1),
		ackCh:   make(chan uint32, 8),
		rejCh:   make(chan struct{}, 1),
		done:    make(chan struct{}),
	}
	go c.readLoop(s.controlLeft)
	go c.keepaliveLoop()
	return c, nil
}

// controlLeft runs when the target of the standalone session handed control back with a LEAVE.
func (s *MCPServer) controlLeft(c *standaloneControl) {
	s.mu.Lock()
	current := s.ctl == c
	if current {
		s.ctl = nil
		s.activeNode = "local"
	}
	s.mu.Unlock()
	c.close(false)
	if current {
		log.Printf("[mcp] %s handed control back (LEAVE): control session ended", c.name)
		s.broadcastStatus()
	}
}

// releaseControl ends the current control session, if any, and tells its target to release
// everything it holds.
func (s *MCPServer) releaseControl() {
	s.mu.Lock()
	c := s.ctl
	s.ctl = nil
	s.activeNode = "local"
	s.mu.Unlock()
	if c != nil {
		c.close(true)
	}
	if s.agent != nil {
		if dst := s.agent.mcpTarget.Swap(nil); dst != nil {
			s.agent.sendReleaseAll(dst)
		}
	}
}

// switchToTarget starts a control session with the peer at ip:port and returns the tool result.
func (s *MCPServer) switchToTarget(ip string, port int, peerName string) (bool, map[string]any) {
	s.releaseControl()
	if s.agent != nil {
		return s.agentSwitch(ip, peerName)
	}
	c, err := s.openStandaloneControl(ip, port, peerName)
	if err != nil {
		if errors.Is(err, errControlPortBusy) {
			return false, map[string]any{"ok": false, "error": "local_engine_running", "target": peerName, "hint": fmt.Sprintf("UDP %d is in use on this machine, most likely by a running WarpKM app or warpkm-peer; an ENTER from this standalone server would take over its control session. Switch through that app (or its agent API) instead.", s.standalonePort)}
		}
		return false, map[string]any{"ok": false, "error": "udp_error", "target": peerName, "detail": err.Error()}
	}
	c.sendHello()
	var flags uint8
	heard := false
	select {
	case flags = <-c.helloCh:
		heard = true
	case <-time.After(controlHelloWait):
	}
	if heard && flags&HelloFlagAdvertised != 0 && !peerAcceptsControl(flags) {
		c.close(false)
		return false, map[string]any{"ok": false, "error": "target_not_accepting_control", "target": peerName, "hint": "The target is paused or is itself capturing input in host mode."}
	}
	c.sendMu.Lock()
	enterSeq := s.wireSeq.Add(1)
	var enter [24]byte
	n := encodeEdgeEvent(enter[:], Header{MsgType: MsgEnter, Seq: enterSeq, TimestampNs: uint64(time.Now().UnixNano()), SessionID: c.sid}, EdgeRight, 32768)
	for i := 0; i < 3; i++ { // three copies like the engines; the target deduplicates by (session, seq)
		_, _ = c.conn.WriteToUDP(sealPacket(enter[:n], currentPairingKey(), time.Now().UnixMilli()), c.target)
		if i < 2 {
			time.Sleep(time.Millisecond)
		}
	}
	c.sendMu.Unlock()
	timeout := time.After(controlAckWait)
	for {
		select {
		case seq := <-c.ackCh:
			if seq != enterSeq {
				continue
			}
			s.mu.Lock()
			s.ctl = c
			s.activeNode = peerName
			s.mu.Unlock()
			s.broadcastStatus()
			return true, map[string]any{"ok": true, "active_target": peerName, "ip": ip, "port": port, "acknowledged": true, "mode": "standalone_session"}
		case <-c.rejCh:
			c.close(false)
			return false, map[string]any{"ok": false, "error": "target_refused_control", "target": peerName, "hint": "The target is paused or is itself capturing input in host mode."}
		case <-timeout:
			// It may have taken the ENTER and lost the ack: release rather than leave it waiting.
			c.close(true)
			return false, map[string]any{"ok": false, "error": "enter_not_acknowledged", "target": peerName, "hint": "No ENTER_ACK within 500 ms: the target is unreachable, does not list this machine as a peer, or uses another PairingSecret."}
		}
	}
}

// agentSwitch sends the ENTER from the running agent's socket and session.
func (s *MCPServer) agentSwitch(ip, peerName string) (bool, map[string]any) {
	a := s.agent
	dst := a.configuredEndpoint(net.ParseIP(strings.TrimSpace(ip)))
	if dst == nil {
		return false, map[string]any{"ok": false, "error": "target_not_a_daemon_peer", "target": peerName, "hint": "This warpkm-peer exchanges WKM1 only with its configured peers (-peers, WARPKM_PEERS or config.json)."}
	}
	a.mu.Lock()
	busy := a.controlled || a.hostCapturing
	a.mu.Unlock()
	if busy {
		return false, map[string]any{"ok": false, "error": "agent_busy", "target": peerName, "hint": "This peer is being controlled or is capturing input in host mode."}
	}
	a.mcpRejected.Store(false)
	a.mcpTarget.Store(dst)
	enterSeq := a.nextSeq()
	var buf [24]byte
	n := encodeEdgeEvent(buf[:], Header{MsgType: MsgEnter, Seq: enterSeq, TimestampNs: uint64(time.Now().UnixNano()), SessionID: a.sessionID}, EdgeRight, 32768)
	a.sendThrice(dst, buf[:n])
	deadline := time.Now().Add(controlAckWait)
	for time.Now().Before(deadline) {
		if a.mcpEnterAck.Load() == enterSeq {
			s.mu.Lock()
			s.activeNode = peerName
			s.mu.Unlock()
			s.broadcastStatus()
			return true, map[string]any{"ok": true, "active_target": peerName, "ip": dst.IP.String(), "port": dst.Port, "acknowledged": true, "mode": "agent_session"}
		}
		if a.mcpRejected.Load() {
			a.mcpTarget.CompareAndSwap(dst, nil)
			return false, map[string]any{"ok": false, "error": "target_refused_control", "target": peerName, "hint": "The target is paused or is itself capturing input in host mode."}
		}
		time.Sleep(10 * time.Millisecond)
	}
	if a.mcpTarget.CompareAndSwap(dst, nil) {
		a.sendReleaseAll(dst)
	}
	return false, map[string]any{"ok": false, "error": "enter_not_acknowledged", "target": peerName, "hint": "No ENTER_ACK within 500 ms: the target is unreachable, paused, or uses another PairingSecret."}
}

// controlSender returns the sender of the control session with the peer at ip:port, or a tool
// error when there is none: a receiver drops input from any other session.
func (s *MCPServer) controlSender(ip string, port int, peerName string) (wireSend, map[string]any) {
	noSession := map[string]any{"ok": false, "error": "no_control_session", "target": peerName, "hint": "Call warp_switch_target for this target first: peers accept input only within the control session its acknowledged ENTER started."}
	want := net.ParseIP(strings.TrimSpace(ip))
	if s.agent != nil {
		a := s.agent
		dst := a.mcpTarget.Load()
		if dst == nil || want == nil || !dst.IP.Equal(want) {
			return nil, noSession
		}
		return func(build func(h Header) []byte) error {
			a.sendTo(dst, build(Header{Seq: a.nextSeq(), TimestampNs: uint64(time.Now().UnixNano()), SessionID: a.sessionID}))
			return nil
		}, nil
	}
	s.mu.Lock()
	c := s.ctl
	s.mu.Unlock()
	if c == nil || c.ended.Load() || want == nil || !c.target.IP.Equal(want) || c.target.Port != port {
		return nil, noSession
	}
	return c.send, nil
}

// currentTarget is the name of the peer this server controls, or "local".
func (s *MCPServer) currentTarget() string {
	s.mu.Lock()
	node := s.activeNode
	c := s.ctl
	s.mu.Unlock()
	if node == "local" {
		return node
	}
	if s.agent != nil {
		if s.agent.mcpTarget.Load() == nil {
			return "local"
		}
		return node
	}
	if c == nil || c.ended.Load() {
		return "local"
	}
	return node
}
