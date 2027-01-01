package main

import (
	"encoding/binary"
	"net"
	"net/netip"
	"os"
)

const lanDebugCIDRSetting = "ROKAT_LAN_DEBUG_CIDR"

var lanDebugConfiguration = os.Getenv(lanDebugCIDRSetting)

var privateLANPrefixes = [...]netip.Prefix{
	netip.MustParsePrefix("10.0.0.0/8"),
	netip.MustParsePrefix("172.16.0.0/12"),
	netip.MustParsePrefix("192.168.0.0/16"),
}

// A debug process is restricted to a single explicitly configured RFC1918
// subnet. Empty means production; an invalid nonempty setting allows no peers.
func parseLANDebugCIDR(value string) (netip.Prefix, bool) {
	prefix, err := netip.ParsePrefix(value)
	if err != nil || !prefix.Addr().Is4() || prefix.Bits() < 8 || prefix.Bits() > 30 ||
		prefix != prefix.Masked() || prefix.String() != value {
		return netip.Prefix{}, false
	}
	for _, private := range privateLANPrefixes {
		if private.Bits() <= prefix.Bits() && private.Contains(prefix.Addr()) {
			return prefix, true
		}
	}
	return netip.Prefix{}, false
}

func lanDebugAllows(raw string, ip net.IP) bool {
	prefix, valid := parseLANDebugCIDR(raw)
	address, ok := netip.AddrFromSlice(ip)
	if !valid || !ok {
		return false
	}
	address = address.Unmap()
	if !address.Is4() || !prefix.Contains(address) {
		return false
	}
	// Reject the subnet's own network and broadcast addresses.
	bits := uint32(1) << (32 - prefix.Bits())
	baseBytes, addrBytes := prefix.Addr().As4(), address.As4()
	host := binary.BigEndian.Uint32(addrBytes[:]) - binary.BigEndian.Uint32(baseBytes[:])
	return host != 0 && host != bits-1
}

func lanDebugConfigured() bool { return lanDebugConfiguration != "" }
