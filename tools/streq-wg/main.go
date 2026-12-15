//go:build cgo

// streq-wg: userspace WireGuard + gVisor netstack C-shared library (Stream D / CLOUD-27).
//
// Exposes C functions so OpenIPC Viewer (.NET) can open TCP connections into a
// Streq overlay (10.80.x.y) without root privileges or a kernel TUN device:
//
//   int streq_wg_open(const char *uapi_config, const char *local_ip, int mtu);
//   int streq_wg_forward_tcp(int handle, const char *target_ip, int target_port);
//   int streq_wg_probe_tcp(int handle, const char *target_ip, int target_port, int timeout_ms);
//   int streq_wg_ipc_set(int handle, const char *uapi_config);
//   long long streq_wg_peer_handshake(int handle, const char *peer_pub_key_hex, long long *out_rx_bytes);
//   void streq_wg_close(int handle);
//
// On Linux desktop, build with CGO_ENABLED=0 instead to produce the out-of-process
// streq-wg-helper executable (avoids Go/CoreCLR signal and glibc TLS conflicts).
//
// Licenses: wireguard-go is MIT; gVisor netstack is Apache-2.0.
package main

import "C"

//export streq_wg_open
func streq_wg_open(uapiConfig *C.char, localIP *C.char, mtu C.int) C.int {
	if uapiConfig == nil || localIP == nil {
		return -1
	}
	return C.int(openTunnel(C.GoString(uapiConfig), C.GoString(localIP), int(mtu)))
}

//export streq_wg_forward_tcp
func streq_wg_forward_tcp(handle C.int, targetIP *C.char, targetPort C.int) C.int {
	if targetIP == nil {
		return -1
	}
	return C.int(forwardTCP(int(handle), C.GoString(targetIP), int(targetPort)))
}

//export streq_wg_probe_tcp
func streq_wg_probe_tcp(handle C.int, targetIP *C.char, targetPort C.int, timeoutMs C.int) C.int {
	if targetIP == nil {
		return -1
	}
	return C.int(probeTCP(int(handle), C.GoString(targetIP), int(targetPort), int(timeoutMs)))
}

//export streq_wg_ipc_set
func streq_wg_ipc_set(handle C.int, uapiConfig *C.char) C.int {
	if uapiConfig == nil {
		return -1
	}
	return C.int(ipcSet(int(handle), C.GoString(uapiConfig)))
}

//export streq_wg_peer_handshake
func streq_wg_peer_handshake(handle C.int, peerPubKeyHex *C.char, outRxBytes *C.longlong) C.longlong {
	if peerPubKeyHex == nil {
		return -1
	}
	sec, rx := peerHandshake(int(handle), C.GoString(peerPubKeyHex))
	if sec >= 0 && outRxBytes != nil {
		*outRxBytes = C.longlong(rx)
	}
	return C.longlong(sec)
}

//export streq_wg_close
func streq_wg_close(handle C.int) {
	closeTunnel(int(handle))
}

func main() {}
