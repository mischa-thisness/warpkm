package main

import (
	"crypto/hmac"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"os"
	"strconv"
	"strings"
	"sync"
	"time"
)

const (
	WkcDefaultPort = 48891
	WkcVersion     = uint8(1)
	WkcHeaderSize  = 64
	WkcAckSize     = 20

	WkcMsgPush = uint8(1)
	WkcMsgAck  = uint8(2)
	WkcMsgPing = uint8(3)
	WkcMsgPong = uint8(4)

	WkcMimeTextUtf8 = uint8(1)
	WkcMimeImagePng = uint8(2)

	WkcFlagAuthenticated = uint8(0x01)
	WkcFlagForceApply    = uint8(0x02)

	WkcAckApplied          = uint8(0)
	WkcAckDuplicate        = uint8(1)
	WkcAckRejectedAuth     = uint8(2)
	WkcAckRejectedDisabled = uint8(3)
	WkcAckError            = uint8(4)

	WkcMaxTextBytes  = 4 * 1024 * 1024
	WkcMaxImageBytes = 16 * 1024 * 1024
)

var wkcMagic = [4]byte{'W', 'K', 'C', '1'}

func wkcComputeHash(mimeType uint8, payload []byte) uint64 {
	const offsetBasis uint64 = 0xcbf29ce484222325
	const prime uint64 = 0x100000001b3
	h := offsetBasis
	h ^= uint64(mimeType)
	h *= prime
	for _, b := range payload {
		h ^= uint64(b)
		h *= prime
	}
	return h
}

func wkcComputeAuthTag(token string, headerFirst32 []byte, payload []byte) [32]byte {
	mac := hmac.New(sha256.New, []byte(token))
	mac.Write(headerFirst32)
	if len(payload) > 0 {
		mac.Write(payload)
	}
	var out [32]byte
	copy(out[:], mac.Sum(nil))
	return out
}

func wkcBuildPushHeader(msgType, mimeType, flags uint8, contentHash uint64, senderID uint32, timestampMs int64, payload []byte, token string) [WkcHeaderSize]byte {
	var hdr [WkcHeaderSize]byte
	copy(hdr[0:4], wkcMagic[:])
	hdr[4] = WkcVersion
	hdr[5] = msgType
	hdr[6] = mimeType
	if token != "" {
		flags |= WkcFlagAuthenticated
	} else {
		flags &^= WkcFlagAuthenticated
	}
	hdr[7] = flags
	binary.LittleEndian.PutUint64(hdr[8:16], contentHash)
	binary.LittleEndian.PutUint32(hdr[16:20], senderID)
	binary.LittleEndian.PutUint64(hdr[20:28], uint64(timestampMs))
	binary.LittleEndian.PutUint32(hdr[28:32], uint32(len(payload)))
	if token != "" {
		tag := wkcComputeAuthTag(token, hdr[0:32], payload)
		copy(hdr[32:64], tag[:])
	}
	return hdr
}

func wkcBuildAck(msgType, status uint8, contentHash uint64, payloadLen uint32) [WkcAckSize]byte {
	var ack [WkcAckSize]byte
	copy(ack[0:4], wkcMagic[:])
	ack[4] = WkcVersion
	ack[5] = msgType
	ack[6] = status
	ack[7] = 0
	binary.LittleEndian.PutUint64(ack[8:16], contentHash)
	binary.LittleEndian.PutUint32(ack[16:20], payloadLen)
	return ack
}

func wkcAckStatusName(s uint8) string {
	switch s {
	case WkcAckApplied:
		return "applied"
	case WkcAckDuplicate:
		return "duplicate"
	case WkcAckRejectedAuth:
		return "rejected_auth"
	case WkcAckRejectedDisabled:
		return "rejected_disabled"
	default:
		return "error"
	}
}

type ClipRoute struct {
	Transport string
	IP        string
	Port      int
}

type ClipPeerGroup struct {
	Name   string
	Routes []ClipRoute
}

func classifyClipTransport(ip string) string {
	if strings.HasPrefix(ip, "100.") {
		return "tailscale"
	}
	if strings.HasPrefix(ip, "10.99.99.") || strings.HasPrefix(ip, "169.254.") {
		return "usb4"
	}
	return "lan"
}

