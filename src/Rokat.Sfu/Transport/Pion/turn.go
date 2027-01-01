package main

import (
	"crypto/hmac"
	"crypto/sha1"
	"crypto/tls"
	"encoding/base64"
	"errors"
	"fmt"
	"log"
	"net"
	"os"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/pion/turn/v5"
)

const (
	turnDefaultRealm             = "rokat"
	turnDefaultRelayMin          = 30000
	turnDefaultRelayMax          = 30049
	turnMaxCredentialAge         = 2 * time.Hour
	turnMinSharedSecretLen       = 32
	turnMaxRelayPortCount        = 1024
	turnMaxAllocationsPerAccount = 8
)

// startTURNFromEnvironment starts the optional UDP and TLS TURN listeners.
// Empty listener addresses keep the standalone media bridge's default behavior.
func startTURNFromEnvironment(composeMedia *composeMediaNetwork, renewals *turnRenewals) (*turn.Server, error) {
	udpAddress := strings.TrimSpace(os.Getenv("ROKAT_SFU_TURN_UDP_ADDR"))
	tlsAddress := strings.TrimSpace(os.Getenv("ROKAT_SFU_TURN_TLS_ADDR"))
	if udpAddress == "" && tlsAddress == "" {
		return nil, nil
	}

	secret := os.Getenv("ROKAT_SFU_TURN_SECRET")
	if len(secret) < turnMinSharedSecretLen {
		return nil, fmt.Errorf("ROKAT_SFU_TURN_SECRET must contain at least %d bytes when TURN is enabled", turnMinSharedSecretLen)
	}
	realm := strings.TrimSpace(os.Getenv("ROKAT_SFU_TURN_REALM"))
	if realm == "" {
		realm = turnDefaultRealm
	}
	if len(realm) > 128 {
		return nil, errors.New("ROKAT_SFU_TURN_REALM must not exceed 128 bytes")
	}

	minPort, maxPort, err := readTurnRelayPortRange()
	if err != nil {
		return nil, err
	}
	if minPort < 1024 || maxPort == 65535 || maxPort < minPort || int(maxPort)-int(minPort)+1 > turnMaxRelayPortCount {
		return nil, fmt.Errorf("ROKAT_TURN_RELAY_PORT_RANGE must contain at most %d ordered ports between 1024 and 65534", turnMaxRelayPortCount)
	}

	bindAddress := strings.TrimSpace(os.Getenv("ROKAT_SFU_TURN_RELAY_ADDR"))
	if bindAddress == "" {
		bindAddress = "0.0.0.0"
	}
	bindIP := net.ParseIP(bindAddress)
	if bindIP == nil || bindIP.To4() == nil {
		return nil, errors.New("ROKAT_SFU_TURN_RELAY_ADDR must be an IPv4 address")
	}
	advertisedAddress := strings.TrimSpace(os.Getenv("ROKAT_SFU_TURN_ADVERTISED_IP"))
	if advertisedAddress == "" {
		advertisedIPs, advertisedErr := advertisedSFUIPs()
		if advertisedErr != nil {
			return nil, advertisedErr
		}
		if len(advertisedIPs) > 0 {
			advertisedAddress = advertisedIPs[len(advertisedIPs)-1].String()
		}
	}
	if lanDebugConfigured() && strings.Contains(advertisedAddress, ":") {
		return nil, errors.New("LAN debug TURN advertised address must be a literal IPv4")
	}
	advertisedIP := net.ParseIP(advertisedAddress)
	if advertisedIP == nil || advertisedIP.To4() == nil || !isAllowedMediaIP(advertisedIP) {
		return nil, errors.New("ROKAT_SFU_TURN_ADVERTISED_IP must be a public IPv4 address or ROKAT_SFU_ADVERTISED_IPS must be set")
	}
	advertisedSFUIPs, err := advertisedSFUIPs()
	if err != nil {
		return nil, err
	}
	return startConfiguredTURN(turnListenerOptions{
		udpAddress: udpAddress, tlsAddress: tlsAddress, secret: secret, realm: realm,
		bindIP: bindIP, advertisedIP: advertisedIP, advertisedSFUIPs: advertisedSFUIPs,
		minPort: minPort, maxPort: maxPort, composeMedia: composeMedia, renewals: renewals,
	})
}

