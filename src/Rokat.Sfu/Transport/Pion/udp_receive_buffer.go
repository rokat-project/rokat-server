package main

import (
	"fmt"
	"net"
)

const (
	sharedUDPReceiveBufferBytes    = 2 << 20
	turnRelayUDPReceiveBufferBytes = 1 << 20
)

// configureUDPReceiveBuffer requests room for a short burst on an OS UDP socket.
func configureUDPReceiveBuffer(conn net.PacketConn, requested int) error {
	udp, ok := conn.(*net.UDPConn)
	if !ok {
		return nil // A virtual PacketConn has no kernel socket buffer.
	}
	if err := udp.SetReadBuffer(requested); err != nil {
		return fmt.Errorf("request %d bytes: %w", requested, err)
	}
	return ensureUDPReceiveBuffer(udp, requested)
}