func parseClipPeerGroups(clipPeersFlag string, endpoints []PeerEndpoint, clipPort int) []ClipPeerGroup {
	if clipPort <= 0 || clipPort > 65535 {
		clipPort = WkcDefaultPort
	}
	var groups []ClipPeerGroup
	raw := strings.TrimSpace(clipPeersFlag)
	if raw != "" {
		for idx, entry := range strings.Split(raw, ",") {
			entry = strings.TrimSpace(entry)
			if entry == "" {
				continue
			}
			name := fmt.Sprintf("peer-%d", idx+1)
			hostsPart := entry
			if eq := strings.IndexByte(entry, '='); eq > 0 {
				name = strings.TrimSpace(entry[:eq])
				hostsPart = strings.TrimSpace(entry[eq+1:])
			}
			var routes []ClipRoute
			seen := make(map[string]bool)
			for _, h := range strings.Split(hostsPart, "|") {
				h = strings.TrimSpace(h)
				if h == "" {
					continue
				}
				ip := h
				p := clipPort
				if host, portStr, err := net.SplitHostPort(h); err == nil {
					ip = host
					if pn, err2 := strconv.Atoi(portStr); err2 == nil && pn > 0 && pn <= 65535 {
						p = pn
					}
				}
				if ip != "" && !seen[ip] {
					seen[ip] = true
					routes = append(routes, ClipRoute{
						Transport: classifyClipTransport(ip),
						IP:        ip,
						Port:      p,
					})
				}
			}
			if len(routes) > 0 {
				groups = append(groups, ClipPeerGroup{Name: name, Routes: routes})
			}
		}
		return groups
	}

	// Derive peer groups automatically from UDP PeerEndpoints:
	// Pair consecutive usb4/lan + tailscale entries that belong to the same logical host.
	seenIP := make(map[string]bool)
	var cur *ClipPeerGroup
	groupIdx := 0
	for _, ep := range endpoints {
		if ep.Addr == nil || ep.Addr.IP == nil {
			continue
		}
		ip := ep.Addr.IP.String()
		if ip == "" || seenIP[ip] {
			continue
		}
		seenIP[ip] = true
		tr := classifyClipTransport(ip)
		route := ClipRoute{Transport: tr, IP: ip, Port: clipPort}

		// Start a new peer group whenever we encounter a new LAN/USB4 route and the current
		// group already has a route of that same transport (or already has a Tailscale fallback).
		needNew := cur == nil
		if cur != nil {
			hasSameOrTs := false
			for _, r := range cur.Routes {
				if r.Transport == tr || (tr != "tailscale" && r.Transport == "tailscale") {
					hasSameOrTs = true
					break
				}
			}
			if hasSameOrTs {
				needNew = true
			}
		}
		if needNew {
			groupIdx++
			groups = append(groups, ClipPeerGroup{
				Name:   fmt.Sprintf("peer-%d", groupIdx),
				Routes: []ClipRoute{route},
			})
			cur = &groups[len(groups)-1]
		} else {
			cur.Routes = append(cur.Routes, route)
		}
	}
	return groups
}

type ClipSyncManager struct {
	listenAddr string
	clipPort   int
	token      string
	senderID   uint32
	groups     []ClipPeerGroup
	allowedIPs map[string]bool

	applyTextFn func(text string)

	mu                   sync.Mutex
	listener             net.Listener
	closed               bool
	lastLocalHash        uint64
	lastLocalText        string
	lastAppliedHash      uint64
	lastAppliedAt        time.Time
	lastAckedHashByPeer  map[string]uint64
	lastGoodIPByPeer     map[string]string
	lastWkc1ActivityTime time.Time
}

func newClipSyncManager(listenAddr string, clipPort int, token string, senderID uint32, groups []ClipPeerGroup, applyTextFn func(string)) *ClipSyncManager {
	allowed := map[string]bool{"127.0.0.1": true}
	for _, g := range groups {
		for _, r := range g.Routes {
			if r.IP != "" {
				allowed[r.IP] = true
			}
		}
	}
	return &ClipSyncManager{
		listenAddr:          listenAddr,
		clipPort:            clipPort,
		token:               strings.TrimSpace(token),
		senderID:            senderID,
		groups:              groups,
		allowedIPs:          allowed,
		applyTextFn:         applyTextFn,
		lastAckedHashByPeer: make(map[string]uint64),
		lastGoodIPByPeer:    make(map[string]string),
	}
}

