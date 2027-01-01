package main

import (
	"github.com/pion/interceptor/pkg/jitterbuffer"
	"github.com/pion/rtp"
)

const videoReorderLimit = 64

// videoRTPReorder holds only packets beyond a gap, preserving the no-wait path for contiguous video RTP.
type videoRTPReorder struct {
	started  bool
	expected uint16
	base     uint16
	ordered  *jitterbuffer.PriorityQueue
	pending  map[uint16]ingressPacket
}

func (r *videoRTPReorder) push(seq uint16, packet ingressPacket, emit func(ingressPacket)) bool {
	if !r.started {
		r.started = true
		r.expected = seq
	}
	switch distance := int16(seq - r.expected); {
	case distance < 0:
		// The downstream frame assembler has already advanced past this sequence.
		releaseIngressPacket(packet)
	case distance == 0:
		emit(packet)
		r.expected++
		r.rebaseIfNeeded()
		r.drain(emit)
	default:
		if _, duplicate := r.pending[seq]; duplicate {
			releaseIngressPacket(packet)
			return false
		}
		if r.pending == nil {
			r.pending = make(map[uint16]ingressPacket, videoReorderLimit)
			r.ordered = jitterbuffer.NewQueue()
		}
		if r.ordered.Length() == 0 {
			r.base = r.expected
		}
		r.pending[seq] = packet
		r.ordered.Push(&rtp.Packet{Header: rtp.Header{SequenceNumber: seq}}, seq-r.base)
		if r.ordered.Length() == videoReorderLimit {
			return r.flushGap(emit)
		}
	}
	return false
}

func (r *videoRTPReorder) flushGap(emit func(ingressPacket)) bool {
	if r.ordered == nil || r.ordered.Length() == 0 {
		return false
	}
	nearest, err := r.ordered.Pop()
	if err != nil {
		return false
	}
	candidate, found := r.pending[nearest.SequenceNumber]
	if !found {
		return false
	}
	delete(r.pending, nearest.SequenceNumber)
	emit(candidate)
	r.expected = nearest.SequenceNumber + 1
	r.rebaseIfNeeded()
	r.drain(emit)
	return true
}

func (r *videoRTPReorder) drain(emit func(ingressPacket)) {
	if r.ordered == nil {
		return
	}
	for {
		ordered, err := r.ordered.PopAt(r.expected - r.base)
		if err != nil {
			return
		}
		candidate, found := r.pending[ordered.SequenceNumber]
		if !found {
			continue
		}
		delete(r.pending, ordered.SequenceNumber)
		emit(candidate)
		r.expected = ordered.SequenceNumber + 1
		r.rebaseIfNeeded()
	}
}

// rebaseIfNeeded keeps Pion's queue priorities in ascending modular order.
// The base remains fixed while pending packets exist, so the queue does not
// need rebuilding for every contiguous packet that advances the playout head.
func (r *videoRTPReorder) rebaseIfNeeded() {
	if r.ordered == nil {
		return
	}
	if r.ordered.Length() == 0 {
		r.base = r.expected
		return
	}
	if r.expected-r.base < 1<<15 {
		return
	}
	packets := make([]*rtp.Packet, 0, r.ordered.Length())
	for r.ordered.Length() > 0 {
		packet, err := r.ordered.Pop()
		if err != nil {
			break
		}
		packets = append(packets, packet)
	}
	r.base = r.expected
	for _, packet := range packets {
		r.ordered.Push(packet, packet.SequenceNumber-r.base)
	}
}

func (r *videoRTPReorder) close() {
	for _, packet := range r.pending {
		releaseIngressPacket(packet)
	}
	clear(r.pending)
	if r.ordered != nil {
		r.ordered.Clear()
	}
}