type turnListenerOptions struct {
	udpAddress, tlsAddress, secret, realm string
	bindIP, advertisedIP                  net.IP
	advertisedSFUIPs                      []net.IP
	minPort, maxPort                      uint16
	composeMedia                          *composeMediaNetwork
	renewals                              *turnRenewals
}

func startConfiguredTURN(options turnListenerOptions) (*turn.Server, error) {
	udpAddress, tlsAddress := options.udpAddress, options.tlsAddress
	secret, realm := options.secret, options.realm
	bindIP, advertisedIP := options.bindIP, options.advertisedIP
	advertisedSFUIPs := options.advertisedSFUIPs
	minPort, maxPort := options.minPort, options.maxPort
	var err error
	quota := &turnAllocationQuota{active: make(map[string]int), pending: make(map[string]int), renewals: options.renewals}

	newGenerator := func() turn.RelayAddressGenerator {
		return &quotaRelayAddressGenerator{
			inner: &turn.RelayAddressGeneratorPortRange{
				RelayAddress: advertisedIP.To4(),
				MinPort:      minPort,
				MaxPort:      maxPort,
				MaxRetries:   100,
				Address:      bindIP.String(),
			},
			quota:        quota,
			composeMedia: options.composeMedia,
			localRelay:   bindIP.IsUnspecified(),
		}
	}
	allowedIPs := []net.IP{advertisedIP.To4()}
	for _, advertisedSFUIP := range advertisedSFUIPs {
		allowedIPs = append(allowedIPs, advertisedSFUIP)
	}
	allowAdvertisedPeers := func(_ net.Addr, peerIP net.IP) bool {
		peerIP = peerIP.To4()
		if peerIP == nil {
			return false
		}
		for _, allowed := range allowedIPs {
			if allowed != nil && peerIP.Equal(allowed) {
				return true
			}
		}
		return false
	}

	var packetConn net.PacketConn
	var listener net.Listener
	closeListeners := func() {
		if packetConn != nil {
			_ = packetConn.Close()
		}
		if listener != nil {
			_ = listener.Close()
		}
	}
	packetConfigs := make([]turn.PacketConnConfig, 0, 1)
	if udpAddress != "" {
		if err = validateTURNListenerAddress("ROKAT_SFU_TURN_UDP_ADDR", udpAddress); err != nil {
			return nil, err
		}
		packetConn, err = net.ListenPacket("udp4", udpAddress)
		if err != nil {
			return nil, fmt.Errorf("listen for TURN over UDP: %w", err)
		}
		if err := configureUDPReceiveBuffer(packetConn, sharedUDPReceiveBufferBytes); err != nil {
			log.Printf("TURN listener UDP receive buffer: %v", err)
		}
		packetConfigs = append(packetConfigs, turn.PacketConnConfig{
			PacketConn:            packetConn,
			RelayAddressGenerator: newGenerator(),
			PermissionHandler:     allowAdvertisedPeers,
		})
	}
	listenerConfigs := make([]turn.ListenerConfig, 0, 1)
	if tlsAddress != "" {
		if err = validateTURNListenerAddress("ROKAT_SFU_TURN_TLS_ADDR", tlsAddress); err != nil {
			closeListeners()
			return nil, err
		}
		certFile := strings.TrimSpace(os.Getenv("ROKAT_SFU_TURN_TLS_CERT_FILE"))
		keyFile := strings.TrimSpace(os.Getenv("ROKAT_SFU_TURN_TLS_KEY_FILE"))
		if certFile == "" || keyFile == "" {
			closeListeners()
			return nil, errors.New("TURN TLS requires ROKAT_SFU_TURN_TLS_CERT_FILE and ROKAT_SFU_TURN_TLS_KEY_FILE")
		}
		certificate, certErr := tls.LoadX509KeyPair(certFile, keyFile)
		if certErr != nil {
			closeListeners()
			return nil, fmt.Errorf("load TURN TLS certificate: %w", certErr)
		}
		plainListener, listenErr := net.Listen("tcp4", tlsAddress)
		if listenErr != nil {
			closeListeners()
			return nil, fmt.Errorf("listen for TURN over TLS: %w", listenErr)
		}
		listener = tls.NewListener(plainListener, &tls.Config{
			Certificates: []tls.Certificate{certificate},
			MinVersion:   tls.VersionTLS12,
		})
		listenerConfigs = append(listenerConfigs, turn.ListenerConfig{
			Listener:              listener,
			RelayAddressGenerator: newGenerator(),
			PermissionHandler:     allowAdvertisedPeers,
		})
	}

	server, err := turn.NewServer(turn.ServerConfig{
		Realm: realm,
		AuthHandler: func(attributes *turn.RequestAttributes) (string, []byte, bool) {
			if attributes == nil {
				return "", nil, false
			}
			now := time.Now()
			if !validTURNUsername(attributes.Username, now) && !options.renewals.allows(attributes, now) {
				return "", nil, false
			}
			password := turnPassword(secret, attributes.Username)
			// Pion must match the original username on this allocation. Only quota accounting
			// groups different credentials of the same account.
			return attributes.Username, turn.GenerateAuthKey(attributes.Username, realm, password), true
		},
		QuotaHandler: quota.Allow,
		EventHandler: turn.EventHandler{
			OnAllocationCreated: quota.AllocationCreated,
			OnAllocationDeleted: quota.AllocationDeleted,
		},
		PacketConnConfigs:   packetConfigs,
		ListenerConfigs:     listenerConfigs,
		StrictAddressFamily: true,
	})
	if err != nil {
		closeListeners()
		return nil, fmt.Errorf("start Pion TURN server: %w", err)
	}
	return server, nil
}

