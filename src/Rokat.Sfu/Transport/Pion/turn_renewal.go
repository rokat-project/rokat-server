package main

import (
	"net"
	"net/netip"
	"sync"
	"time"

	"github.com/pion/stun/v4"
	"github.com/pion/turn/v5"
	"github.com/pion/webrtc/v4"
)

const (
	turnUnsupported     = -1
	turnRetry           = 0
	turnRenewed         = 1
	turnRenewalLifetime = time.Hour
)

// Each listener serves one address per transport. Pion also checks the complete
// five-tuple and the original username on every authenticated maintenance request.
type turnClient struct {
	network, address, username string
}

type turnBinding struct {
	relay netip.AddrPort
	owner int64
	until time.Time
}

// Only an authenticated allocation can enter this table. Its lifetime is bounded
// by the TURN allocator, including the configured relay port range.
type turnRenewals struct {
	mu       sync.Mutex
	bindings map[turnClient]*turnBinding
}

func newTURNRenewals() *turnRenewals {
	return &turnRenewals{bindings: make(map[turnClient]*turnBinding)}
}

func (r *turnRenewals) created(source net.Addr, username string, relay net.Addr) {
	_, purpose, _, ok := parseTURNAccount(username)
	address, udp := relay.(*net.UDPAddr)
	if !ok || purpose != "rtc" || source == nil || !udp || address == nil {
		return
	}
	key := turnClient{source.Network(), source.String(), username}
	endpoint := address.AddrPort()
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.bindings != nil {
		r.bindings[key] = &turnBinding{relay: netip.AddrPortFrom(endpoint.Addr().Unmap(), endpoint.Port())}
	}
}

func (r *turnRenewals) deleted(source net.Addr, username string) {
	if source == nil {
		return
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	delete(r.bindings, turnClient{source.Network(), source.String(), username})
}

func (r *turnRenewals) stop() {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.bindings = nil
}

func (r *turnRenewals) release(owner int64) {
	r.mu.Lock()
	defer r.mu.Unlock()
	for key, binding := range r.bindings {
		if binding.owner == owner {
			delete(r.bindings, key)
		}
	}
}

// Only established allocations may outlive their initial credential. In
// particular an expired credential can never create another allocation.
func (r *turnRenewals) allows(a *turn.RequestAttributes, now time.Time) bool {
	if r == nil || a == nil || a.SrcAddr == nil || len(a.Username) > 160 {
		return false
	}
	switch a.Method {
	case stun.MethodRefresh, stun.MethodCreatePermission, stun.MethodChannelBind:
	default:
		return false
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	binding := r.bindings[turnClient{a.SrcAddr.Network(), a.SrcAddr.String(), a.Username}]
	return binding != nil && binding.owner > 0 && now.Before(binding.until)
}

func (r *turnRenewals) renew(owner int64, accountID string, relay netip.AddrPort, now time.Time) int {
	r.mu.Lock()
	defer r.mu.Unlock()
	for client, binding := range r.bindings {
		if binding.relay != relay {
			continue
		}
		// A second candidate can become the selected pair just after its
		// initial credential expires. An authenticated, live peer can still
		// extend that existing allocation until Pion actually deletes it.
		if turnAccountID(client.username) != accountID || owner <= 0 ||
			(binding.owner != 0 && binding.owner != owner) {
			return turnRetry
		}
		binding.owner = owner
		binding.until = now.Add(turnRenewalLifetime)
		return turnRenewed
	}
	// A separately hosted TURN server requires an ICE restart.
	return turnUnsupported
}

func renewPeerTURN(handle int64, accountID, relay string) int {
	address, err := netip.ParseAddrPort(relay)
	if err != nil || !address.Addr().Is4() || address.Port() == 0 || !validTURNAccountID(accountID) {
		return turnRetry
	}
	value, ok := currentPeer(handle)
	if !ok || value.connection.ConnectionState() != webrtc.PeerConnectionStateConnected {
		return turnRetry
	}
	// The client cannot choose another allocation on the same account. Require
	// both ends to agree on the active route, even during ICE renomination.
	pair, err := value.connection.SCTP().Transport().ICETransport().GetSelectedCandidatePair()
	if err != nil || pair == nil || pair.Remote == nil ||
		pair.Remote.Address != address.Addr().String() || pair.Remote.Port != address.Port() {
		return turnRetry
	}
	runtime.mu.RLock()
	defer runtime.mu.RUnlock()
	if !runtime.started || runtime.peers[handle] != value {
		return turnRetry
	}
	if runtime.turnServer == nil || runtime.turnRenewals == nil {
		return turnUnsupported
	}
	return runtime.turnRenewals.renew(handle, accountID, address, time.Now())
}
