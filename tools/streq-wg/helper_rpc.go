package main

import (
	"bufio"
	"encoding/json"
	"io"
	"sync"
)

type helperRequest struct {
	ID         int64  `json:"id,omitempty"`
	Op         string `json:"op"`
	Handle     int    `json:"handle,omitempty"`
	UapiConfig string `json:"uapi_config,omitempty"`
	LocalIP    string `json:"local_ip,omitempty"`
	Mtu        int    `json:"mtu,omitempty"`
	TargetIP   string `json:"target_ip,omitempty"`
	TargetPort int    `json:"target_port,omitempty"`
	TimeoutMs  int    `json:"timeout_ms,omitempty"`
	PeerPubKey string `json:"peer_pub_key,omitempty"`
}

type helperResponse struct {
	ID      int64 `json:"id,omitempty"`
	Ok      bool  `json:"ok"`
	Code    int64 `json:"code"`
	RxBytes int64 `json:"rx_bytes,omitempty"`
}

const maxConcurrentProbes = 16

// serveHelper handles line-delimited JSON-RPC requests over stdin/stdout so the Linux desktop
// host can run wireguard-go out-of-process without loading the Go runtime into CoreCLR.
// probe_tcp requests run concurrently (bounded) with request-ID correlation so a slow camera
// never stalls unrelated probes or tunnel mutations. When r reaches EOF (including if the
// parent exits abruptly), all tunnels are closed cleanly.
func serveHelper(r io.Reader, w io.Writer) {
	var (
		writeMu  sync.Mutex
		probeWG  sync.WaitGroup
		probeSem = make(chan struct{}, maxConcurrentProbes)
	)

	defer func() {
		closeAllTunnels()
		probeWG.Wait()
	}()

	scanner := bufio.NewScanner(r)
	// Allow large UAPI configurations with many peers.
	scanner.Buffer(make([]byte, 64*1024), 4*1024*1024)
	enc := json.NewEncoder(w)

	writeResp := func(resp helperResponse) error {
		writeMu.Lock()
		defer writeMu.Unlock()
		return enc.Encode(resp)
	}

	for scanner.Scan() {
		line := scanner.Bytes()
		if len(line) == 0 {
			continue
		}

		var req helperRequest
		if err := json.Unmarshal(line, &req); err != nil {
			_ = writeResp(helperResponse{Ok: false, Code: -1})
			continue
		}

		switch req.Op {
		case "ping":
			if err := writeResp(helperResponse{ID: req.ID, Ok: true, Code: 1}); err != nil {
				return
			}
		case "open":
			code := int64(openTunnel(req.UapiConfig, req.LocalIP, req.Mtu))
			if err := writeResp(helperResponse{ID: req.ID, Ok: true, Code: code}); err != nil {
				return
			}
		case "forward_tcp":
			code := int64(forwardTCP(req.Handle, req.TargetIP, req.TargetPort))
			if err := writeResp(helperResponse{ID: req.ID, Ok: true, Code: code}); err != nil {
				return
			}
		case "probe_tcp":
			reqCopy := req
			probeWG.Add(1)
			go func() {
				defer probeWG.Done()
				probeSem <- struct{}{}
				defer func() { <-probeSem }()
				code := int64(probeTCP(reqCopy.Handle, reqCopy.TargetIP, reqCopy.TargetPort, reqCopy.TimeoutMs))
				_ = writeResp(helperResponse{ID: reqCopy.ID, Ok: true, Code: code})
			}()
		case "ipc_set":
			code := int64(ipcSet(req.Handle, req.UapiConfig))
			if err := writeResp(helperResponse{ID: req.ID, Ok: true, Code: code}); err != nil {
				return
			}
		case "peer_handshake":
			sec, rx := peerHandshake(req.Handle, req.PeerPubKey)
			if err := writeResp(helperResponse{ID: req.ID, Ok: true, Code: sec, RxBytes: rx}); err != nil {
				return
			}
		case "close":
			closeTunnel(req.Handle)
			if err := writeResp(helperResponse{ID: req.ID, Ok: true, Code: 0}); err != nil {
				return
			}
		case "quit":
			closeAllTunnels()
			probeWG.Wait()
			_ = writeResp(helperResponse{ID: req.ID, Ok: true, Code: 0})
			return
		default:
			if err := writeResp(helperResponse{ID: req.ID, Ok: false, Code: -99}); err != nil {
				return
			}
		}
	}
}
