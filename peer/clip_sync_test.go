package main

import (
	"fmt"
	"net"
	"sync"
	"testing"
	"time"
)

func TestWkcComputeHashAndAuth(t *testing.T) {
	payload := []byte("hello warpkm clipboard")
	h1 := wkcComputeHash(WkcMimeTextUtf8, payload)
	h2 := wkcComputeHash(WkcMimeTextUtf8, payload)
	hImg := wkcComputeHash(WkcMimeImagePng, payload)
	if h1 == 0 || h1 != h2 {
		t.Fatalf("hash not deterministic: %x vs %x", h1, h2)
	}
	if h1 == hImg {
		t.Fatalf("mimeType must affect hash")
	}

	token := "test-shared-secret-token"
	hdr := wkcBuildPushHeader(WkcMsgPush, WkcMimeTextUtf8, 0, h1, 42, 1700000000000, payload, token)
	if hdr[7]&WkcFlagAuthenticated == 0 {
		t.Fatalf("expected FlagAuthenticated set")
	}
	expected := wkcComputeAuthTag(token, hdr[0:32], payload)
	for i := 0; i < 32; i++ {
		if hdr[32+i] != expected[i] {
			t.Fatalf("auth tag mismatch at byte %d", i)
		}
	}
}

func TestClipSyncLoopbackRoundTrip(t *testing.T) {
	const token = "mesh-clip-secret-99"
	var mu sync.Mutex
	var received []string

	// Start server on ephemeral loopback port
	srv := newClipSyncManager("127.0.0.1:0", 0, token, 1001, nil, func(text string) {
		mu.Lock()
		received = append(received, text)
		mu.Unlock()
	})
	if err := srv.Start(); err != nil {
		t.Fatalf("server start failed: %v", err)
	}
	defer srv.Close()

	srvAddr := srv.listener.Addr().(*net.TCPAddr)
	groups := []ClipPeerGroup{{
		Name: "loopback-peer",
		Routes: []ClipRoute{{
			Transport: "lan",
			IP:        "127.0.0.1",
			Port:      srvAddr.Port,
		}},
	}}

	cli := newClipSyncManager("", srvAddr.Port, token, 2002, groups, nil)

	// Push 8 KB UTF-8 text (well beyond old 1350-byte UDP limit!)
	longText := "WarpKM-Unicode-Test-🚀-"
	for len(longText) < 8192 {
		longText += "0123456789abcdef"
	}
	payload := []byte(longText)
	hash := wkcComputeHash(WkcMimeTextUtf8, payload)

	ok, status := cli.pushToGroup(groups[0], WkcMimeTextUtf8, payload, hash, false)
	if !ok || status != "applied" {
		t.Fatalf("expected ok=true status=applied, got ok=%v status=%s", ok, status)
	}

	// Second push of identical payload should return duplicate without re-applying
	ok2, status2 := cli.pushToGroup(groups[0], WkcMimeTextUtf8, payload, hash, false)
	if !ok2 || status2 != "duplicate" {
		t.Fatalf("expected ok=true status=duplicate, got ok=%v status=%s", ok2, status2)
	}

	// Bad token must be rejected
	badCli := newClipSyncManager("", srvAddr.Port, "wrong-secret", 3003, groups, nil)
	ok3, status3 := badCli.pushToGroup(groups[0], WkcMimeTextUtf8, []byte("evil"), wkcComputeHash(WkcMimeTextUtf8, []byte("evil")), false)
	if ok3 || status3 != "rejected_auth" {
		t.Fatalf("expected rejected_auth for wrong token, got ok=%v status=%s", ok3, status3)
	}

	mu.Lock()
	defer mu.Unlock()
	if len(received) != 1 || received[0] != longText {
		t.Fatalf("expected exactly 1 applied 8KB clipboard text, got count=%d", len(received))
	}
}

func TestParseClipPeerGroups(t *testing.T) {
	explicit := parseClipPeerGroups("mac=192.0.2.20|100.64.0.20,desk=192.0.2.21|100.64.0.21", nil, 48891)
	if len(explicit) != 2 || explicit[0].Name != "mac" || len(explicit[0].Routes) != 2 || explicit[1].Name != "desk" {
		t.Fatalf("unexpected explicit groups: %+v", explicit)
	}

	eps := parseEndpoints("lan:192.0.2.20:48890,ts:100.64.0.20:48890,lan:192.0.2.21:48890,ts:100.64.0.21:48890")
	derived := parseClipPeerGroups("", eps, 48891)
	if len(derived) != 2 || len(derived[0].Routes) != 2 || len(derived[1].Routes) != 2 {
		t.Fatalf("expected 2 derived peer groups with 2 routes each, got %+v", derived)
	}
	if fmt.Sprintf("%s|%s", derived[0].Routes[0].IP, derived[0].Routes[1].IP) != "192.0.2.20|100.64.0.20" {
		t.Fatalf("unexpected group 0 routes: %+v", derived[0].Routes)
	}
	_ = time.Second
}
