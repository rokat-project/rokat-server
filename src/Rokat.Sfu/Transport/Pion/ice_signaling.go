package main

/*
#include <stdint.h>
*/
import "C"

import (
	"encoding/json"
	"sync/atomic"
	"unsafe"

	"github.com/pion/webrtc/v4"
)

const maximumICEUpdates = 128

type iceCandidateBuffer struct {
	updates  chan []byte
	complete atomic.Bool
	overflow atomic.Bool
}

type iceCandidateMessage struct {
	Type      string                   `json:"type"`
	Candidate *webrtc.ICECandidateInit `json:"candidate"`
}

func (value *peer) startTrickle() bool {
	stream := &iceCandidateBuffer{updates: make(chan []byte, maximumICEUpdates)}
	if !value.iceCandidates.CompareAndSwap(nil, stream) {
		return false
	}
	value.connection.OnICECandidate(func(local *webrtc.ICECandidate) {
		if stream.complete.Load() {
			return
		}
		message := iceCandidateMessage{Type: "ice-candidate"}
		if local == nil {
			stream.complete.Store(true)
		} else {
			candidate := local.ToJSON()
			message.Candidate = &candidate
		}
		payload, err := json.Marshal(message)
		if err != nil {
			stream.overflow.Store(true)
			return
		}
		select {
		case stream.updates <- payload:
		default:
			stream.overflow.Store(true)
		}
	})
	return true
}

//export sfu_peer_answer_trickle
func sfu_peer_answer_trickle(handle C.int64_t, offer *C.char, answer *C.char, capacity C.int32_t) C.int32_t {
	return writeAnswer(handle, offer, answer, capacity, true)
}

//export sfu_take_ice_candidate
func sfu_take_ice_candidate(handle C.int64_t, buffer *C.uint8_t, capacity C.int32_t) C.int32_t {
	value, ok := currentPeer(int64(handle))
	if !ok || buffer == nil || capacity < 1 {
		return -1
	}
	stream := value.iceCandidates.Load()
	if stream == nil || stream.overflow.Load() {
		return -1
	}
	select {
	case data := <-stream.updates:
		if len(data) > int(capacity) {
			return -1
		}
		copy(unsafe.Slice((*byte)(unsafe.Pointer(buffer)), int(capacity)), data)
		return C.int32_t(len(data))
	default:
		return 0
	}
}

//export sfu_add_ice_candidate
func sfu_add_ice_candidate(handle C.int64_t, buffer *C.uint8_t, length C.int32_t) C.int32_t {
	value, ok := currentPeer(int64(handle))
	if !ok || buffer == nil || length < 1 || length > 4096 || value.iceCandidates.Load() == nil {
		return -1
	}
	var update iceCandidateMessage
	if err := json.Unmarshal(unsafe.Slice((*byte)(unsafe.Pointer(buffer)), int(length)), &update); err != nil ||
		update.Type != "ice-candidate" {
		return -1
	}
	candidate := webrtc.ICECandidateInit{}
	if update.Candidate != nil {
		candidate = *update.Candidate
	}
	if err := value.connection.AddICECandidate(candidate); err != nil {
		return -1
	}
	return 0
}