func (m *ClipSyncManager) Start() error {
	if strings.TrimSpace(m.listenAddr) == "" {
		return nil
	}
	ln, err := net.Listen("tcp4", m.listenAddr)
	if err != nil {
		return err
	}
	m.mu.Lock()
	m.listener = ln
	m.mu.Unlock()
	log.Printf("[clip] WKC1 TCP server listening on %s (peers=%d auth=%v)", ln.Addr().String(), len(m.groups), m.token != "")

	go func() {
		for {
			conn, err := ln.Accept()
			if err != nil {
				m.mu.Lock()
				closed := m.closed
				m.mu.Unlock()
				if closed || errors.Is(err, net.ErrClosed) {
					return
				}
				time.Sleep(50 * time.Millisecond)
				continue
			}
			go m.handleConn(conn)
		}
	}()
	return nil
}

func (m *ClipSyncManager) Close() {
	m.mu.Lock()
	m.closed = true
	ln := m.listener
	m.listener = nil
	m.mu.Unlock()
	if ln != nil {
		_ = ln.Close()
	}
}

func (m *ClipSyncManager) HasRecentWkc1Activity() bool {
	m.mu.Lock()
	t := m.lastWkc1ActivityTime
	m.mu.Unlock()
	return !t.IsZero() && time.Since(t) < 3*time.Minute
}

func (m *ClipSyncManager) MatchesCurrentOrPrefix(candidate string) bool {
	if candidate == "" {
		return true
	}
	m.mu.Lock()
	cur := m.lastLocalText
	m.mu.Unlock()
	if cur == "" {
		return false
	}
	return cur == candidate || (len(cur) > len(candidate) && strings.HasPrefix(cur, candidate))
}

func (m *ClipSyncManager) peerNameForIP(ip string) string {
	for _, g := range m.groups {
		for _, r := range g.Routes {
			if r.IP == ip {
				return g.Name
			}
		}
	}
	return ""
}

