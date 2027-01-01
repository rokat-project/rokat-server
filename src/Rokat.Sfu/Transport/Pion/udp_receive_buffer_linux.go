package main

import (
	"fmt"
	"net"
	"os"

	"golang.org/x/sys/unix"
)

func ensureUDPReceiveBuffer(conn *net.UDPConn, requested int) error {
	raw, err := conn.SyscallConn()
	if err != nil {
		return fmt.Errorf("get socket for SO_RCVBUF: %w", err)
	}
	var bufferErr error
	if err := raw.Control(func(fd uintptr) {
		bufferErr = checkUDPReceiveBuffer(int(fd), requested)
	}); err != nil {
		return fmt.Errorf("access socket for SO_RCVBUF: %w", err)
	}
	return bufferErr
}

func checkUDPReceiveBuffer(fd, requested int) error {
	effective, err := unix.GetsockoptInt(fd, unix.SOL_SOCKET, unix.SO_RCVBUF)
	if err != nil {
		return fmt.Errorf("read SO_RCVBUF: %w", err)
	}
	// Linux doubles both requests for accounting. Only the ordinary request is capped.
	if effective < requested*2 && os.Getenv("ROKAT_SFU_COMPOSE") == "1" && hasNetAdmin() {
		if err := unix.SetsockoptInt(fd, unix.SOL_SOCKET, unix.SO_RCVBUFFORCE, requested); err != nil {
			return fmt.Errorf("set SO_RCVBUFFORCE to %d bytes: %w (keeping %d bytes)", requested, err, effective)
		}
		effective, err = unix.GetsockoptInt(fd, unix.SOL_SOCKET, unix.SO_RCVBUF)
		if err != nil {
			return fmt.Errorf("read SO_RCVBUF after SO_RCVBUFFORCE: %w", err)
		}
	}
	if effective < requested*2 {
		return fmt.Errorf("requested %d bytes but effective SO_RCVBUF is %d bytes (expected at least %d); check net.core.rmem_max",
			requested, effective, requested*2)
	}
	return nil
}

// The Compose opt-in is the capability itself, not a separate SFU setting.
func hasNetAdmin() bool {
	header := unix.CapUserHeader{Version: unix.LINUX_CAPABILITY_VERSION_3}
	var caps [2]unix.CapUserData
	return unix.Capget(&header, &caps[0]) == nil && caps[0].Effective&(1<<unix.CAP_NET_ADMIN) != 0
}
