// Pure-Go userspace WireGuard + gVisor netstack tunnel implementation shared by:
//   - the CGO -buildmode=c-shared library (Windows, macOS, Android) in main.go
//   - the out-of-process helper binary (Linux desktop) in helper_main.go / helper_rpc.go
//
// Licenses: wireguard-go is MIT; gVisor netstack is Apache-2.0.
package main

import (
	"context"
	"fmt"
	"io"
	"net"
	"net/netip"
	"strconv"
	"strings"
	"sync"
	"time"

	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/device"
	"golang.zx2c4.com/wireguard/tun/netstack"
)

type dialFunc func(ctx context.Context, network, addr string) (net.Conn, error)

type tunnelInstance struct {
	dev       *device.Device
	tnet      *netstack.Net
	dial      dialFunc
	ctx       context.Context
	cancel    context.CancelFunc
	mu        sync.Mutex
	listeners []net.Listener
	conns     map[net.Conn]struct{}
	closed    bool
}

func newTunnelInstance(dev *device.Device, tnet *netstack.Net, dial dialFunc) *tunnelInstance {
	ctx, cancel := context.WithCancel(context.Background())
	return &tunnelInstance{
		dev:    dev,
		tnet:   tnet,
		dial:   dial,
		ctx:    ctx,
		cancel: cancel,
		conns:  make(map[net.Conn]struct{}),
	}
}

func (inst *tunnelInstance) trackConn(c net.Conn) bool {
	inst.mu.Lock()
	defer inst.mu.Unlock()
	if inst.closed {
		return false
	}
	inst.conns[c] = struct{}{}
	return true
}

func (inst *tunnelInstance) untrackConn(c net.Conn) {
	inst.mu.Lock()
	delete(inst.conns, c)
	inst.mu.Unlock()
}

func (inst *tunnelInstance) probeTCP(targetAddr string, timeout time.Duration) error {
	inst.mu.Lock()
	closed := inst.closed
	inst.mu.Unlock()
	if closed {
		return net.ErrClosed
	}

	ctx, cancel := context.WithTimeout(inst.ctx, timeout)
	defer cancel()

	c, err := inst.dial(ctx, "tcp", targetAddr)
	if err != nil {
		return err
	}
	_ = c.Close()
	return nil
}

func (inst *tunnelInstance) addListener(ln net.Listener) bool {
	inst.mu.Lock()
	defer inst.mu.Unlock()
	if inst.closed {
		return false
	}
	inst.listeners = append(inst.listeners, ln)
	return true
}

func (inst *tunnelInstance) close() {
	inst.cancel()

	inst.mu.Lock()
	if inst.closed {
		inst.mu.Unlock()
		return
	}
	inst.closed = true
	lns := inst.listeners
	inst.listeners = nil
	conns := inst.conns
	inst.conns = nil
	inst.mu.Unlock()

	for _, ln := range lns {
		_ = ln.Close()
	}
	for c := range conns {
		_ = c.Close()
	}
	if inst.dev != nil {
		inst.dev.Close()
	}
}

var (
	instMu    sync.Mutex
	nextID    = 1
	instances = map[int]*tunnelInstance{}
)

func openTunnel(uapiConfig, localIP string, mtu int) int {
	if uapiConfig == "" || localIP == "" {
		return -1
	}
	addr, err := netip.ParseAddr(localIP)
	if err != nil {
		return -2
	}
	m := mtu
	if m <= 0 {
		m = 1280
	}

	tunDev, tnet, err := netstack.CreateNetTUN([]netip.Addr{addr}, nil, m)
	if err != nil {
		return -3
	}

	dev := device.NewDevice(tunDev, conn.NewDefaultBind(), device.NewLogger(device.LogLevelSilent, ""))
	if err := dev.IpcSet(uapiConfig); err != nil {
		dev.Close()
		return -4
	}
	if err := dev.Up(); err != nil {
		dev.Close()
		return -5
	}

	instMu.Lock()
	id := nextID
	nextID++
	instances[id] = newTunnelInstance(dev, tnet, tnet.DialContext)
	instMu.Unlock()
	return id
}

func forwardTCP(handle int, targetIP string, targetPort int) int {
	if targetIP == "" || targetPort <= 0 || targetPort > 65535 {
		return -1
	}
	instMu.Lock()
	inst := instances[handle]
	instMu.Unlock()
	if inst == nil {
		return -2
	}

	targetAddr := net.JoinHostPort(targetIP, fmt.Sprintf("%d", targetPort))
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return -3
	}

	if !inst.addListener(ln) {
		_ = ln.Close()
		return -4
	}

	go acceptLoop(inst, ln, targetAddr)
	return ln.Addr().(*net.TCPAddr).Port
}

