// streq-wg: userspace WireGuard + gVisor netstack C-shared library (Stream D / CLOUD-27).
//
// Exposes three C functions so OpenIPC Viewer (.NET) can open TCP connections into a
// Streq overlay (10.80.x.y) without root privileges or a kernel TUN device:
//
//   int streq_wg_open(const char *uapi_config, const char *local_ip, int mtu);
//   int streq_wg_forward_tcp(int handle, const char *target_ip, int target_port);
//   void streq_wg_close(int handle);
//
// Licenses: wireguard-go is MIT; gVisor netstack is Apache-2.0.
package main

import "C"

import (
	"context"
	"fmt"
	"io"
	"net"
	"net/netip"
	"sync"
	"time"

	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/device"
	"golang.zx2c4.com/wireguard/tun/netstack"
)

type tunnelInstance struct {
	dev       *device.Device
	tnet      *netstack.Net
	mu        sync.Mutex
	listeners []net.Listener
	closed    bool
}

var (
	instMu    sync.Mutex
	nextID    = 1
	instances = map[int]*tunnelInstance{}
)

//export streq_wg_open
func streq_wg_open(uapiConfig *C.char, localIP *C.char, mtu C.int) C.int {
	if uapiConfig == nil || localIP == nil {
		return -1
	}
	addr, err := netip.ParseAddr(C.GoString(localIP))
	if err != nil {
		return -2
	}
	m := int(mtu)
	if m <= 0 {
		m = 1280
	}

	tunDev, tnet, err := netstack.CreateNetTUN([]netip.Addr{addr}, nil, m)
	if err != nil {
		return -3
	}

	dev := device.NewDevice(tunDev, conn.NewDefaultBind(), device.NewLogger(device.LogLevelSilent, ""))
	if err := dev.IpcSet(C.GoString(uapiConfig)); err != nil {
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
	instances[id] = &tunnelInstance{dev: dev, tnet: tnet}
	instMu.Unlock()
	return C.int(id)
}

//export streq_wg_forward_tcp
func streq_wg_forward_tcp(handle C.int, targetIP *C.char, targetPort C.int) C.int {
	if targetIP == nil || targetPort <= 0 || targetPort > 65535 {
		return -1
	}
	instMu.Lock()
	inst := instances[int(handle)]
	instMu.Unlock()
	if inst == nil {
		return -2
	}

	targetAddr := net.JoinHostPort(C.GoString(targetIP), fmt.Sprintf("%d", int(targetPort)))
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return -3
	}

	inst.mu.Lock()
	if inst.closed {
		inst.mu.Unlock()
		_ = ln.Close()
		return -4
	}
	inst.listeners = append(inst.listeners, ln)
	inst.mu.Unlock()

	go acceptLoop(inst, ln, targetAddr)
	return C.int(ln.Addr().(*net.TCPAddr).Port)
}

func acceptLoop(inst *tunnelInstance, ln net.Listener, targetAddr string) {
	for {
		localConn, err := ln.Accept()
		if err != nil {
			return
		}
		go proxyConn(inst.tnet, localConn, targetAddr)
	}
}

func proxyConn(tnet *netstack.Net, localConn net.Conn, targetAddr string) {
	defer localConn.Close()
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	remoteConn, err := tnet.DialContext(ctx, "tcp", targetAddr)
	if err != nil {
		return
	}
	defer remoteConn.Close()

	done := make(chan struct{}, 2)
	go func() {
		_, _ = io.Copy(remoteConn, localConn)
		done <- struct{}{}
	}()
	go func() {
		_, _ = io.Copy(localConn, remoteConn)
		done <- struct{}{}
	}()
	<-done
}

//export streq_wg_close
func streq_wg_close(handle C.int) {
	instMu.Lock()
	inst := instances[int(handle)]
	delete(instances, int(handle))
	instMu.Unlock()
	if inst == nil {
		return
	}

	inst.mu.Lock()
	inst.closed = true
	lns := inst.listeners
	inst.listeners = nil
	inst.mu.Unlock()

	for _, ln := range lns {
		_ = ln.Close()
	}
	inst.dev.Close()
}

func main() {}