type turnAllocationQuota struct {
	mu       sync.Mutex
	active   map[string]int
	pending  map[string]int
	renewals *turnRenewals
}

func quotaAccount(userID string) string {
	if account := turnAccountID(userID); account != "" {
		return account
	}
	return userID
}

func (quota *turnAllocationQuota) Allow(userID, _ string, _ net.Addr) bool {
	userID = quotaAccount(userID)
	if userID == "" {
		return false
	}
	quota.mu.Lock()
	defer quota.mu.Unlock()
	return quota.active[userID]+quota.pending[userID] < turnMaxAllocationsPerAccount
}

func (quota *turnAllocationQuota) reserve(userID string) bool {
	userID = quotaAccount(userID)
	if userID == "" {
		return false
	}
	quota.mu.Lock()
	defer quota.mu.Unlock()
	if quota.active[userID]+quota.pending[userID] >= turnMaxAllocationsPerAccount {
		return false
	}
	quota.pending[userID]++
	return true
}

func (quota *turnAllocationQuota) releasePending(userID string) {
	userID = quotaAccount(userID)
	quota.mu.Lock()
	defer quota.mu.Unlock()
	if quota.pending[userID] <= 1 {
		delete(quota.pending, userID)
		return
	}
	quota.pending[userID]--
	if quota.pending[userID] == 0 {
		delete(quota.pending, userID)
	}
}

func (quota *turnAllocationQuota) AllocationCreated(source, _ net.Addr, _, userID, _ string, relay net.Addr, _ int) {
	if quota.renewals != nil {
		quota.renewals.created(source, userID, relay)
	}
	userID = quotaAccount(userID)
	if userID == "" {
		return
	}
	quota.mu.Lock()
	defer quota.mu.Unlock()
	if quota.pending[userID] > 1 {
		quota.pending[userID]--
	} else {
		delete(quota.pending, userID)
	}
	quota.active[userID]++
}

func (quota *turnAllocationQuota) AllocationDeleted(source, _ net.Addr, _, userID, _ string) {
	if quota.renewals != nil {
		quota.renewals.deleted(source, userID)
	}
	userID = quotaAccount(userID)
	if userID == "" {
		return
	}
	quota.mu.Lock()
	defer quota.mu.Unlock()
	if quota.active[userID] <= 1 {
		delete(quota.active, userID)
		return
	}
	quota.active[userID]--
}

type quotaRelayAddressGenerator struct {
	inner                    turn.RelayAddressGenerator
	quota                    *turnAllocationQuota
	composeMedia             *composeMediaNetwork
	localRelay               bool
	receiveBufferWarningOnce sync.Once
}

func (generator *quotaRelayAddressGenerator) Validate() error {
	return generator.inner.Validate()
}

