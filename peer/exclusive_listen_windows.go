//go:build windows

package main

import "syscall"

// soExclusiveAddrUse is SO_EXCLUSIVEADDRUSE, defined in winsock2.h as ((int)(~SO_REUSEADDR)).
const soExclusiveAddrUse = ^syscall.SO_REUSEADDR

// exclusiveAddrControl sets SO_EXCLUSIVEADDRUSE before bind, so no other socket (even one that
// asks for SO_REUSEADDR) can bind the same address and port while this one is open.
func exclusiveAddrControl(network, address string, c syscall.RawConn) error {
	var serr error
	if err := c.Control(func(fd uintptr) {
		serr = syscall.SetsockoptInt(syscall.Handle(fd), syscall.SOL_SOCKET, soExclusiveAddrUse, 1)
	}); err != nil {
		return err
	}
	return serr
}
