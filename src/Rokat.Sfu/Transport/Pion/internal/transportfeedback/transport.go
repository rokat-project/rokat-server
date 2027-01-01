// Package transportfeedback records RTP delivery and writes padding requested by the managed controller.
package transportfeedback

import (
	"encoding/binary"
	"fmt"
	"github.com/pion/interceptor"
	"github.com/pion/interceptor/pkg/cc"
	"github.com/pion/rtcp"
	"github.com/pion/rtp"
	"github.com/pion/sdp/v3"
	"github.com/pion/webrtc/v4"
	"sync"
	"sync/atomic"
	"time"
)

const historySize = 8192
const burstDuration = 400 * time.Millisecond

type Sample struct {
	SendFirstUs    int64 `json:"sendFirstUs"`
	SendLastUs     int64 `json:"sendLastUs"`
	ReceiveFirstUs int64 `json:"receiveFirstUs"`
	ReceiveLastUs  int64 `json:"receiveLastUs"`
	DelaySendUs    int64 `json:"delaySendUs"`
	DelayReceiveUs int64 `json:"delayReceiveUs"`
	SentBytes      int   `json:"sentBytes"`
	AckBytes       int   `json:"ackBytes"`
	LostPackets    int   `json:"lostPackets"`
	Packets        int   `json:"packets"`
	ProbeID        int   `json:"probeID"`
	ProbeSentBytes int   `json:"probeSentBytes"`
	ProbeAckBytes  int   `json:"probeAckBytes"`
}
type sentPacket struct {
	size, trial int
	at          int64
	seq         uint16
	padding     bool
}
type stream struct {
	transport *Transport
	writer    interceptor.RTPWriter
	ext       uint8
	rtxSSRC   uint32
	rtxPT     uint8
	rtxMu     sync.Mutex
	nextRTX   uint16
}
type Transport struct {
	mu                     sync.Mutex
	start                  time.Time
	maximum                int
	capacity               atomic.Int64
	sequence               uint16
	history                [historySize]sentPacket
	samples                []Sample
	reference              int64
	haveReference          bool
	feedback               time.Time
	video                  *stream
	videoAt                time.Time
	lastProbe, activeProbe int
	until                  time.Time
	closed                 bool
}

func New(maximumBps int) *Transport {
	t := &Transport{maximum: maximumBps, start: time.Now()}
	t.capacity.Store(int64(maximumBps))
	return t
}
func RegisterRTX(engine *webrtc.MediaEngine, registry *interceptor.Registry, primary, repair webrtc.PayloadType) error {
	registry.Add(feedbackRouteFactory{})
	return engine.RegisterCodec(webrtc.RTPCodecParameters{RTPCodecCapability: webrtc.RTPCodecCapability{
		MimeType: webrtc.MimeTypeRTX, ClockRate: 90000, SDPFmtpLine: fmt.Sprintf("apt=%d", primary)}, PayloadType: repair}, webrtc.RTPCodecTypeVideo)
}
func (t *Transport) Register(engine *webrtc.MediaEngine, registry *interceptor.Registry) error {
	for _, kind := range []webrtc.RTPCodecType{webrtc.RTPCodecTypeAudio, webrtc.RTPCodecTypeVideo} {
		if err := engine.RegisterHeaderExtension(webrtc.RTPHeaderExtensionCapability{URI: sdp.TransportCCURI}, kind); err != nil {
			return err
		}
	}
	// Pion also exposes the managed budget to its NACK retransmission limiter.
	factory, err := cc.NewInterceptor(func() (cc.BandwidthEstimator, error) { return t, nil })
	if err == nil {
		registry.Add(factory)
	}
	return err
}
func (t *Transport) AddStream(info *interceptor.StreamInfo, writer interceptor.RTPWriter) interceptor.RTPWriter {
	for _, ext := range info.RTPHeaderExtensions {
		if ext.URI != sdp.TransportCCURI || ext.ID <= 0 || ext.ID > 255 {
			continue
		}
		s := &stream{transport: t, writer: writer, ext: uint8(ext.ID), rtxSSRC: info.SSRCRetransmission, rtxPT: info.PayloadTypeRetransmission}
		return interceptor.RTPWriterFunc(func(h *rtp.Header, p []byte, a interceptor.Attributes) (int, error) {
			if h == nil {
				return 0, fmt.Errorf("missing RTP header")
			}
			header := h.Clone()
			return s.write(&header, p, a, 0)
		})
	}
	return writer
}

