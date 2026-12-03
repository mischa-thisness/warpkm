//go:build !windows

package main

import "syscall"

// exclusiveAddrControl is a no-op on POSIX: without SO_REUSEPORT, a second bind of the same
// UDP port or listening TCP address already fails with EADDRINUSE.
func exclusiveAddrControl(network, address string, c syscall.RawConn) error {
	return nil
}
