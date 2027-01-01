//go:build !linux

package main

import "net"

// Other platforms still receive the SetReadBuffer request.
func ensureUDPReceiveBuffer(_ *net.UDPConn, _ int) error {
	return nil
}
