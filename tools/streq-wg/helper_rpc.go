package main

import (
	"bufio"
	"encoding/json"
	"io"
)

type helperRequest struct {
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
	Ok      bool  `json:"ok"`
	Code    int64 `json:"code"`
	RxBytes int64 `json:"rx_bytes,omitempty"`
}

// serveHelper handles line-delimited JSON-RPC requests over stdin/stdout so the Linux desktop
// host can run wireguard-go out-of-process without loading the Go runtime into CoreCLR.
// When r reaches EOF (including if the parent exits abruptly), all tunnels are closed cleanly.
func serveHelper(r io.Reader, w io.Writer) {
	defer closeAllTunnels()

	scanner := bufio.NewScanner(r)
	// Allow large UAPI configurations with many peers.
	scanner.Buffer(make([]byte, 64*1024), 4*1024*1024)
	enc := json.NewEncoder(w)

	for scanner.Scan() {
		line := scanner.Bytes()
		if len(line) == 0 {
			continue
		}

		var req helperRequest
		if err := json.Unmarshal(line, &req); err != nil {
			_ = enc.Encode(helperResponse{Ok: false, Code: -1})
			continue
		}

		var resp helperResponse
		switch req.Op {
		case "ping":
			resp = helperResponse{Ok: true, Code: 1}
		case "open":
			resp = helperResponse{Ok: true, Code: int64(openTunnel(req.UapiConfig, req.LocalIP, req.Mtu))}
		case "forward_tcp":
			resp = helperResponse{Ok: true, Code: int64(forwardTCP(req.Handle, req.TargetIP, req.TargetPort))}
		case "probe_tcp":
			resp = helperResponse{Ok: true, Code: int64(probeTCP(req.Handle, req.TargetIP, req.TargetPort, req.TimeoutMs))}
		case "ipc_set":
			resp = helperResponse{Ok: true, Code: int64(ipcSet(req.Handle, req.UapiConfig))}
		case "peer_handshake":
			sec, rx := peerHandshake(req.Handle, req.PeerPubKey)
			resp = helperResponse{Ok: true, Code: sec, RxBytes: rx}
		case "close":
			closeTunnel(req.Handle)
			resp = helperResponse{Ok: true, Code: 0}
		case "quit":
			closeAllTunnels()
			_ = enc.Encode(helperResponse{Ok: true, Code: 0})
			return
		default:
			resp = helperResponse{Ok: false, Code: -99}
		}

		if err := enc.Encode(resp); err != nil {
			return
		}
	}
}