func (m *ClipSyncManager) handleConn(conn net.Conn) {
	defer conn.Close()
	_ = conn.SetDeadline(time.Now().Add(10 * time.Second))
	if tc, ok := conn.(*net.TCPConn); ok {
		_ = tc.SetNoDelay(true)
	}

	remoteIP := ""
	if ra, ok := conn.RemoteAddr().(*net.TCPAddr); ok && ra.IP != nil {
		remoteIP = ra.IP.String()
	}
	if len(m.allowedIPs) > 1 && !m.allowedIPs[remoteIP] {
		log.Printf("[clip] RX rejected non-allowlisted IP %s", remoteIP)
		return
	}

	var hdr [WkcHeaderSize]byte
	if _, err := io.ReadFull(conn, hdr[:]); err != nil {
		return
	}
	if hdr[0] != wkcMagic[0] || hdr[1] != wkcMagic[1] || hdr[2] != wkcMagic[2] || hdr[3] != wkcMagic[3] || hdr[4] != WkcVersion {
		return
	}

	msgType := hdr[5]
	mimeType := hdr[6]
	flags := hdr[7]
	contentHash := binary.LittleEndian.Uint64(hdr[8:16])
	senderID := binary.LittleEndian.Uint32(hdr[16:20])
	tsMs := int64(binary.LittleEndian.Uint64(hdr[20:28]))
	payloadLen := binary.LittleEndian.Uint32(hdr[28:32])

	maxLen := uint32(WkcMaxTextBytes)
	if mimeType == WkcMimeImagePng {
		maxLen = WkcMaxImageBytes
	}
	if payloadLen > maxLen {
		ack := wkcBuildAck(WkcMsgAck, WkcAckError, contentHash, payloadLen)
		_, _ = conn.Write(ack[:])
		return
	}

	var payload []byte
	if payloadLen > 0 {
		payload = make([]byte, payloadLen)
		if _, err := io.ReadFull(conn, payload); err != nil {
			return
		}
	}

	if m.token != "" {
		hasAuth := (flags & WkcFlagAuthenticated) != 0
		expected := wkcComputeAuthTag(m.token, hdr[0:32], payload)
		if !hasAuth || subtle.ConstantTimeCompare(expected[:], hdr[32:64]) != 1 {
			log.Printf("[clip] RX auth failed from %s", remoteIP)
			respT := WkcMsgAck
			if msgType == WkcMsgPing {
				respT = WkcMsgPong
			}
			ack := wkcBuildAck(respT, WkcAckRejectedAuth, contentHash, payloadLen)
			_, _ = conn.Write(ack[:])
			return
		}
		// P2 Replay Defense: enforce +/- 60s timestampMs freshness window (covered by HMAC)
		nowMs := time.Now().UnixMilli()
		diffMs := nowMs - tsMs
		if diffMs < 0 {
			diffMs = -diffMs
		}
		if tsMs > 0 && diffMs > 60000 {
			log.Printf("[clip] RX replay/skew rejected from %s (skew=%dms)", remoteIP, nowMs-tsMs)
			respT := WkcMsgAck
			if msgType == WkcMsgPing {
				respT = WkcMsgPong
			}
			ack := wkcBuildAck(respT, WkcAckRejectedAuth, contentHash, payloadLen)
			_, _ = conn.Write(ack[:])
			return
		}
	}

	m.mu.Lock()
	m.lastWkc1ActivityTime = time.Now()
	m.mu.Unlock()

	if msgType == WkcMsgPing {
		pong := wkcBuildAck(WkcMsgPong, WkcAckApplied, contentHash, 0)
		_, _ = conn.Write(pong[:])
		return
	}
	if msgType != WkcMsgPush {
		return
	}

	if senderID == m.senderID || len(payload) == 0 {
		ack := wkcBuildAck(WkcMsgAck, WkcAckDuplicate, contentHash, payloadLen)
		_, _ = conn.Write(ack[:])
		return
	}

	computed := wkcComputeHash(mimeType, payload)
	if contentHash != 0 && computed != contentHash {
		ack := wkcBuildAck(WkcMsgAck, WkcAckError, computed, payloadLen)
		_, _ = conn.Write(ack[:])
		return
	}
	contentHash = computed

	// Android / headless Go peer currently applies UTF-8 text natively
	if mimeType != WkcMimeTextUtf8 {
		ack := wkcBuildAck(WkcMsgAck, WkcAckDuplicate, contentHash, payloadLen)
		_, _ = conn.Write(ack[:])
		return
	}

	txt := string(payload)
	force := (flags & WkcFlagForceApply) != 0
	peerName := m.peerNameForIP(remoteIP)

	m.mu.Lock()
	isDup := !force && m.lastLocalHash == contentHash
	if peerName != "" {
		m.lastAckedHashByPeer[peerName] = contentHash
	}
	if !isDup {
		m.lastAppliedHash = contentHash
		m.lastAppliedAt = time.Now()
		m.lastLocalHash = contentHash
		m.lastLocalText = txt
	}
	m.mu.Unlock()

	if isDup {
		ack := wkcBuildAck(WkcMsgAck, WkcAckDuplicate, contentHash, payloadLen)
		_, _ = conn.Write(ack[:])
		return
	}

	if m.applyTextFn != nil {
		m.applyTextFn(txt)
	}
	log.Printf("[clip] RX text/utf8 %dB from %s (%s) -> applied", len(payload), remoteIP, peerName)
	ack := wkcBuildAck(WkcMsgAck, WkcAckApplied, contentHash, payloadLen)
	_, _ = conn.Write(ack[:])
}

// OnLocalClipboardText is invoked by the platform clipboard watcher (e.g. Android IOnPrimaryClipChangedListener)
// whenever the user copies text locally on this device.
func (m *ClipSyncManager) OnLocalClipboardText(text string) {
	if text == "" || len(text) > WkcMaxTextBytes {
		return
	}
	payload := []byte(text)
	hash := wkcComputeHash(WkcMimeTextUtf8, payload)

	m.mu.Lock()
	if hash == m.lastAppliedHash && time.Since(m.lastAppliedAt) < 4*time.Second {
		m.lastLocalHash = hash
		m.lastLocalText = text
		m.mu.Unlock()
		return
	}
	if hash == m.lastLocalHash {
		m.mu.Unlock()
		return
	}
	m.lastLocalHash = hash
	m.lastLocalText = text
	groups := append([]ClipPeerGroup(nil), m.groups...)
	m.mu.Unlock()

	for _, g := range groups {
		grp := g
		go func() {
			ok, status := m.pushToGroup(grp, WkcMimeTextUtf8, payload, hash, false)
			if !ok && status != "rejected_auth" && status != "rejected_disabled" {
				time.Sleep(650 * time.Millisecond)
				m.mu.Lock()
				stillSame := m.lastLocalHash == hash
				alreadyAcked := m.lastAckedHashByPeer[grp.Name] == hash
				m.mu.Unlock()
				if stillSame && !alreadyAcked {
					_, _ = m.pushToGroup(grp, WkcMimeTextUtf8, payload, hash, false)
				}
			}
		}()
	}
}