func (s *stream) write(h *rtp.Header, p []byte, a interceptor.Attributes, probe int) (int, error) {
	t := s.transport
	now := time.Now()
	isRTX := s.rtxSSRC != 0 && h.SSRC == s.rtxSSRC
	if isRTX {
		// Repairs and padding share an RTX SSRC and must never reuse an SRTP sequence number.
		s.rtxMu.Lock()
		defer s.rtxMu.Unlock()
		h.SequenceNumber = s.nextRTX
		s.nextRTX++
	}
	var ext [2]byte
	if err := h.SetExtension(s.ext, ext[:]); err != nil {
		return 0, err
	}
	size := h.MarshalSize() + len(p) + int(h.PaddingSize)
	t.mu.Lock()
	trial := 0
	if now.Before(t.until) {
		trial = t.activeProbe
	}
	if t.closed || probe != 0 && (trial != probe || now.Sub(t.feedback) > 2*time.Second) {
		t.mu.Unlock()
		return 0, nil
	}
	seq := t.sequence
	t.sequence++
	t.history[seq%historySize] = sentPacket{
		seq: seq, size: size, trial: trial, padding: probe != 0, at: now.Sub(t.start).Microseconds(),
	}
	if !isRTX && s.rtxSSRC != 0 && s.rtxPT != 0 {
		t.video = s
		t.videoAt = now
	}
	t.mu.Unlock()
	binary.BigEndian.PutUint16(ext[:], seq)
	n, err := s.writer.Write(h, p, a)
	if n <= 0 || err != nil {
		t.mu.Lock()
		if entry := &t.history[seq%historySize]; entry.seq == seq {
			entry.size = 0
		}
		t.mu.Unlock()
	}
	return n, err
}

func (t *Transport) WriteRTCP(packets []rtcp.Packet, _ interceptor.Attributes) error {
	for _, packet := range packets {
		if r, ok := packet.(*rtcp.TransportLayerCC); ok && r.PacketStatusCount > 0 {
			t.consume(r)
		}
	}
	return nil
}

// Join arrival deltas to the original send record once, including reported losses.
// A TWCC report may overlap the start or end of a probe.
func (t *Transport) consume(r *rtcp.TransportLayerCC) {
	t.mu.Lock()
	defer t.mu.Unlock()
	reference := int64(r.ReferenceTime)
	if t.haveReference {
		reference = t.reference + int64(int32((r.ReferenceTime-uint32(t.reference))<<8)>>8)
	}
	arrival := reference * 64000
	seq := r.BaseSequenceNumber
	remaining := int(r.PacketStatusCount)
	delta := 0
	groups := make([]Sample, 0, 3)
	now := time.Now()
	visit := func(symbol uint16) bool {
		if remaining == 0 {
			return true
		}
		ack := symbol == rtcp.TypeTCCPacketReceivedSmallDelta || symbol == rtcp.TypeTCCPacketReceivedLargeDelta
		if ack {
			if delta >= len(r.RecvDeltas) || r.RecvDeltas[delta] == nil {
				return false
			}
			arrival += r.RecvDeltas[delta].Delta
			delta++
		} else if symbol != rtcp.TypeTCCPacketNotReceived {
			return false
		}
		i := seq
		seq++
		remaining--
		entry := &t.history[i%historySize]
		if entry.seq != i || entry.size == 0 || now.Sub(t.start).Microseconds()-entry.at > 6_000_000 {
			return true
		}
		index := 0
		for index < len(groups) && groups[index].ProbeID != entry.trial {
			index++
		}
		if index == len(groups) {
			groups = append(groups, Sample{ProbeID: entry.trial, SendFirstUs: entry.at})
		}
		g := &groups[index]
		g.SendFirstUs = min(g.SendFirstUs, entry.at)
		g.SendLastUs = max(g.SendLastUs, entry.at)
		g.Packets++
		g.SentBytes += entry.size
		if entry.padding {
			g.ProbeSentBytes += entry.size
		}
		if ack {
			if g.AckBytes == 0 {
				g.ReceiveFirstUs = arrival
				g.ReceiveLastUs = arrival
			}
			// Keep send and receive from the same acknowledged packet. Arrival
			// extrema above still describe the whole sample for rate calculations.
			if g.AckBytes == 0 || entry.at > g.DelaySendUs {
				g.DelaySendUs = entry.at
				g.DelayReceiveUs = arrival
			}
			g.ReceiveFirstUs = min(g.ReceiveFirstUs, arrival)
			g.ReceiveLastUs = max(g.ReceiveLastUs, arrival)
			g.AckBytes += entry.size
			if entry.padding {
				g.ProbeAckBytes += entry.size
			}
		} else {
			g.LostPackets++
		}
		entry.size = 0
		return true
	}
	for _, chunk := range r.PacketChunks {
		if remaining == 0 {
			break
		}
		switch c := chunk.(type) {
		case *rtcp.RunLengthChunk:
			for i := 0; i < int(c.RunLength) && remaining > 0; i++ {
				if !visit(c.PacketStatusSymbol) {
					return
				}
			}
		case *rtcp.StatusVectorChunk:
			for _, symbol := range c.SymbolList {
				if !visit(symbol) {
					return
				}
			}
		default:
			return
		}
	}
	if remaining != 0 || delta != len(r.RecvDeltas) || len(groups) == 0 {
		return
	}
	if !t.haveReference || reference > t.reference {
		t.reference = reference
		t.haveReference = true
	}
	t.feedback = now
	t.appendSamples(groups...)
}

