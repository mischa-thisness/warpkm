package main

import (
	"context"
	"net"
)

// Listeners that own their port. A second WarpKM process (another warpkm-peer, WarpKMWin, or
// anything else run by the same user) must get a bind error instead of quietly sharing UDP 48890
// or the MCP port and receiving an arbitrary share of the traffic. Go never sets SO_REUSEPORT and
// sets SO_REUSEADDR only on POSIX TCP listeners, where it does not allow a co-bind; on Windows the
// port is additionally held with SO_EXCLUSIVEADDRUSE (exclusiveAddrControl).

// listenUDPExclusive binds a UDPv4 socket on addr that no other socket can share.
func listenUDPExclusive(addr string) (*net.UDPConn, error) {
	lc := net.ListenConfig{Control: exclusiveAddrControl}
	pc, err := lc.ListenPacket(context.Background(), "udp4", addr)
	if err != nil {
		return nil, err
	}
	return pc.(*net.UDPConn), nil
}

// listenTCPExclusive opens a TCP listener on addr that no other socket can share.
func listenTCPExclusive(addr string) (net.Listener, error) {
	lc := net.ListenConfig{Control: exclusiveAddrControl}
	return lc.Listen(context.Background(), "tcp", addr)
}