func probeTCP(handle int, targetIP string, targetPort, timeoutMs int) int {
	if targetIP == "" || targetPort <= 0 || targetPort > 65535 {
		return -1
	}
	instMu.Lock()
	inst := instances[handle]
	instMu.Unlock()
	if inst == nil {
		return -2
	}

	ms := timeoutMs
	if ms <= 0 {
		ms = 3000
	} else if ms > 30000 {
		ms = 30000
	}

	targetAddr := net.JoinHostPort(targetIP, fmt.Sprintf("%d", targetPort))
	if err := inst.probeTCP(targetAddr, time.Duration(ms)*time.Millisecond); err != nil {
		return -5
	}
	return 1
}

func acceptLoop(inst *tunnelInstance, ln net.Listener, targetAddr string) {
	for {
		localConn, err := ln.Accept()
		if err != nil {
			return
		}
		if !inst.trackConn(localConn) {
			_ = localConn.Close()
			return
		}
		go proxyConn(inst, localConn, targetAddr)
	}
}

func closeWrite(c net.Conn) {
	if cw, ok := c.(interface{ CloseWrite() error }); ok {
		_ = cw.CloseWrite()
	}
}

func proxyConn(inst *tunnelInstance, localConn net.Conn, targetAddr string) {
	defer func() {
		inst.untrackConn(localConn)
		_ = localConn.Close()
	}()

	ctx, cancel := context.WithTimeout(inst.ctx, 10*time.Second)
	defer cancel()

	remoteConn, err := inst.dial(ctx, "tcp", targetAddr)
	if err != nil {
		return
	}
	if !inst.trackConn(remoteConn) {
		_ = remoteConn.Close()
		return
	}
	defer func() {
		inst.untrackConn(remoteConn)
		_ = remoteConn.Close()
	}()

	errCh := make(chan error, 2)
	go func() {
		_, err := io.Copy(remoteConn, localConn)
		if err == nil {
			closeWrite(remoteConn)
		}
		errCh <- err
	}()
	go func() {
		_, err := io.Copy(localConn, remoteConn)
		if err == nil {
			closeWrite(localConn)
		}
		errCh <- err
	}()

	if firstErr := <-errCh; firstErr != nil {
		_ = localConn.Close()
		_ = remoteConn.Close()
	}
	<-errCh
}

func ipcSet(handle int, uapiConfig string) int {
	if uapiConfig == "" {
		return -1
	}
	instMu.Lock()
	inst := instances[handle]
	instMu.Unlock()
	if inst == nil || inst.dev == nil {
		return -2
	}
	if err := inst.dev.IpcSet(uapiConfig); err != nil {
		return -3
	}
	return 1
}

func peerHandshake(handle int, peerPubKeyHex string) (int64, int64) {
	if peerPubKeyHex == "" {
		return -1, 0
	}
	instMu.Lock()
	inst := instances[handle]
	instMu.Unlock()
	if inst == nil || inst.dev == nil {
		return -2, 0
	}
	text, err := inst.dev.IpcGet()
	if err != nil {
		return -3, 0
	}
	sec, rx, found := parsePeerHandshake(text, peerPubKeyHex)
	if !found {
		return -4, 0
	}
	return sec, rx
}

func parsePeerHandshake(ipcText, targetPubKeyHex string) (handshakeSec int64, rxBytes int64, found bool) {
	want := strings.ToLower(strings.TrimSpace(targetPubKeyHex))
	if want == "" {
		return 0, 0, false
	}

	inPeer := false
	for _, line := range strings.Split(ipcText, "\n") {
		line = strings.TrimSpace(line)
		if line == "" {
			continue
		}
		k, v, ok := strings.Cut(line, "=")
		if !ok {
			continue
		}
		if k == "public_key" {
			if inPeer {
				return handshakeSec, rxBytes, true
			}
			if strings.ToLower(v) == want {
				inPeer = true
				found = true
			}
			continue
		}
		if !inPeer {
			continue
		}
		switch k {
		case "last_handshake_time_sec":
			if n, err := strconv.ParseInt(v, 10, 64); err == nil {
				handshakeSec = n
			}
		case "rx_bytes":
			if n, err := strconv.ParseInt(v, 10, 64); err == nil {
				rxBytes = n
			}
		}
	}
	return handshakeSec, rxBytes, found
}

func closeTunnel(handle int) {
	instMu.Lock()
	inst := instances[handle]
	delete(instances, handle)
	instMu.Unlock()
	if inst == nil {
		return
	}

	inst.close()
}

func closeAllTunnels() {
	instMu.Lock()
	all := make([]*tunnelInstance, 0, len(instances))
	for id, inst := range instances {
		all = append(all, inst)
		delete(instances, id)
	}
	instMu.Unlock()

	for _, inst := range all {
		inst.close()
	}
}