// Called with mu held; keep only the observations that fit the managed batch.
func (t *Transport) appendSamples(groups ...Sample) {
	t.samples = append(t.samples, groups...)
	if len(t.samples) > 64 {
		copy(t.samples, t.samples[len(t.samples)-64:])
		t.samples = t.samples[:64]
	}
}

func (t *Transport) Configure(capBps, extraBps, id int) {
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.closed {
		return
	}
	t.capacity.Store(int64(max(300000, min(t.maximum, capBps))))
	if extraBps <= 0 || id <= 0 {
		t.activeProbe = 0
		return
	}
	if id == t.lastProbe {
		return
	}
	now := time.Now()
	if t.video == nil || now.Sub(t.videoAt) > 3*time.Second || now.Sub(t.feedback) > 2*time.Second {
		return
	}
	t.lastProbe = id
	t.activeProbe = id
	t.until = now.Add(burstDuration)
	go t.pad(t.video, id, min(t.maximum, extraBps), t.until)
}
func (t *Transport) pad(s *stream, id, rate int, until time.Time) {
	ticker := time.NewTicker(10 * time.Millisecond)
	defer ticker.Stop()
	var credit int64
	var emitted int
	defer func() {
		t.mu.Lock()
		if t.activeProbe == id && t.until.Equal(until) && !t.closed {
			t.appendSamples(Sample{ProbeID: id, ProbeSentBytes: emitted})
		}
		t.mu.Unlock()
	}()
	previous := time.Now()
	for tick := range ticker.C {
		if !tick.Before(until) {
			return
		}
		// Carry fractional packet credit but never catch up a stalled scheduler in a large burst.
		elapsed := min(tick.Sub(previous), 20*time.Millisecond)
		previous = tick
		credit += int64(rate) * elapsed.Microseconds()
		const packetBytes = 255 + 20 // fixed header, TWCC extension and RTX padding
		for credit >= packetBytes*8_000_000 {
			h := rtp.Header{Version: 2, SSRC: s.rtxSSRC, PayloadType: s.rtxPT, Padding: true, PaddingSize: 255}
			n, err := s.write(&h, nil, nil, id)
			if err != nil || n == 0 {
				return
			}
			emitted += h.MarshalSize() + 255
			credit -= int64(h.MarshalSize()+255) * 8_000_000
		}
	}
}
func (t *Transport) Drain() []Sample {
	t.mu.Lock()
	defer t.mu.Unlock()
	out := t.samples
	t.samples = nil
	return out
}
func (t *Transport) LastFeedback() time.Time { t.mu.Lock(); defer t.mu.Unlock(); return t.feedback }
func (t *Transport) Reset() {
	t.mu.Lock()
	defer t.mu.Unlock()
	clear(t.history[:])
	t.samples = nil
	t.haveReference = false
	t.feedback = time.Time{}
	t.lastProbe = 0
	t.until = time.Time{}
	t.activeProbe = 0
	t.video = nil
	t.capacity.Store(int64(t.maximum))
}
func (t *Transport) GetTargetBitrate() int           { return int(t.capacity.Load()) }
func (t *Transport) OnTargetBitrateChange(func(int)) {}
func (t *Transport) GetStats() map[string]any {
	return map[string]any{"targetBitrate": t.GetTargetBitrate()}
}
func (t *Transport) Close() error {
	t.mu.Lock()
	defer t.mu.Unlock()
	t.activeProbe = 0
	t.closed = true
	return nil
}
