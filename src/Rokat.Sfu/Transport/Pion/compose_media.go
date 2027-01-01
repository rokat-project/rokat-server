package main

import (
	"net"
	"net/netip"
	"sync"
)

// The SFU and its embedded TURN server advertise the same fixed Compose IPv4.
// Only UDP sockets opened by this instance participate in local routing.
type composeMediaNetwork struct {
	public  netip.Addr
	mu      sync.RWMutex
	sockets map[uint16]*localMediaConn
}

func newComposeMediaNetwork(address net.IP) *composeMediaNetwork {
	ip, ok := netip.AddrFromSlice(address.To4())
	if !ok || !isPublicMediaIP(address) || lanDebugConfigured() {
		return nil
	}
	return &composeMediaNetwork{public: ip, sockets: make(map[uint16]*localMediaConn)}
}

func (network *composeMediaNetwork) wrap(conn net.PacketConn) net.PacketConn {
	udp, ok := conn.(*net.UDPConn)
	if !ok {
		return conn
	}
	port := udp.LocalAddr().(*net.UDPAddr).AddrPort().Port()
	socket := &localMediaConn{UDPConn: udp, network: network, port: port}
	network.mu.Lock()
	network.sockets[port] = socket
	network.mu.Unlock()
	return socket
}

var mediaLoopback = netip.AddrFrom4([4]byte{127, 0, 0, 1})

type localMediaConn struct {
	*net.UDPConn
	network *composeMediaNetwork
	port    uint16
}

func (conn *localMediaConn) Close() error {
	conn.network.mu.Lock()
	if conn.network.sockets[conn.port] == conn {
		delete(conn.network.sockets, conn.port)
	}
	conn.network.mu.Unlock()
	return conn.UDPConn.Close()
}

// Pion ICE uses the AddrPort methods on its shared UDP mux. TURN uses PacketConn.
func (conn *localMediaConn) WriteToAddrPort(data []byte, peer netip.AddrPort) (int, error) {
	if peer.Addr().Unmap() == conn.network.public && peer.Port() != conn.port {
		// Keep the destination registered until the kernel accepts the datagram.
		conn.network.mu.RLock()
		if conn.network.sockets[peer.Port()] != nil {
			defer conn.network.mu.RUnlock()
			return conn.WriteToUDPAddrPort(data, netip.AddrPortFrom(mediaLoopback, peer.Port()))
		}
		conn.network.mu.RUnlock()
	}
	return conn.WriteToUDPAddrPort(data, peer)
}

func (conn *localMediaConn) ReadFromAddrPort(data []byte) (int, netip.AddrPort, error) {
	n, peer, err := conn.ReadFromUDPAddrPort(data)
	if err == nil && peer.Addr().Unmap() == mediaLoopback && peer.Port() != conn.port {
		conn.network.mu.RLock()
		if conn.network.sockets[peer.Port()] != nil {
			peer = netip.AddrPortFrom(conn.network.public, peer.Port())
		}
		conn.network.mu.RUnlock()
	}
	return n, peer, err
}

func (conn *localMediaConn) WriteTo(data []byte, peer net.Addr) (int, error) {
	if addr, ok := peer.(*net.UDPAddr); ok && addr != nil && addr.Port > 0 && addr.Port <= 65535 {
		return conn.WriteToAddrPort(data, addr.AddrPort())
	}
	return conn.UDPConn.WriteTo(data, peer)
}

func (conn *localMediaConn) ReadFrom(data []byte) (int, net.Addr, error) {
	n, peer, err := conn.ReadFromAddrPort(data)
	if err != nil {
		return n, nil, err
	}
	return n, net.UDPAddrFromAddrPort(peer), nil
}