func (generator *quotaRelayAddressGenerator) AllocatePacketConn(config turn.AllocateListenerConfig) (net.PacketConn, net.Addr, error) {
	if !generator.quota.reserve(config.UserID) {
		return nil, nil, errors.New("TURN per-account allocation quota reached")
	}
	conn, address, err := generator.inner.AllocatePacketConn(config)
	if err != nil {
		generator.quota.releasePending(config.UserID)
		return nil, nil, err
	}
	if err := configureUDPReceiveBuffer(conn, turnRelayUDPReceiveBufferBytes); err != nil {
		generator.receiveBufferWarningOnce.Do(func() {
			log.Printf("TURN relay UDP receive buffer: %v", err)
		})
	}
	if generator.composeMedia != nil && generator.localRelay {
		conn = generator.composeMedia.wrap(conn)
	}
	return conn, address, nil
}

func (generator *quotaRelayAddressGenerator) AllocateListener(config turn.AllocateListenerConfig) (net.Listener, net.Addr, error) {
	if !generator.quota.reserve(config.UserID) {
		return nil, nil, errors.New("TURN per-account allocation quota reached")
	}
	listener, address, err := generator.inner.AllocateListener(config)
	if err != nil {
		generator.quota.releasePending(config.UserID)
	}
	return listener, address, err
}

func (generator *quotaRelayAddressGenerator) AllocateConn(config turn.AllocateConnConfig) (net.Conn, error) {
	return generator.inner.AllocateConn(config)
}

func turnAccountID(username string) string {
	_, _, accountID, ok := parseTURNAccount(username)
	if !ok {
		return ""
	}
	return accountID
}

func validateTURNListenerAddress(name, address string) error {
	_, rawPort, err := net.SplitHostPort(address)
	if err != nil {
		return fmt.Errorf("%s must be an IP:port address", name)
	}
	port, err := strconv.Atoi(rawPort)
	if err != nil || port < 1 || port > 65535 {
		return fmt.Errorf("%s port must be an integer from 1 to 65535", name)
	}
	return nil
}

func readTurnRelayPortRange() (uint16, uint16, error) {
	value := os.Getenv("ROKAT_TURN_RELAY_PORT_RANGE")
	if value == "" {
		return turnDefaultRelayMin, turnDefaultRelayMax, nil
	}
	first, last, found := strings.Cut(value, "-")
	minPort, minErr := strconv.ParseUint(first, 10, 16)
	maxPort, maxErr := strconv.ParseUint(last, 10, 16)
	if !found || minErr != nil || maxErr != nil || first[0] == '0' || last[0] == '0' {
		return 0, 0, errors.New("ROKAT_TURN_RELAY_PORT_RANGE must use FIRST-LAST format")
	}
	return uint16(minPort), uint16(maxPort), nil
}

func validTURNUsername(username string, now time.Time) bool {
	if len(username) < 3 || len(username) > 160 {
		return false
	}
	expiryText, _, _, found := parseTURNAccount(username)
	if !found || expiryText == "" {
		return false
	}
	for _, char := range expiryText {
		if char < '0' || char > '9' {
			return false
		}
	}
	expiry, err := strconv.ParseInt(expiryText, 10, 64)
	if err != nil {
		return false
	}
	expiryTime := time.Unix(expiry, 0)
	return expiryTime.After(now) && !expiryTime.After(now.Add(turnMaxCredentialAge))
}

func parseTURNAccount(username string) (expiryText, purpose, accountID string, ok bool) {
	expiryText, opaqueID, found := strings.Cut(username, ":")
	if found {
		purpose, accountID, found = strings.Cut(opaqueID, "-")
		return expiryText, purpose, accountID, found && purpose == "rtc" && validTURNAccountID(accountID)
	}
	expiryText, opaqueID, found = strings.Cut(username, ".")
	if !found {
		return "", "", "", false
	}
	purpose, accountID, found = strings.Cut(opaqueID, "-")
	return expiryText, purpose, accountID, found && purpose == "file" && validTURNAccountID(accountID)
}

func validTURNAccountID(value string) bool {
	if len(value) != 32 {
		return false
	}
	for _, char := range value {
		if (char < '0' || char > '9') && (char < 'a' || char > 'f') {
			return false
		}
	}
	return true
}

func turnPassword(secret, username string) string {
	mac := hmac.New(sha1.New, []byte(secret))
	_, _ = mac.Write([]byte(username))
	return base64.StdEncoding.EncodeToString(mac.Sum(nil))
}
