package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net"
	"strings"
	"testing"
	"time"
)

func TestProxyConnPreservesDelayedReplyAfterClientHalfClose(t *testing.T) {
	// Simulated camera server: reads until client EOF, waits briefly, then replies.
	backendLn, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("listen backend: %v", err)
	}
	defer backendLn.Close()

	go func() {
		srvConn, err := backendLn.Accept()
		if err != nil {
			return
		}
		defer srvConn.Close()

		req, err := io.ReadAll(srvConn)
		if err != nil {
			return
		}
		time.Sleep(50 * time.Millisecond)
		_, _ = srvConn.Write(append([]byte("reply:"), req...))
	}()

	var dialer net.Dialer
	inst := newTunnelInstance(nil, nil, dialer.DialContext)
	defer inst.close()

	frontLn, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("listen frontend: %v", err)
	}
	if !inst.addListener(frontLn) {
		t.Fatal("addListener returned false on open instance")
	}
	go acceptLoop(inst, frontLn, backendLn.Addr().String())

	client, err := net.Dial("tcp", frontLn.Addr().String())
	if err != nil {
		t.Fatalf("dial frontend: %v", err)
	}
	defer client.Close()

	if _, err := client.Write([]byte("ping")); err != nil {
		t.Fatalf("write request: %v", err)
	}
	if err := client.(*net.TCPConn).CloseWrite(); err != nil {
		t.Fatalf("half-close write: %v", err)
	}

	_ = client.SetReadDeadline(time.Now().Add(2 * time.Second))
	got, err := io.ReadAll(client)
	if err != nil {
		t.Fatalf("read reply: %v", err)
	}
	if !bytes.Equal(got, []byte("reply:ping")) {
		t.Fatalf("got %q, want %q", string(got), "reply:ping")
	}
}

func TestCloseTerminatesActiveClientsAndCancelsPendingDial(t *testing.T) {
	dialStarted := make(chan struct{})
	dialCanceled := make(chan struct{})

	inst := newTunnelInstance(nil, nil, func(ctx context.Context, network, addr string) (net.Conn, error) {
		close(dialStarted)
		<-ctx.Done()
		close(dialCanceled)
		return nil, ctx.Err()
	})

	frontLn, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("listen frontend: %v", err)
	}
	if !inst.addListener(frontLn) {
		t.Fatal("addListener returned false")
	}
	go acceptLoop(inst, frontLn, "10.80.1.2:554")

	client, err := net.Dial("tcp", frontLn.Addr().String())
	if err != nil {
		t.Fatalf("dial frontend: %v", err)
	}
	defer client.Close()

	select {
	case <-dialStarted:
	case <-time.After(2 * time.Second):
		t.Fatal("proxy did not start dialing")
	}

	inst.close()

	select {
	case <-dialCanceled:
	case <-time.After(2 * time.Second):
		t.Fatal("close did not cancel pending dial")
	}

	_ = client.SetReadDeadline(time.Now().Add(2 * time.Second))
	buf := make([]byte, 1)
	if _, err := client.Read(buf); err == nil {
		t.Fatal("expected client socket to be closed after tunnel shutdown")
	}
}

func TestParsePeerHandshake(t *testing.T) {
	ipc := `private_key=0000
listen_port=51820
public_key=aaaa1111
endpoint=1.2.3.4:51820
rx_bytes=1234
last_handshake_time_sec=1700000000
public_key=bbbb2222
endpoint=5.6.7.8:51820
rx_bytes=98765
last_handshake_time_sec=1700000420
`
	sec, rx, found := parsePeerHandshake(ipc, "BBBB2222")
	if !found {
		t.Fatal("expected peer bbbb2222 to be found")
	}
	if sec != 1700000420 || rx != 98765 {
		t.Fatalf("unexpected stats: sec=%d rx=%d", sec, rx)
	}

	if _, _, ok := parsePeerHandshake(ipc, "cccc3333"); ok {
		t.Fatal("expected unknown peer not to be found")
	}
}

func TestServeHelperPingAndInvalidHandle(t *testing.T) {
	in := strings.Join([]string{
		`{"id":1,"op":"ping"}`,
		`{"id":2,"op":"forward_tcp","handle":9999,"target_ip":"10.80.1.2","target_port":554}`,
		`{"id":3,"op":"peer_handshake","handle":9999,"peer_pub_key":"aaaa"}`,
		`{"id":4,"op":"quit"}`,
	}, "\n") + "\n"

	var out bytes.Buffer
	serveHelper(strings.NewReader(in), &out)

	lines := strings.Split(strings.TrimSpace(out.String()), "\n")
	if len(lines) != 4 {
		t.Fatalf("expected 4 responses, got %d: %q", len(lines), out.String())
	}

	var ping helperResponse
	if err := json.Unmarshal([]byte(lines[0]), &ping); err != nil || ping.ID != 1 || !ping.Ok || ping.Code != 1 {
		t.Fatalf("unexpected ping response: %q (err=%v)", lines[0], err)
	}

	var fwd helperResponse
	if err := json.Unmarshal([]byte(lines[1]), &fwd); err != nil || fwd.ID != 2 || !fwd.Ok || fwd.Code != -2 {
		t.Fatalf("unexpected forward_tcp response: %q (err=%v)", lines[1], err)
	}

	var hs helperResponse
	if err := json.Unmarshal([]byte(lines[2]), &hs); err != nil || hs.ID != 3 || !hs.Ok || hs.Code != -2 {
		t.Fatalf("unexpected peer_handshake response: %q (err=%v)", lines[2], err)
	}

	var quit helperResponse
	if err := json.Unmarshal([]byte(lines[3]), &quit); err != nil || quit.ID != 4 || !quit.Ok || quit.Code != 0 {
		t.Fatalf("unexpected quit response: %q (err=%v)", lines[3], err)
	}
}
