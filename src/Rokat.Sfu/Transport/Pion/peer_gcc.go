package main

import (
	"encoding/binary"
	"fmt"
	"time"

	"github.com/pion/interceptor"
	"github.com/pion/interceptor/pkg/nack"
	"github.com/pion/webrtc/v4"
	"rokat-sfu-pion/internal/transportfeedback"
)

func videoCodecPreferences(codecID int32) []webrtc.RTPCodecParameters {
	var capability webrtc.RTPCodecCapability
	var payload, repair webrtc.PayloadType
	if codecID == 2 {
		_, capability = h264ScreenMedia()
		payload, repair = 116, 117
	} else {
		_, capability = sourceMedia(2)
		payload, repair = 45, 46
	}
	return []webrtc.RTPCodecParameters{
		{RTPCodecCapability: capability, PayloadType: payload},
		{RTPCodecCapability: webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeRTX, ClockRate: 90000,
			SDPFmtpLine: fmt.Sprintf("apt=%d", payload)}, PayloadType: repair},
	}
}

const (
	screenFeedbackFreshness  = 6 * time.Second
	screenFeedbackPacketSize = 12
	screenActivityWindow     = 3 * time.Second
)

// newPeerAPI creates an SFU peer transport with per-peer transport feedback.
func newPeerAPI(settings webrtc.SettingEngine, onEstimator func(*transportfeedback.Transport)) (*webrtc.API, error) {
	if err := settings.SetICERenomination(); err != nil {
		return nil, err
	}
	engine := &webrtc.MediaEngine{}
	_, audioCodec := sourceMedia(0)
	_, videoCodec := sourceMedia(2)
	_, h264Codec := h264ScreenMedia()
	for _, codec := range []struct {
		kind    webrtc.RTPCodecType
		value   webrtc.RTPCodecCapability
		payload webrtc.PayloadType
	}{{webrtc.RTPCodecTypeAudio, audioCodec, 111}, {webrtc.RTPCodecTypeVideo, videoCodec, 45},
		{webrtc.RTPCodecTypeVideo, h264Codec, 116}} {
		if err := engine.RegisterCodec(webrtc.RTPCodecParameters{
			RTPCodecCapability: codec.value, PayloadType: codec.payload,
		}, codec.kind); err != nil {
			return nil, err
		}
	}
	if err := engine.RegisterHeaderExtension(
		webrtc.RTPHeaderExtensionCapability{URI: frameMarkingURI}, webrtc.RTPCodecTypeVideo,
	); err != nil {
		return nil, err
	}

	registry := &interceptor.Registry{}
	if err := transportfeedback.RegisterRTX(engine, registry, 45, 46); err != nil {
		return nil, err
	}
	if err := engine.RegisterCodec(webrtc.RTPCodecParameters{RTPCodecCapability: webrtc.RTPCodecCapability{
		MimeType: webrtc.MimeTypeRTX, ClockRate: 90000, SDPFmtpLine: "apt=116",
	}, PayloadType: 117}, webrtc.RTPCodecTypeVideo); err != nil {
		return nil, err
	}
	if onEstimator != nil {
		wire := transportfeedback.New(25_000_000)
		if err := wire.Register(engine, registry); err != nil {
			return nil, err
		}
		onEstimator(wire)
	}
	if err := webrtc.RegisterDefaultInterceptorsWithOptions(engine, registry, webrtc.WithNackGeneratorOptions(
		nack.GeneratorSize(1024), nack.GeneratorInterval(25*time.Millisecond), nack.GeneratorMaxNacksPerPacket(4),
	)); err != nil {
		return nil, err
	}

	return webrtc.NewAPI(webrtc.WithMediaEngine(engine),
		webrtc.WithInterceptorRegistry(registry),
		webrtc.WithSettingEngine(settings)), nil
}

func (value *peer) publishCongestionTargets() {
	lastSample := time.Now()
	ticker := time.NewTicker(time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-ticker.C:
			now := time.Now()
			bytes := value.nonScreenBytes.Swap(0)
			bitrate := int(float64(bytes) * 8 / now.Sub(lastSample).Seconds())
			lastSample = now
			if value.connection.ConnectionState() == webrtc.PeerConnectionStateConnected {
				value.publishCongestionTarget(now, bitrate)
			}
		case <-value.congestionStop:
			return
		}
	}
}

func (value *peer) publishCongestionTarget(now time.Time, nonScreenBitrate int) {

	value.congestionMu.RLock()
	defer value.congestionMu.RUnlock()
	if value.congestion == nil {
		return
	}
	last := value.congestion.LastFeedback()
	if last.IsZero() || now.Sub(last) >= screenFeedbackFreshness {
		return
	}
	var active uint32
	for i := int32(0); i < value.roomSize; i++ {
		sent := value.screenSent[i].Load()
		if i != value.slot && sent > 0 && now.Sub(congestionClockStart).Nanoseconds()-sent <= int64(screenActivityWindow) {
			active |= 1 << uint(i)
		}
	}
	if active == 0 {
		return
	}
	// Notify once per viewer. C# reads all feedback since its previous notification.
	var feedback [screenFeedbackPacketSize]byte
	binary.BigEndian.PutUint32(feedback[:4], uint32(nonScreenBitrate/1000))
	binary.BigEndian.PutUint64(feedback[4:], uint64(last.Add(screenFeedbackFreshness).Sub(congestionClockStart).Nanoseconds()))
	packet := copyReadPacket(feedback[:], len(feedback))
	if packet != nil {
		enqueuePacket(ingressPacket{peerHandle: value.handle, kind: 4 | value.networkEpoch<<8, sourceSlot: int32(active), sourceKind: 2, data: packet, length: len(feedback)})
	}
}