func (m *ClipSyncManager) pushToGroup(grp ClipPeerGroup, mimeType uint8, payload []byte, contentHash uint64, force bool) (bool, string) {
	if len(grp.Routes) == 0 {
		return false, "no_routes"
	}
	var flags uint8
	if force {
		flags |= WkcFlagForceApply
	}
	hdr := wkcBuildPushHeader(WkcMsgPush, mimeType, flags, contentHash, m.senderID, time.Now().UnixMilli(), payload, m.token)

	m.mu.Lock()
	stickyIP := m.lastGoodIPByPeer[grp.Name]
	m.mu.Unlock()
	ordered := grp.Routes
	if stickyIP != "" {
		for idx, rt := range grp.Routes {
			if rt.IP == stickyIP && idx > 0 {
				ordered = make([]ClipRoute, 0, len(grp.Routes))
				ordered = append(ordered, rt)
				ordered = append(ordered, grp.Routes[:idx]...)
				ordered = append(ordered, grp.Routes[idx+1:]...)
				break
			}
		}
	}

	lastStatus := "unreachable"
	for _, rt := range ordered {
		dialTimeout := 550 * time.Millisecond
		if rt.Transport == "tailscale" {
			dialTimeout = 1300 * time.Millisecond
		}
		addr := net.JoinHostPort(rt.IP, strconv.Itoa(rt.Port))
		t0 := time.Now()
		conn, err := net.DialTimeout("tcp4", addr, dialTimeout)
		if err != nil {
			lastStatus = err.Error()
			continue
		}
		if tc, ok := conn.(*net.TCPConn); ok {
			_ = tc.SetNoDelay(true)
		}
		_ = conn.SetDeadline(time.Now().Add(4 * time.Second))

		if _, err := conn.Write(hdr[:]); err != nil {
			_ = conn.Close()
			lastStatus = err.Error()
			continue
		}
		if len(payload) > 0 {
			if _, err := conn.Write(payload); err != nil {
				_ = conn.Close()
				lastStatus = err.Error()
				continue
			}
		}

		var ack [WkcAckSize]byte
		if _, err := io.ReadFull(conn, ack[:]); err != nil {
			_ = conn.Close()
			lastStatus = err.Error()
			continue
		}
		_ = conn.Close()

		if ack[0] != wkcMagic[0] || ack[1] != wkcMagic[1] || ack[2] != wkcMagic[2] || ack[3] != wkcMagic[3] || ack[5] != WkcMsgAck {
			lastStatus = "invalid_ack"
			continue
		}
		status := ack[6]
		statusName := wkcAckStatusName(status)
		m.mu.Lock()
		m.lastWkc1ActivityTime = time.Now()
		if status == WkcAckApplied || status == WkcAckDuplicate {
			m.lastAckedHashByPeer[grp.Name] = contentHash
			m.lastGoodIPByPeer[grp.Name] = rt.IP
		}
		m.mu.Unlock()

		if status == WkcAckApplied || status == WkcAckDuplicate {
			log.Printf("[clip] TX text/utf8 %dB -> %s (%s:%s) ACK=%s (%.1fms)",
				len(payload), grp.Name, rt.Transport, rt.IP, statusName, float64(time.Since(t0).Microseconds())/1000.0)
			return true, statusName
		}
		lastStatus = statusName
		if status == WkcAckRejectedAuth || status == WkcAckRejectedDisabled {
			log.Printf("[clip] TX -> %s (%s) rejected: %s", grp.Name, rt.IP, statusName)
			return false, statusName
		}
	}
	return false, lastStatus
}

func loadClipConfigValues(cfgPath string) (int, string) {
	port := WkcDefaultPort
	token := strings.TrimSpace(os.Getenv("WARPKM_CLIP_TOKEN"))
	if data, err := os.ReadFile(cfgPath); err == nil {
		var raw map[string]any
		if json.Unmarshal(data, &raw) == nil {
			if v, ok := raw["ClipboardPort"].(float64); ok && v > 0 && v <= 65535 {
				port = int(v)
			}
			if token == "" {
				if s, ok := raw["ClipboardToken"].(string); ok {
					token = strings.TrimSpace(s)
				}
			}
		}
	}
	return port, token
}
