package main

import (
	"bufio"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// Connection limits of the HTTP control API (spec/mcp.md section 2 rule 9).

func TestLimitListenerAnswers503OverTheCap(t *testing.T) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("listen: %v", err)
	}
	ll := newLimitListener(ln, 1)
	defer ll.Close()
	accepted := make(chan net.Conn, 4)
	go func() {
		for {
			c, err := ll.Accept()
			if err != nil {
				return
			}
			accepted <- c
		}
	}()
	waitAccepted := func() net.Conn {
		t.Helper()
		select {
		case c := <-accepted:
			return c
		case <-time.After(5 * time.Second):
			t.Fatal("connection was not accepted")
			return nil
		}
	}

	first, err := net.Dial("tcp", ln.Addr().String())
	if err != nil {
		t.Fatalf("dial first: %v", err)
	}
	defer first.Close()
	held := waitAccepted()

	second, err := net.Dial("tcp", ln.Addr().String())
	if err != nil {
		t.Fatalf("dial second: %v", err)
	}
	_ = second.SetReadDeadline(time.Now().Add(5 * time.Second))
	got, _ := io.ReadAll(second)
	second.Close()
	if string(got) != mcpTooManyConnectionsResponse {
		t.Fatalf("over the cap got %q, want the 503 too_many_connections answer", got)
	}

	// Closing frees the slot exactly once, however often Close is called.
	_ = held.Close()
	_ = held.Close()
	third, err := net.Dial("tcp", ln.Addr().String())
	if err != nil {
		t.Fatalf("dial third: %v", err)
	}
	defer third.Close()
	c := waitAccepted()
	_ = c.Close()
	if n := len(ll.sem); n != 0 {
		t.Fatalf("%d slots still held after every connection closed", n)
	}
}

func TestMCPHTTPServerHasDeadlines(t *testing.T) {
	srv := newMCPHTTPServer("127.0.0.1:0", http.NotFoundHandler())
	if srv.ReadHeaderTimeout <= 0 || srv.ReadTimeout <= 0 || srv.IdleTimeout <= 0 {
		t.Fatalf("read and idle timeouts must be set: %+v", srv)
	}
	// Write deadlines start with the response (writeDeadlineWriter), so a long tool call is not cut off.
	if srv.WriteTimeout != 0 {
		t.Fatalf("WriteTimeout = %v would count tool run time; want 0", srv.WriteTimeout)
	}
}

func TestEventStreamOutlivesServerTimeouts(t *testing.T) {
	cfgPath := filepath.Join(t.TempDir(), "config.json")
	if err := saveWarpPeerConfig(cfgPath, defaultWarpPeerConfig()); err != nil {
		t.Fatalf("saveWarpPeerConfig: %v", err)
	}
	srv := newMCPServer(nil, cfgPath)
	ts := httptest.NewUnstartedServer(srv.handler())
	// Far shorter than the stream lives: handleSSE must lift both for its connection.
	ts.Config.ReadTimeout = 300 * time.Millisecond
	ts.Config.WriteTimeout = 300 * time.Millisecond
	ts.Start()
	defer ts.Close()
	defer srv.close()

	resp, err := http.Get(ts.URL + "/api/v1/events")
	if err != nil {
		t.Fatalf("GET /api/v1/events: %v", err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("GET /api/v1/events = %d", resp.StatusCode)
	}
	events := make(chan string, 8)
	go func() {
		br := bufio.NewReader(resp.Body)
		var frame []string
		for {
			line, err := br.ReadString('\n')
			if err != nil {
				close(events)
				return
			}
			line = strings.TrimRight(line, "\r\n")
			switch {
			case line == "" && len(frame) > 0:
				events <- strings.Join(frame, "\n")
				frame = nil
			case line != "" && !strings.HasPrefix(line, ":"):
				frame = append(frame, line)
			}
		}
	}()
	next := func(what string) {
		t.Helper()
		select {
		case ev, ok := <-events:
			if !ok {
				t.Fatalf("%s: stream ended", what)
			}
			if !strings.HasPrefix(ev, "event: status") {
				t.Fatalf("%s: got %q", what, ev)
			}
		case <-time.After(5 * time.Second):
			t.Fatalf("%s: no frame", what)
		}
	}
	next("initial frame")
	time.Sleep(800 * time.Millisecond)
	srv.broadcastStatus()
	next("frame after the server timeouts passed")
}
