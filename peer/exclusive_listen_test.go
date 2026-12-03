package main

import (
	"net"
	"testing"
)

func TestListenUDPExclusiveRefusesASecondBind(t *testing.T) {
	first, err := listenUDPExclusive("127.0.0.1:0")
	if err != nil {
		t.Fatalf("first bind: %v", err)
	}
	defer first.Close()
	addr := first.LocalAddr().String()
	if second, err := listenUDPExclusive(addr); err == nil {
		second.Close()
		t.Fatalf("second exclusive bind of %s succeeded", addr)
	}
	if plain, err := net.ListenPacket("udp4", addr); err == nil {
		plain.Close()
		t.Fatalf("plain bind of %s succeeded alongside the exclusive socket", addr)
	}
}

func TestListenTCPExclusiveRefusesASecondBind(t *testing.T) {
	first, err := listenTCPExclusive("127.0.0.1:0")
	if err != nil {
		t.Fatalf("first listen: %v", err)
	}
	defer first.Close()
	addr := first.Addr().String()
	if second, err := listenTCPExclusive(addr); err == nil {
		second.Close()
		t.Fatalf("second exclusive listen on %s succeeded", addr)
	}
}
