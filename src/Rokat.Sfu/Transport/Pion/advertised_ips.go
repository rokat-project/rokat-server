package main

import (
	"errors"
	"net"
	"os"
	"strings"
)

func advertisedSFUIPs() ([]net.IP, error) {
	value := strings.TrimSpace(os.Getenv("ROKAT_SFU_ADVERTISED_IPS"))
	if value == "" {
		return nil, nil
	}

	addresses := make([]net.IP, 0, 2)
	for _, item := range strings.Split(value, ",") {
		literal := strings.TrimSpace(item)
		if lanDebugConfigured() && net.ParseIP(literal).To4() != nil && strings.Contains(literal, ":") {
			return nil, errors.New("LAN debug advertised address must be a literal IPv4")
		}
		parsed := net.ParseIP(literal)
		if parsed == nil || parsed.To4() == nil || !isAllowedMediaIP(parsed) {
			return nil, errors.New("ROKAT_SFU_ADVERTISED_IPS must contain public IPv4 addresses separated by commas")
		}
		parsed = parsed.To4()
		duplicate := false
		for _, existing := range addresses {
			if existing.Equal(parsed) {
				duplicate = true
				break
			}
		}
		if !duplicate {
			addresses = append(addresses, parsed)
		}
	}
	return addresses, nil
}
