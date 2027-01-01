package main

/*
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
*/
import "C"

import (
	"crypto/rand"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"os"
	"slices"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	"github.com/pion/ice/v4"
	"github.com/pion/rtcp"
	"github.com/pion/rtp"
	"github.com/pion/sdp/v3"
	"github.com/pion/turn/v5"
	"github.com/pion/webrtc/v4"
	"rokat-sfu-pion/internal/transportfeedback"
)

const (
	maxRoomSize      = 32
	maxSources       = 4
	ingressQueueSize = 1024
	maxPacketSize    = 65535
	maxIngressSize   = 1500
	frameMarkingURI  = "urn:ietf:params:rtp-hdrext:framemarking"
	videoReorderWait = 45 * time.Millisecond
)

// expiredIngressPacket is internal to sfu_read_packet_v2; metadataIngressPacket is an ABI result.
const (
	expiredIngressPacket  = -4
	metadataIngressPacket = -3
)

// Activity and feedback timestamps use monotonic nanoseconds relative to this start.
var congestionClockStart = time.Now()

var ingressPacketPool = sync.Pool{
	New: func() any { return new([maxIngressSize]byte) },
}

var ingressTimerPool sync.Pool

type ingressPacket struct {
	peerHandle int64
	kind       int32
	sourceSlot int32
	sourceKind int32
	data       *[maxIngressSize]byte
	length     int
}

type peer struct {
	handle            int64
	roomHandle        int64
	slot              int32
	roomSize          int32
	connection        *webrtc.PeerConnection
	congestionMu      sync.RWMutex
	congestion        *transportfeedback.Transport
	congestionStop    chan struct{}
	networkEpoch      int32
	screenSent        [maxRoomSize]atomic.Int64
	nonScreenBytes    atomic.Uint64
	sourceCount       int32
	outputTracks      map[outputSource]*webrtc.TrackLocalStaticRTP
	cameraSenders     [maxRoomSize]*webrtc.RTPSender
	cameraMarkingID   [maxRoomSize]atomic.Uint32
	inputSources      map[*webrtc.RTPReceiver]inputSource
	inputMu           sync.Mutex
	inputSSRCs        [maxSources][3]webrtc.SSRC
	lastKeyframe      [maxSources][3]time.Time
	iceCandidates     atomic.Pointer[iceCandidateBuffer]
	feedbackSSRC      uint32
	activeScreenCodec atomic.Int32
}

type roomState struct {
	roomSize    int32
	sourceCount int32
	peers       map[int64]struct{}
	creating    map[int64]int32
}

type outputSource struct {
	slot  int32
	kind  int32
	codec int32
}

type inputSource struct {
	kind  int32
	codec int32
}

type runtimeState struct {
	mu            sync.RWMutex
	started       bool
	udpConn       net.PacketConn
	udpMux        *ice.UDPMuxDefault
	turnServer    *turn.Server
	turnRenewals  *turnRenewals
	settingEngine webrtc.SettingEngine
	peers         map[int64]*peer
	packets       chan ingressPacket
	stopChannel   chan struct{}
	nextHandle    int64
	nextRoom      int64
	rooms         map[int64]*roomState
	dropped       atomic.Int64
	activePeers   atomic.Int32
}

// A reader from a stopped runtime must never resolve its old handle to a new peer.
var runtime = runtimeState{nextHandle: 1}

func currentPeer(handle int64) (*peer, bool) {
	runtime.mu.RLock()
	defer runtime.mu.RUnlock()
	value, ok := runtime.peers[handle]
	return value, ok && runtime.started
}

func enqueuePacket(value ingressPacket) {
	runtime.mu.RLock()
	defer runtime.mu.RUnlock()
	if !runtime.started || runtime.peers[value.peerHandle] == nil {
		releaseIngressPacket(value)
		return
	}
	select {
	case runtime.packets <- value:
	default:
		runtime.dropped.Add(1)
		releaseIngressPacket(value)
	}
}

func releaseIngressPacket(value ingressPacket) {
	if value.data != nil {
		ingressPacketPool.Put(value.data)
	}
}

func copyReadPacket(buffer []byte, count int) *[maxIngressSize]byte {
	if count < 1 || count > maxIngressSize {
		return nil
	}
	packet := ingressPacketPool.Get().(*[maxIngressSize]byte)
	copy(packet[:count], buffer[:count])
	return packet
}

func makePeerConnection(value *peer, settings webrtc.SettingEngine) (*webrtc.PeerConnection, error) {
	var onEstimator func(*transportfeedback.Transport)
	if value.sourceCount > 2 {
		onEstimator = func(estimator *transportfeedback.Transport) {
			value.congestionMu.Lock()
			value.congestion = estimator
			value.congestionMu.Unlock()
		}
	}
	api, err := newPeerAPI(settings, onEstimator)
	if err != nil {
		return nil, err
	}
	connection, err := api.NewPeerConnection(webrtc.Configuration{})
	if err != nil {
		return nil, err
	}
	return connection, nil
}

func readPublisherTrack(value *peer, track *webrtc.TrackRemote, sourceKind int32, codec int32,
	frameMarkingID uint8) {
	// The managed ingress pool caps forwarded RTP at maxIngressSize. Drop larger
	// packets while keeping the track reader alive for the next datagram.
	buffer := make([]byte, maxIngressSize)
	var parsed rtp.Packet
	var reorder videoRTPReorder
	defer reorder.close()
	deadlineArmed := false
	for {
		count, _, err := track.Read(buffer)
		if err != nil {
			if errors.Is(err, io.ErrShortBuffer) {
				runtime.dropped.Add(1)
				continue
			}
			var timeout net.Error
			if deadlineArmed && (errors.Is(err, os.ErrDeadlineExceeded) ||
				(errors.As(err, &timeout) && timeout.Timeout())) {
				if reorder.flushGap(enqueuePacket) {
					if sourceKind == 3 {
						requestVideoKeyframe(value.handle, sourceKind, codec)
					} else {
						// Screen gaps do not trigger an immediate PLI. Release the
						// remaining buffered runs at this same deadline so missing
						// sequences cannot keep packets retained indefinitely.
						for reorder.flushGap(enqueuePacket) {
						}
					}
				}
				deadlineArmed = false
				if err = setVideoReorderDeadline(track, &reorder, &deadlineArmed, true); err != nil {
					return
				}
				continue
			}
			return
		}
		if count < 1 {
			continue
		}
		if sourceKind == 2 && value.activeScreenCodec.Load() != codec {
			continue
		}
		kind := int32(1)
		if sourceKind == 2 && codec == 2 {
			kind |= 1 << 25
		}
		if sourceKind == 3 && frameMarkingID != 0 {
			if err := parsed.Unmarshal(buffer[:count]); err == nil {
				marking := parsed.Header.GetExtension(frameMarkingID)
				if (len(marking) == 2 || len(marking) == 3) && marking[0]&7 <= 2 && marking[1] <= 2 {
					kind |= int32(marking[0]) << 8
					kind |= int32(marking[1]) << 16
					kind |= 1 << 24
				}
			}
		}
		packet := copyReadPacket(buffer, count)
		if packet == nil {
			runtime.dropped.Add(1)
			continue
		}
		ingress := ingressPacket{
			peerHandle: value.handle,
			kind:       kind,
			sourceSlot: value.slot,
			sourceKind: sourceKind,
			data:       packet,
			length:     count,
		}
		if !isVideoSource(sourceKind) || count < 12 {
			enqueuePacket(ingress)
			continue
		}
		if reorder.push(binary.BigEndian.Uint16(buffer[2:4]), ingress, enqueuePacket) && sourceKind == 3 {
			requestVideoKeyframe(value.handle, sourceKind, codec)
		}
		if err = setVideoReorderDeadline(track, &reorder, &deadlineArmed, false); err != nil {
			return
		}
	}
}

func setVideoReorderDeadline(track *webrtc.TrackRemote, reorder *videoRTPReorder, armed *bool, elapsed bool) error {
	pending := len(reorder.pending) > 0
	if !elapsed && pending == *armed {
		return nil
	}
	*armed = pending
	if pending {
		return track.SetReadDeadline(time.Now().Add(videoReorderWait))
	}
	return track.SetReadDeadline(time.Time{})
}

func readSubscriberRTCP(value *peer, sender *webrtc.RTPSender, sourceSlot int32, sourceKind int32) {
	var ssrc uint32
	if value.sourceCount > 2 && isVideoSource(sourceKind) {
		// Output tracks keep one encoding for the lifetime of this sender, including ICE restarts.
		if encodings := sender.GetParameters().Encodings; len(encodings) == 1 {
			ssrc = uint32(encodings[0].SSRC)
		}
	}
	// Pion's WebRTC transport demultiplexes incoming datagrams at its 1500-byte receive MTU.
	buffer := make([]byte, maxIngressSize)
	for {
		count, attributes, err := sender.Read(buffer)
		if errors.Is(err, io.ErrShortBuffer) {
			runtime.dropped.Add(1)
			continue
		}
		if err != nil {
			return
		}
		if count < 1 {
			continue
		}
		payload := buffer[:count]
		packetKind := int32(2)
		if ssrc != 0 {
			packets, _ := attributes.GetRTCPPackets(payload)
			packetKind = videoFeedbackKind(packets, ssrc, sourceKind)
		}
		// The room consumes the RTCP event and loss flags encoded in kind.
		enqueuePacket(ingressPacket{
			peerHandle: value.handle,
			kind:       packetKind,
			sourceSlot: sourceSlot,
			sourceKind: sourceKind,
		})
	}
}

func isPayloadlessRTCP(kind int32) bool {
	eventType := kind & 0xff
	return eventType == 2 || eventType == 3
}

func videoFeedbackKind(packets []rtcp.Packet, ssrc uint32, sourceKind int32) int32 {
	kind := int32(2)
	for _, packet := range packets {
		var reports []rtcp.ReceptionReport
		switch message := packet.(type) {
		case *rtcp.PictureLossIndication:
			if message.MediaSSRC == ssrc {
				return 3
			}
		case *rtcp.ReceiverReport:
			reports = message.Reports
		case *rtcp.SenderReport:
			reports = message.Reports
		}
		if sourceKind == 3 {
			for _, block := range reports {
				if block.SSRC == ssrc {
					kind = 2 | int32(block.FractionLost)<<8 | 1<<24
				}
			}
		}
	}
	return kind
}

func isVideoSource(sourceKind int32) bool {
	return sourceKind == 2 || sourceKind == 3
}

func sourceMedia(sourceKind int32) (webrtc.RTPCodecType, webrtc.RTPCodecCapability) {
	if isVideoSource(sourceKind) {
		return webrtc.RTPCodecTypeVideo, webrtc.RTPCodecCapability{
			MimeType:    webrtc.MimeTypeAV1,
			ClockRate:   90000,
			SDPFmtpLine: "profile=0",
			RTCPFeedback: []webrtc.RTCPFeedback{{Type: "nack"}, {Type: "nack", Parameter: "pli"},
				{Type: "goog-remb"}},
		}
	}
	return webrtc.RTPCodecTypeAudio, webrtc.RTPCodecCapability{
		MimeType:    webrtc.MimeTypeOpus,
		ClockRate:   48000,
		Channels:    2,
		SDPFmtpLine: "minptime=10;useinbandfec=1",
	}
}

func h264ScreenMedia() (webrtc.RTPCodecType, webrtc.RTPCodecCapability) {
	return webrtc.RTPCodecTypeVideo, webrtc.RTPCodecCapability{
		MimeType: "video/H264", ClockRate: 90000,
		SDPFmtpLine:  "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e034",
		RTCPFeedback: []webrtc.RTCPFeedback{{Type: "nack"}, {Type: "nack", Parameter: "pli"}, {Type: "goog-remb"}},
	}
}

func createPeerConnection(value *peer, settings webrtc.SettingEngine) error {
	connection, err := makePeerConnection(value, settings)
	if err != nil {
		return err
	}
	value.connection = connection
	value.congestionStop = make(chan struct{})
	value.outputTracks = make(map[outputSource]*webrtc.TrackLocalStaticRTP)
	value.inputSources = make(map[*webrtc.RTPReceiver]inputSource, value.sourceCount+1)
	resetNetwork := func() {
		value.congestionMu.Lock()
		if value.congestion != nil {
			value.networkEpoch++
			value.congestion.Reset()
		}
		value.congestionMu.Unlock()
	}
	connection.SCTP().Transport().ICETransport().OnSelectedCandidatePairChange(func(*webrtc.ICECandidatePair) { resetNetwork() })
	connection.OnICEConnectionStateChange(func(state webrtc.ICEConnectionState) {
		if state == webrtc.ICEConnectionStateDisconnected || state == webrtc.ICEConnectionStateFailed {
			resetNetwork()
		}
	})
	stopCongestion := sync.OnceFunc(func() { close(value.congestionStop) })
	connection.OnConnectionStateChange(func(state webrtc.PeerConnectionState) {
		if state == webrtc.PeerConnectionStateClosed {
			stopCongestion()
		}
	})
	connection.OnTrack(func(track *webrtc.TrackRemote, receiver *webrtc.RTPReceiver) {
		source, ok := value.inputSources[receiver]
		mediaType, codec := sourceMedia(source.kind)
		if source.codec == 2 {
			mediaType, codec = h264ScreenMedia()
		}
		negotiated := track.Codec()
		if !ok || track.Kind() != mediaType || !strings.EqualFold(negotiated.MimeType, codec.MimeType) ||
			negotiated.ClockRate != codec.ClockRate || isVideoSource(source.kind) && source.codec == 1 && !isAV1MainProfile(negotiated.SDPFmtpLine) {
			_ = connection.Close()
			return
		}
		if !value.claimInput(source.kind, source.codec, track.SSRC()) {
			_ = connection.Close()
			return
		}
		frameMarkingID := uint8(0)
		if isVideoSource(source.kind) {
			for _, extension := range receiver.GetParameters().HeaderExtensions {
				if extension.URI == frameMarkingURI && extension.ID > 0 && extension.ID <= 255 {
					frameMarkingID = uint8(extension.ID)
					break
				}
			}
		}
		go readPublisherTrack(value, track, source.kind, source.codec, frameMarkingID)
	})

	// Keep publication m-lines first and in source-kind order. These local
	// recvonly transceivers match the client's sendonly offer sections.
	for sourceKind := int32(0); sourceKind < value.sourceCount; sourceKind++ {
		mediaType, _ := sourceMedia(sourceKind)
		transceiver, transceiverErr := connection.AddTransceiverFromKind(mediaType,
			webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionRecvonly})
		if transceiverErr != nil {
			_ = connection.Close()
			return transceiverErr
		}
		codec := int32(0)
		if isVideoSource(sourceKind) {
			codec = 1
			if err := transceiver.SetCodecPreferences(videoCodecPreferences(1)); err != nil {
				_ = connection.Close()
				return err
			}
		}
		value.inputSources[transceiver.Receiver()] = inputSource{kind: sourceKind, codec: codec}
	}
	for sourceSlot := int32(0); sourceSlot < value.roomSize; sourceSlot++ {
		if sourceSlot == value.slot {
			continue
		}
		for sourceKind := int32(0); sourceKind < value.sourceCount; sourceKind++ {
			_, codec := sourceMedia(sourceKind)
			var trackID string
			switch sourceKind {
			case 1:
				trackID = fmt.Sprintf("screen-audio-%d", sourceSlot)
			case 2:
				trackID = fmt.Sprintf("screen-av1-%d", sourceSlot)
			case 3:
				trackID = fmt.Sprintf("camera-%d", sourceSlot)
			default:
				trackID = fmt.Sprintf("opus-%d", sourceSlot)
			}
			var preferences []webrtc.RTPCodecParameters
			if sourceKind == 2 || sourceKind == 3 {
				preferences = videoCodecPreferences(1)
			}
			codecID := int32(0)
			if sourceKind == 2 {
				codecID = 1
			}
			if err := value.addSubscriberTrack(
				outputSource{slot: sourceSlot, kind: sourceKind, codec: codecID}, codec, trackID, preferences); err != nil {
				return err
			}
		}
	}
	if value.sourceCount > 2 {
		// H.264 m-lines follow the audio and AV1 sections, with the publisher
		// first and one receiver for each other room slot.
		mediaType, codec := h264ScreenMedia()
		h264Publisher, transceiverErr := connection.AddTransceiverFromKind(mediaType,
			webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionRecvonly})
		if transceiverErr != nil {
			_ = connection.Close()
			return transceiverErr
		}
		if err := h264Publisher.SetCodecPreferences(videoCodecPreferences(2)); err != nil {
			_ = connection.Close()
			return err
		}
		value.inputSources[h264Publisher.Receiver()] = inputSource{kind: 2, codec: 2}
		for sourceSlot := int32(0); sourceSlot < value.roomSize; sourceSlot++ {
			if sourceSlot == value.slot {
				continue
			}
			if err := value.addSubscriberTrack(
				outputSource{slot: sourceSlot, kind: 2, codec: 2}, codec,
				fmt.Sprintf("screen-h264-%d", sourceSlot), videoCodecPreferences(2)); err != nil {
				return err
			}
		}
	}
	if value.sourceCount > 2 {
		go value.publishCongestionTargets()
	}
	return nil
}

func (value *peer) addSubscriberTrack(source outputSource, codec webrtc.RTPCodecCapability, trackID string,
	preferences []webrtc.RTPCodecParameters) error {
	track, err := webrtc.NewTrackLocalStaticRTP(codec, trackID, "room")
	if err != nil {
		_ = value.connection.Close()
		return err
	}
	transceiver, err := value.connection.AddTransceiverFromTrack(track,
		webrtc.RTPTransceiverInit{Direction: webrtc.RTPTransceiverDirectionSendonly})
	if err != nil {
		_ = value.connection.Close()
		return err
	}
	if preferences != nil {
		if err = transceiver.SetCodecPreferences(preferences); err != nil {
			_ = value.connection.Close()
			return err
		}
	}
	value.outputTracks[source] = track
	if source.kind == 3 {
		value.cameraSenders[source.slot] = transceiver.Sender()
	}
	go readSubscriberRTCP(value, transceiver.Sender(), source.slot, source.kind)
	return nil
}

func (value *peer) claimInput(sourceKind int32, codec int32, ssrc webrtc.SSRC) bool {
	if ssrc == 0 {
		return false
	}
	value.inputMu.Lock()
	defer value.inputMu.Unlock()
	if value.inputSSRCs[sourceKind][codec] != 0 {
		return false
	}
	for _, codecs := range value.inputSSRCs {
		for _, claimed := range codecs {
			if claimed == ssrc {
				return false
			}
		}
	}
	value.inputSSRCs[sourceKind][codec] = ssrc
	return true
}

func sessionDescription(handle int64, offer string, trickle bool) (string, error) {
	value, ok := currentPeer(handle)
	if !ok {
		return "", errors.New("unknown peer")
	}
	connection := value.connection
	if trickle && !value.startTrickle() {
		return "", errors.New("ICE gathering was already initialized")
	}
	if err := validateOfferLayout(offer, value); err != nil {
		log.Printf("Rejected room SDP layout for slot %d: %v", value.slot, err)
		return "", err
	}
	if err := connection.SetRemoteDescription(webrtc.SessionDescription{
		Type: webrtc.SDPTypeOffer,
		SDP:  offer,
	}); err != nil {
		return "", err
	}
	answer, err := connection.CreateAnswer(nil)
	if err != nil {
		return "", err
	}
	parsedAnswer, err := answer.Unmarshal()
	if err != nil {
		return "", err
	}
	if len(parsedAnswer.MediaDescriptions) != expectedMediaSections(value) {
		return "", errors.New("answer does not contain the expected media sections")
	}
	for index, media := range parsedAnswer.MediaDescriptions {
		sourceKind := sourceKindForSection(index, value)
		if media.MediaName.Media != mediaTypeName(sourceKind) || media.MediaName.Port.Value == 0 ||
			!hasExpectedSectionCodec(media, index, value) {
			return "", fmt.Errorf("answer rejected media section %d", index)
		}
		direction, directionErr := mediaDirection(parsedAnswer, media)
		want := "sendonly"
		if isPublicationSection(index, value) {
			want = "recvonly"
		}
		if directionErr != nil || direction != want {
			return "", fmt.Errorf("answer rejected media section %d direction", index)
		}
	}
	var gathered <-chan struct{}
	if !trickle {
		gathered = webrtc.GatheringCompletePromise(connection)
	}
	if err = connection.SetLocalDescription(answer); err != nil {
		return "", err
	}
	for sourceSlot, sender := range value.cameraSenders {
		var negotiatedID uint32
		if sender == nil {
			value.cameraMarkingID[sourceSlot].Store(negotiatedID)
			continue
		}
		for _, extension := range sender.GetParameters().HeaderExtensions {
			if extension.URI == frameMarkingURI && extension.ID > 0 && extension.ID <= 255 {
				negotiatedID = uint32(extension.ID)
				break
			}
		}
		value.cameraMarkingID[sourceSlot].Store(negotiatedID)
	}
	if !trickle {
		select {
		case <-gathered:
		case <-time.After(15 * time.Second):
			_ = connection.Close()
			return "", errors.New("ICE candidate gathering timed out")
		}
	}
	description := connection.LocalDescription()
	if description == nil {
		return "", errors.New("local answer is unavailable")
	}
	return description.SDP, nil
}

func validateOfferLayout(offer string, value *peer) error {
	description := webrtc.SessionDescription{Type: webrtc.SDPTypeOffer, SDP: offer}
	parsed, err := description.Unmarshal()
	if err != nil {
		return errors.New("invalid SDP syntax")
	}
	expectedSections := expectedMediaSections(value)
	if len(parsed.MediaDescriptions) != expectedSections {
		return fmt.Errorf("offer has %d media sections; expected %d", len(parsed.MediaDescriptions), expectedSections)
	}
	seenMids := make(map[string]struct{}, expectedSections)
	publicationSSRCs := make(map[uint32]struct{}, value.sourceCount)
	for index, media := range parsed.MediaDescriptions {
		sourceKind := sourceKindForSection(index, value)
		if media.MediaName.Media != mediaTypeName(sourceKind) || media.MediaName.Port.Value == 0 ||
			!hasExpectedSectionCodec(media, index, value) {
			return fmt.Errorf("media section %d has wrong type, inactive port, or missing codec", index)
		}
		mid, ok := media.Attribute("mid")
		if !ok || mid == "" {
			return fmt.Errorf("media section %d has no MID", index)
		}
		if _, exists := seenMids[mid]; exists {
			return fmt.Errorf("media section %d has duplicate MID", index)
		}
		seenMids[mid] = struct{}{}
		sources, err := validateSingleStream(media)
		if err != nil {
			return fmt.Errorf("media section %d: %w", index, err)
		}
		if !isPublicationSection(index, value) && sources[1] != 0 {
			return fmt.Errorf("media section %d declares a repair stream on a receiving section", index)
		}
		if isPublicationSection(index, value) {
			for _, ssrc := range sources {
				if ssrc == 0 {
					continue
				}
				if _, duplicate := publicationSSRCs[ssrc]; duplicate {
					return fmt.Errorf("media section %d declares a duplicate publication SSRC", index)
				}
				publicationSSRCs[ssrc] = struct{}{}
			}
		}
		direction, directionErr := mediaDirection(parsed, media)
		if directionErr != nil {
			return fmt.Errorf("media section %d: %w", index, directionErr)
		}
		want := "recvonly"
		if isPublicationSection(index, value) {
			want = "sendonly"
		}
		if direction != want {
			return fmt.Errorf("media section %d direction is %s; expected %s", index, direction, want)
		}
	}
	return nil
}

func sourceKindForSection(index int, value *peer) int32 {
	if value.sourceCount > 2 && index >= int(value.roomSize*value.sourceCount) {
		return 2
	}
	return int32(index % int(value.sourceCount))
}

func expectedMediaSections(value *peer) int {
	sections := value.roomSize * value.sourceCount
	if value.sourceCount > 2 {
		sections += value.roomSize
	}
	return int(sections)
}

func isPublicationSection(index int, value *peer) bool {
	return index < int(value.sourceCount) || index == int(value.roomSize*value.sourceCount)
}

func hasExpectedSectionCodec(media *sdp.MediaDescription, index int, value *peer) bool {
	if value.sourceCount > 2 && index >= int(value.roomSize*value.sourceCount) {
		return hasH264MainPayload(media)
	}
	return hasSourceCodec(media, sourceKindForSection(index, value))
}

func mediaTypeName(sourceKind int32) string {
	if isVideoSource(sourceKind) {
		return "video"
	}
	return "audio"
}

func hasSourceCodec(media *sdp.MediaDescription, sourceKind int32) bool {
	_, codec := sourceMedia(sourceKind)
	_, codecName, _ := strings.Cut(codec.MimeType, "/")
	found := false
	for _, attribute := range media.Attributes {
		if attribute.Key != "rtpmap" {
			continue
		}
		fields := strings.Fields(attribute.Value)
		if len(fields) != 2 || !slices.Contains(media.MediaName.Formats, fields[0]) {
			continue
		}
		parts := strings.Split(fields[1], "/")
		if len(parts) < 2 || !strings.EqualFold(parts[0], codecName) {
			continue
		}
		clockRate, err := strconv.Atoi(parts[1])
		if err != nil || clockRate != int(codec.ClockRate) {
			continue
		}
		if isVideoSource(sourceKind) && !hasAV1MainPayload(media, fields[0]) {
			return false
		}
		found = true
	}

	return found
}

func hasH264MainPayload(media *sdp.MediaDescription) bool {
	found := false
	for _, attribute := range media.Attributes {
		if attribute.Key != "rtpmap" {
			continue
		}
		fields := strings.Fields(attribute.Value)
		if len(fields) != 2 || !slices.Contains(media.MediaName.Formats, fields[0]) ||
			!strings.EqualFold(fields[1], "H264/90000") {
			continue
		}
		validPayload := false
		for _, fmtp := range media.Attributes {
			if fmtp.Key != "fmtp" {
				continue
			}
			values := strings.Fields(fmtp.Value)
			if len(values) == 0 || values[0] != fields[0] {
				continue
			}
			parameters := make(map[string]string, 3)
			for _, option := range strings.Split(strings.Join(values[1:], " "), ";") {
				key, value, hasValue := strings.Cut(strings.TrimSpace(option), "=")
				if hasValue {
					parameters[strings.ToLower(strings.TrimSpace(key))] = strings.ToLower(strings.TrimSpace(value))
				}
			}
			validPayload = parameters["level-asymmetry-allowed"] == "1" &&
				parameters["packetization-mode"] == "1" && parameters["profile-level-id"] == "42e034"
			if validPayload {
				break
			}
		}
		found = found || validPayload
	}
	return found
}

// hasAV1MainPayload checks the profile attached to the listed AV1 payload type.
func hasAV1MainPayload(media *sdp.MediaDescription, payloadType string) bool {
	for _, attribute := range media.Attributes {
		if attribute.Key != "fmtp" {
			continue
		}
		fields := strings.Fields(attribute.Value)
		if len(fields) == 0 || fields[0] != payloadType {
			continue
		}
		if !isAV1MainProfile(strings.Join(fields[1:], " ")) {
			return false
		}
	}
	return true
}

// An omitted AV1 profile means Main. The SFU has no transcoder, so every peer
// must negotiate this profile for the same forwarded stream.
func isAV1MainProfile(fmtp string) bool {
	for _, option := range strings.Split(fmtp, ";") {
		key, value, hasValue := strings.Cut(option, "=")
		if strings.EqualFold(strings.TrimSpace(key), "profile") &&
			(!hasValue || strings.TrimSpace(value) != "0") {
			return false
		}
	}
	return true
}

// A video's FID pair describes the same encoded track and its RTX repair stream.
func validateSingleStream(media *sdp.MediaDescription) ([2]uint32, error) {
	var flow [2]uint32
	declared := make(map[uint32]bool, 2)
	parse := func(raw string) (uint32, error) {
		n, err := strconv.ParseUint(raw, 10, 32)
		if err != nil || n == 0 {
			return 0, errors.New("invalid SSRC")
		}
		return uint32(n), nil
	}
	for _, attr := range media.Attributes {
		switch attr.Key {
		case "rid", "simulcast":
			return flow, fmt.Errorf("%s publications are unsupported", attr.Key)
		case "ssrc-group":
			// Match Pion's Unified Plan grammar so both sides recognize exactly the same repair stream.
			fields := strings.Split(attr.Value, " ")
			if len(fields) != 3 || fields[0] != sdp.SemanticTokenFlowIdentification ||
				flow[0] != 0 || media.MediaName.Media != "video" || !hasVideoRepairCodec(media) {
				return flow, errors.New("unsupported SSRC group")
			}
			primary, err := parse(fields[1])
			if err != nil {
				return flow, err
			}
			repair, err := parse(fields[2])
			if err != nil {
				return flow, err
			}
			if primary == repair {
				return flow, errors.New("RTX and primary SSRC must differ")
			}
			flow = [2]uint32{primary, repair}
		case "ssrc":
			fields := strings.Split(attr.Value, " ")
			if len(fields) == 0 {
				return flow, errors.New("missing SSRC")
			}
			ssrc, err := parse(fields[0])
			if err != nil {
				return flow, err
			}
			declared[ssrc] = true
			if len(declared) > 2 {
				return flow, errors.New("multiple primary SSRCs are unsupported")
			}
		}
	}
	if flow[1] != 0 {
		if len(declared) != 2 || !declared[flow[0]] || !declared[flow[1]] {
			return flow, errors.New("declared SSRCs do not match the RTX group")
		}
	} else {
		if len(declared) > 1 {
			return flow, errors.New("multiple primary SSRCs are unsupported")
		}
		for primary := range declared {
			flow[0] = primary
		}
	}
	return flow, nil
}

func hasVideoRepairCodec(media *sdp.MediaDescription) bool {
	codecs := make(map[string]string)
	for _, attr := range media.Attributes {
		fields := strings.Split(attr.Value, " ")
		if attr.Key == "rtpmap" && len(fields) == 2 && slices.Contains(media.MediaName.Formats, fields[0]) {
			codecs[fields[0]] = strings.ToLower(fields[1])
		}
	}
	for _, attr := range media.Attributes {
		if attr.Key != "fmtp" {
			continue
		}
		pt, params, ok := strings.Cut(attr.Value, " ")
		if !ok || codecs[pt] != "rtx/90000" {
			continue
		}
		// The Pion sender looks up RTX with an exact apt=<decimal payload type> match.
		value, ok := strings.CutPrefix(params, "apt=")
		primary, err := strconv.ParseUint(value, 10, 7)
		if ok && err == nil && value == strconv.FormatUint(primary, 10) &&
			((codecs[value] == "av1/90000" && hasAV1MainPayload(media, value)) ||
				(codecs[value] == "h264/90000" && hasH264MainPayload(media))) {
			return true
		}
	}
	return false
}

func mediaDirection(session *sdp.SessionDescription, media *sdp.MediaDescription) (string, error) {
	validDirections := map[string]struct{}{
		"sendrecv": {}, "sendonly": {}, "recvonly": {}, "inactive": {},
	}
	var direction string
	for _, attribute := range media.Attributes {
		if _, ok := validDirections[attribute.Key]; ok {
			if direction != "" {
				return "", errors.New("multiple direction attributes")
			}
			direction = attribute.Key
		}
	}
	if direction != "" {
		return direction, nil
	}
	for _, attribute := range session.Attributes {
		if _, ok := validDirections[attribute.Key]; ok {
			if direction != "" {
				return "", errors.New("multiple session direction attributes")
			}
			direction = attribute.Key
		}
	}
	if direction == "" {
		return "sendrecv", nil
	}
	return direction, nil
}

//export sfu_start
func sfu_start(udpPort C.int32_t) C.int32_t {
	runtime.mu.Lock()
	defer runtime.mu.Unlock()
	if runtime.started || udpPort < 1 || udpPort > 65535 {
		return -1
	}
	if lanDebugConfigured() {
		if _, ok := parseLANDebugCIDR(lanDebugConfiguration); !ok {
			log.Printf("%s is invalid", lanDebugCIDRSetting)
			return -1
		}
	}
	packetConn, err := net.ListenPacket("udp4", fmt.Sprintf("0.0.0.0:%d", int32(udpPort)))
	if err != nil {
		return -1
	}
	if err := configureUDPReceiveBuffer(packetConn, sharedUDPReceiveBufferBytes); err != nil {
		log.Printf("SFU UDP receive buffer: %v", err)
	}
	settingEngine := webrtc.SettingEngine{}
	settingEngine.SetReceiveMTU(maxIngressSize)
	settingEngine.SetRemoteIPFilter(isAllowedMediaIP)
	settingEngine.SetICEMulticastDNSMode(ice.MulticastDNSModeDisabled)
	// Accept reordered retransmissions throughout the same window used for NACK.
	settingEngine.SetSRTPReplayProtectionWindow(1024)
	advertisedIPs, err := advertisedSFUIPs()
	if err != nil {
		_ = packetConn.Close()
		return -1
	}
	var composeMedia *composeMediaNetwork
	if os.Getenv("ROKAT_SFU_COMPOSE") == "1" && len(advertisedIPs) == 1 {
		composeMedia = newComposeMediaNetwork(advertisedIPs[0])
	}
	if composeMedia != nil {
		packetConn = composeMedia.wrap(packetConn)
	}
	if len(advertisedIPs) > 0 {
		parsedIPs := make([]string, len(advertisedIPs))
		for index, ip := range advertisedIPs {
			parsedIPs[index] = ip.String()
		}
		if err = settingEngine.SetICEAddressRewriteRules(webrtc.ICEAddressRewriteRule{
			External: parsedIPs, AsCandidateType: webrtc.ICECandidateTypeHost, Mode: webrtc.ICEAddressRewriteReplace,
		}); err != nil {
			_ = packetConn.Close()
			return -1
		}
	} else {
		// Without an advertised mapping, only public interfaces may be announced.
		settingEngine.SetIPFilter(isAllowedMediaIP)
	}
	udpMux := ice.NewUDPMuxDefault(ice.UDPMuxParams{UDPConn: packetConn})
	settingEngine.SetICEUDPMux(udpMux)
	renewals := newTURNRenewals()
	turnServer, err := startTURNFromEnvironment(composeMedia, renewals)
	if err != nil {
		_ = udpMux.Close()
		_ = packetConn.Close()
		return -1
	}
	runtime.udpConn = packetConn
	runtime.udpMux = udpMux
	runtime.turnServer = turnServer
	runtime.turnRenewals = renewals
	runtime.settingEngine = settingEngine
	runtime.peers = make(map[int64]*peer)
	runtime.packets = make(chan ingressPacket, ingressQueueSize)
	runtime.stopChannel = make(chan struct{})
	runtime.nextRoom = 1
	runtime.rooms = map[int64]*roomState{0: {peers: make(map[int64]struct{})}}
	runtime.dropped.Store(0)
	runtime.activePeers.Store(0)
	runtime.started = true
	return 0
}

//export sfu_peer_create_v2
func sfu_peer_create_v2(slot C.int32_t, roomSize C.int32_t, sourceCount C.int32_t) C.int64_t {
	return sfu_peer_create_in_room(0, slot, roomSize, sourceCount)
}

//export sfu_room_create
func sfu_room_create() C.int64_t {
	runtime.mu.Lock()
	defer runtime.mu.Unlock()
	if !runtime.started {
		return -1
	}
	handle := runtime.nextRoom
	runtime.nextRoom++
	runtime.rooms[handle] = &roomState{peers: make(map[int64]struct{})}
	return C.int64_t(handle)
}

//export sfu_room_close
func sfu_room_close(roomHandle C.int64_t) C.int32_t {
	runtime.mu.Lock()
	defer runtime.mu.Unlock()
	if !runtime.started || roomHandle == 0 {
		return -1
	}
	room, ok := runtime.rooms[int64(roomHandle)]
	if !ok {
		return -1
	}
	if len(room.peers) != 0 || len(room.creating) != 0 {
		return -1
	}
	delete(runtime.rooms, int64(roomHandle))
	return 0
}

//export sfu_peer_create_in_room
func sfu_peer_create_in_room(roomHandle C.int64_t, slot C.int32_t, roomSize C.int32_t, sourceCount C.int32_t) C.int64_t {
	return C.int64_t(createPeerInRoom(int64(roomHandle), int32(slot), int32(roomSize), int32(sourceCount), createPeerConnection))
}

// Reserve the slot before building the connection, leaving the RTP registry available
// while Pion creates transceivers. A stopped runtime cannot publish the resulting peer.
func createPeerInRoom(roomHandle int64, slot, roomSize, sourceCount int32, create func(*peer, webrtc.SettingEngine) error) int64 {
	runtime.mu.Lock()
	if !runtime.started || roomSize < 2 || roomSize > maxRoomSize || slot < 0 || slot >= roomSize || sourceCount < 1 || sourceCount > maxSources {
		runtime.mu.Unlock()
		return -1
	}
	room, ok := runtime.rooms[roomHandle]
	if !ok || (room.roomSize != 0 && room.roomSize != roomSize) ||
		(room.sourceCount != 0 && room.sourceCount != sourceCount) {
		runtime.mu.Unlock()
		return -1
	}
	for peerHandle := range room.peers {
		if value := runtime.peers[peerHandle]; value != nil && value.slot == slot {
			runtime.mu.Unlock()
			return -1
		}
	}
	for _, reserved := range room.creating {
		if reserved == slot {
			runtime.mu.Unlock()
			return -1
		}
	}
	if runtime.nextHandle <= 0 {
		runtime.mu.Unlock()
		return -1
	}
	handle := runtime.nextHandle
	runtime.nextHandle++
	if room.creating == nil {
		room.creating = make(map[int64]int32)
	}
	room.creating[handle] = slot
	room.roomSize, room.sourceCount = roomSize, sourceCount
	settings := runtime.settingEngine
	runtime.mu.Unlock()

	value := &peer{handle: handle, roomHandle: roomHandle, slot: slot, roomSize: roomSize, sourceCount: sourceCount}
	var feedbackSeed [4]byte
	_, err := rand.Read(feedbackSeed[:])
	if err == nil {
		value.feedbackSSRC = binary.BigEndian.Uint32(feedbackSeed[:])
		if value.feedbackSSRC == 0 {
			value.feedbackSSRC = 1
		}
		err = create(value, settings)
	}
	runtime.mu.Lock()
	// The same numeric room handle may exist again after a stop/start.
	current := runtime.started && runtime.rooms[roomHandle] == room
	delete(room.creating, handle)
	if err != nil || !current {
		if len(room.peers) == 0 && len(room.creating) == 0 {
			room.roomSize, room.sourceCount = 0, 0
		}
		runtime.mu.Unlock()
		if err == nil && value.connection != nil {
			_ = value.connection.Close()
		}
		return -2
	}
	value.activeScreenCodec.Store(1)
	room.peers[handle] = struct{}{}
	runtime.peers[handle] = value
	runtime.activePeers.Add(1)
	runtime.mu.Unlock()
	return handle
}

//export sfu_peer_answer
func sfu_peer_answer(handle C.int64_t, offer *C.char, answer *C.char, capacity C.int32_t) C.int32_t {
	return writeAnswer(handle, offer, answer, capacity, false)
}

func writeAnswer(handle C.int64_t, offer *C.char, answer *C.char, capacity C.int32_t, trickle bool) C.int32_t {
	if offer == nil || answer == nil || capacity < 1 {
		return -1
	}
	sdp, err := sessionDescription(int64(handle), C.GoString(offer), trickle)
	if err != nil || len(sdp)+1 > int(capacity) {
		return -1
	}
	bytes := []byte(sdp)
	copy(unsafe.Slice((*byte)(unsafe.Pointer(answer)), int(capacity)), bytes)
	unsafe.Slice((*byte)(unsafe.Pointer(answer)), len(bytes)+1)[len(bytes)] = 0
	return C.int32_t(len(bytes))
}

// sfu_read_packet_v2 returns -3 for metadata-only RTCP events with the output fields populated and no packet bytes.
//
//export sfu_read_packet_v2
func sfu_read_packet_v2(handleOut *C.int64_t, kindOut *C.int32_t, sourceOut *C.int32_t, sourceKindOut *C.int32_t,
	buffer *C.uint8_t, capacity C.int32_t, timeoutMs C.int32_t) C.int32_t {
	if handleOut == nil || kindOut == nil || sourceOut == nil || sourceKindOut == nil || buffer == nil || capacity < 1 || timeoutMs < 0 {
		return -1
	}
	runtime.mu.RLock()
	if !runtime.started {
		runtime.mu.RUnlock()
		return -1
	}
	packets := runtime.packets
	stopChannel := runtime.stopChannel
	runtime.mu.RUnlock()
	if timeoutMs == 0 {
		for {
			select {
			case value := <-packets:
				if _, ok := currentPeer(value.peerHandle); !ok {
					releaseIngressPacket(value)
					continue
				}
				length := copyIngressPacket(value, handleOut, kindOut, sourceOut, sourceKindOut, buffer, capacity)
				if length == expiredIngressPacket {
					continue
				}
				return length
			default:
				return 0
			}
		}
	}
	timer := acquireIngressTimer(time.Duration(timeoutMs) * time.Millisecond)
	defer releaseIngressTimer(timer)
	for {
		select {
		case value := <-packets:
			if _, ok := currentPeer(value.peerHandle); !ok {
				releaseIngressPacket(value)
				continue
			}
			length := copyIngressPacket(value, handleOut, kindOut, sourceOut, sourceKindOut, buffer, capacity)
			if length == expiredIngressPacket {
				continue
			}
			return length
		case <-timer.C:
			return 0
		case <-stopChannel:
			return -1
		}
	}
}

func acquireIngressTimer(timeout time.Duration) *time.Timer {
	if value := ingressTimerPool.Get(); value != nil {
		timer := value.(*time.Timer)
		stopAndDrainTimer(timer)
		timer.Reset(timeout)
		return timer
	}
	return time.NewTimer(timeout)
}

func releaseIngressTimer(timer *time.Timer) {
	stopAndDrainTimer(timer)
	ingressTimerPool.Put(timer)
}

func stopAndDrainTimer(timer *time.Timer) {
	if !timer.Stop() {
		select {
		case <-timer.C:
		default:
		}
	}
}

func copyIngressPacket(value ingressPacket, handleOut *C.int64_t, kindOut *C.int32_t,
	sourceOut *C.int32_t, sourceKindOut *C.int32_t, buffer *C.uint8_t, capacity C.int32_t) C.int32_t {
	defer releaseIngressPacket(value)
	metadataRTCP := isPayloadlessRTCP(value.kind)
	if value.kind&0xff == 4 && value.sourceKind == 2 {
		if value.length != screenFeedbackPacketSize || value.data == nil ||
			!updateScreenFeedbackValidity(value.data[:value.length], time.Since(congestionClockStart).Nanoseconds()) {
			return expiredIngressPacket
		}
	}
	if !metadataRTCP && (value.data == nil || value.length > int(capacity)) {
		runtime.dropped.Add(1)
		return -2
	}
	if !metadataRTCP {
		C.memcpy(unsafe.Pointer(buffer), unsafe.Pointer(value.data), C.size_t(value.length))
	}
	*handleOut = C.int64_t(value.peerHandle)
	*kindOut = C.int32_t(value.kind)
	*sourceOut = C.int32_t(value.sourceSlot)
	*sourceKindOut = C.int32_t(value.sourceKind)
	if metadataRTCP {
		return metadataIngressPacket
	}
	return C.int32_t(value.length)
}

func updateScreenFeedbackValidity(packet []byte, nowNanoseconds int64) bool {
	if len(packet) != screenFeedbackPacketSize {
		return false
	}
	expiresAt := int64(binary.BigEndian.Uint64(packet[4:]))
	remaining := expiresAt - nowNanoseconds
	if remaining <= 0 {
		return false
	}
	// Replace the captured process-relative deadline with a duration for the managed reader.
	binary.BigEndian.PutUint64(packet[4:], uint64(remaining))
	return true
}

//export sfu_write_rtp_v4
func sfu_write_rtp_v4(handle C.int64_t, sourceSlot C.int32_t, sourceKind C.int32_t, screenCodec C.int32_t,
	sequence C.int32_t, marker C.int32_t,
	frameMarkFirst C.int32_t, frameMarkSecond C.int32_t, buffer *C.uint8_t, length C.int32_t) C.int32_t {
	if buffer == nil || length < 1 || length > maxPacketSize ||
		sequence < -1 || sequence > 65535 || marker < -1 || marker > 1 {
		return -1
	}
	value, ok := currentPeer(int64(handle))
	if !ok || sourceSlot < 0 || sourceSlot >= C.int32_t(value.roomSize) || value.slot == int32(sourceSlot) {
		return -1
	}
	if sourceKind < 0 || sourceKind >= C.int32_t(value.sourceCount) {
		return -1
	}
	if screenCodec < 1 || screenCodec > 2 {
		return -1
	}
	codec := int32(screenCodec)
	if sourceKind != 2 {
		codec = 0
	}
	track := value.outputTracks[outputSource{slot: int32(sourceSlot), kind: int32(sourceKind), codec: codec}]
	if track == nil {
		return -1
	}
	var packet rtp.Packet
	data := unsafe.Slice((*byte)(unsafe.Pointer(buffer)), int(length))
	if err := parseOutboundRtp(data, &packet, int32(sequence), int32(marker)); err != nil {
		return -1
	}
	// Header extensions describe the publisher's transport hop. Let the
	// subscriber's Pion interceptors add extensions for the outbound hop.
	if int32(sourceKind) == 3 && frameMarkFirst >= 0 && frameMarkSecond >= 0 {
		if err := rewriteOutboundHeaderExtensions(&packet, int32(sourceKind),
			uint8(value.cameraMarkingID[sourceSlot].Load()), int32(frameMarkFirst), int32(frameMarkSecond)); err != nil {
			return -1
		}
	} else {
		packet.Header.Extension = false
		packet.Header.ExtensionProfile = 0
		packet.Header.Extensions = nil
	}
	if err := track.WriteRTP(&packet); err != nil {
		return -2
	}
	if int32(sourceKind) == 2 {
		value.screenSent[sourceSlot].Store(time.Since(congestionClockStart).Nanoseconds())
	} else if value.sourceCount > 2 {
		// The current hop adds an eight-byte TWCC header extension to these packets.
		const twccHeaderBytes = 8
		value.nonScreenBytes.Add(uint64(packet.Header.MarshalSize() + twccHeaderBytes + len(packet.Payload)))
	}
	return 0
}

// parseOutboundRtp applies per-subscriber header overrides without writing to the shared data.
func parseOutboundRtp(data []byte, packet *rtp.Packet, sequence, marker int32) error {
	if !tryParseFixedOutboundRtp(data, packet) {
		if err := packet.Unmarshal(data); err != nil {
			return err
		}
	}
	if sequence >= 0 {
		packet.SequenceNumber = uint16(sequence)
	}
	if marker >= 0 {
		packet.Marker = marker == 1
	}
	return nil
}

// rewriteOutboundHeaderExtensions removes publisher-hop metadata and restores only
// camera frame marking using the ID negotiated for this subscriber's send track.
func rewriteOutboundHeaderExtensions(packet *rtp.Packet, sourceKind int32, extensionID uint8, first, second int32) error {
	packet.Header.Extension = false
	packet.Header.ExtensionProfile = 0
	packet.Header.Extensions = nil
	if sourceKind != 3 || extensionID == 0 || first < 0 || first > 255 || second < 0 || second > 255 {
		return nil
	}
	if extensionID > 14 {
		packet.Header.Extension = true
		packet.Header.ExtensionProfile = rtp.ExtensionProfileTwoByte
	}
	return packet.Header.SetExtension(extensionID, []byte{byte(first), byte(second)})
}

// tryParseFixedOutboundRtp fills an empty packet for RTP v2 without CSRCs, extensions or padding.
func tryParseFixedOutboundRtp(data []byte, packet *rtp.Packet) bool {
	if len(data) < 12 || data[0] != 0x80 {
		return false
	}
	packet.Version = 2
	packet.Marker = data[1]&0x80 != 0
	packet.PayloadType = data[1] & 0x7f
	packet.SequenceNumber = binary.BigEndian.Uint16(data[2:4])
	packet.Timestamp = binary.BigEndian.Uint32(data[4:8])
	packet.SSRC = binary.BigEndian.Uint32(data[8:12])
	packet.Payload = data[12:]
	return true
}

//export sfu_request_video_keyframe
func sfu_request_video_keyframe(handle C.int64_t, sourceKind C.int32_t, codec C.int32_t) C.int32_t {
	return requestVideoKeyframe(int64(handle), int32(sourceKind), int32(codec))
}

func requestVideoKeyframe(handle int64, sourceKind int32, codec int32) C.int32_t {
	value, ok := currentPeer(handle)
	if !ok || !isVideoSource(sourceKind) || sourceKind >= value.sourceCount ||
		value.connection.ConnectionState() != webrtc.PeerConnectionStateConnected {
		return 0
	}
	if codec < 1 || codec > 2 || sourceKind == 3 && codec != 1 {
		return 0
	}
	value.inputMu.Lock()
	ssrc := value.inputSSRCs[sourceKind][codec]
	now := time.Now()
	if ssrc == 0 || (!value.lastKeyframe[sourceKind][codec].IsZero() &&
		now.Sub(value.lastKeyframe[sourceKind][codec]) < 250*time.Millisecond) {
		value.inputMu.Unlock()
		return 0
	}
	value.lastKeyframe[sourceKind][codec] = now
	value.inputMu.Unlock()

	if err := value.connection.WriteRTCP([]rtcp.Packet{&rtcp.PictureLossIndication{MediaSSRC: uint32(ssrc)}}); err != nil {
		return -1
	}
	return 1
}

//export sfu_set_screen_codec
func sfu_set_screen_codec(handle C.int64_t, codec C.int32_t) C.int32_t {
	value, ok := currentPeer(int64(handle))
	if !ok || value.sourceCount <= 2 || codec < 1 || codec > 2 {
		return -1
	}
	value.activeScreenCodec.Store(int32(codec))
	return 0
}

//export sfu_set_screen_target_bitrate
func sfu_set_screen_target_bitrate(handle C.int64_t, codec C.int32_t, bitrateKbps C.int32_t) C.int32_t {
	value, ok := currentPeer(int64(handle))
	if !ok || value.sourceCount <= 2 || codec < 1 || codec > 2 || bitrateKbps < 1 || bitrateKbps > 25000 ||
		value.connection.ConnectionState() != webrtc.PeerConnectionStateConnected {
		return 0
	}
	value.inputMu.Lock()
	ssrc := value.inputSSRCs[2][codec]
	value.inputMu.Unlock()
	if ssrc == 0 {
		return 0
	}
	feedback := &rtcp.ReceiverEstimatedMaximumBitrate{
		SenderSSRC: value.feedbackSSRC,
		Bitrate:    float32(bitrateKbps) * 1000,
		SSRCs:      []uint32{uint32(ssrc)},
	}
	if err := value.connection.WriteRTCP([]rtcp.Packet{feedback}); err != nil {
		return -1
	}
	return 1
}

//export sfu_renew_turn
func sfu_renew_turn(handle C.int64_t, accountID, relay *C.char) C.int32_t {
	if accountID == nil || relay == nil {
		return turnRetry
	}
	return C.int32_t(renewPeerTURN(int64(handle), C.GoString(accountID), C.GoString(relay)))
}

//export sfu_peer_state
func sfu_peer_state(handle C.int64_t) C.int32_t {
	value, ok := currentPeer(int64(handle))
	if !ok || value.connection.SignalingState() == webrtc.SignalingStateClosed {
		return 4
	}
	// Pion dispatches peer connection callbacks asynchronously. Read the current state
	// before the caller decides whether an ICE recovery window or immediate release applies.
	switch value.connection.ConnectionState() {
	case webrtc.PeerConnectionStateConnected:
		return 2
	case webrtc.PeerConnectionStateDisconnected:
		return 3
	case webrtc.PeerConnectionStateFailed:
		if value.connection.SCTP().Transport().State() == webrtc.DTLSTransportStateFailed {
			return 4
		}
		return 3
	case webrtc.PeerConnectionStateClosed:
		return 4
	default:
		return 1
	}
}

//export sfu_peer_close
func sfu_peer_close(handle C.int64_t) C.int32_t {
	runtime.mu.Lock()
	if !runtime.started {
		runtime.mu.Unlock()
		return -1
	}
	value, ok := runtime.peers[int64(handle)]
	if !ok {
		runtime.mu.Unlock()
		return -1
	}
	delete(runtime.peers, int64(handle))
	if runtime.turnRenewals != nil {
		runtime.turnRenewals.release(int64(handle))
	}
	if room := runtime.rooms[value.roomHandle]; room != nil {
		delete(room.peers, int64(handle))
		if len(room.peers) == 0 && len(room.creating) == 0 {
			room.roomSize = 0
			room.sourceCount = 0
		}
	}
	runtime.activePeers.Add(-1)
	runtime.mu.Unlock()
	if err := value.connection.Close(); err != nil {
		return -1
	}
	return 0
}

//export sfu_stop
func sfu_stop() C.int32_t {
	runtime.mu.Lock()
	if !runtime.started {
		runtime.mu.Unlock()
		return 0
	}
	runtime.started = false
	values := make([]*peer, 0, len(runtime.peers))
	for _, value := range runtime.peers {
		values = append(values, value)
	}
	runtime.peers = nil
	runtime.activePeers.Store(0)
	udpMux := runtime.udpMux
	udpConn := runtime.udpConn
	turnServer := runtime.turnServer
	if runtime.turnRenewals != nil {
		runtime.turnRenewals.stop()
	}
	runtime.udpMux = nil
	runtime.udpConn = nil
	runtime.turnServer = nil
	runtime.turnRenewals = nil
	runtime.settingEngine = webrtc.SettingEngine{}
	runtime.rooms = nil
	packets := runtime.packets
	runtime.packets = nil
	stopChannel := runtime.stopChannel
	runtime.stopChannel = nil
	close(stopChannel)
	runtime.mu.Unlock()
	for _, value := range values {
		_ = value.connection.Close()
	}
	if udpMux != nil {
		_ = udpMux.Close()
	}
	if udpConn != nil {
		_ = udpConn.Close()
	}
	result := int32(0)
	if turnServer != nil {
		if err := turnServer.Close(); err != nil {
			result = -1
		}
	}
	for {
		select {
		case value := <-packets:
			releaseIngressPacket(value)
		default:
			return C.int32_t(result)
		}
	}
}

//export sfu_ingress_drops
func sfu_ingress_drops() C.int64_t {
	return C.int64_t(runtime.dropped.Load())
}

//export sfu_active_peers
func sfu_active_peers() C.int32_t {
	return C.int32_t(runtime.activePeers.Load())
}

func main() {}

//export sfu_abi_version
func sfu_abi_version() C.int32_t {
	return 10
}

//export sfu_read_network_feedback
func sfu_read_network_feedback(handle C.int64_t, epoch C.int32_t, dst *C.uint8_t, capacity C.int32_t) C.int32_t {
	value, ok := currentPeer(int64(handle))
	const rowSize = 76
	if !ok || dst == nil || capacity < 64*rowSize {
		return -1
	}
	value.congestionMu.RLock()
	defer value.congestionMu.RUnlock()
	if value.congestion == nil || value.networkEpoch != int32(epoch) {
		return -1
	}
	samples := value.congestion.Drain()
	out := unsafe.Slice((*byte)(unsafe.Pointer(dst)), int(capacity))
	if len(samples) > len(out)/rowSize {
		return -1
	}
	for i, s := range samples {
		row := out[i*rowSize:][:rowSize]
		for j, v := range [...]int64{s.SendFirstUs, s.SendLastUs, s.ReceiveFirstUs, s.ReceiveLastUs} {
			binary.LittleEndian.PutUint64(row[j*8:], uint64(v))
		}
		for j, v := range [...]int{s.SentBytes, s.AckBytes, s.LostPackets, s.Packets, s.ProbeID, s.ProbeSentBytes, s.ProbeAckBytes} {
			binary.LittleEndian.PutUint32(row[32+j*4:], uint32(v))
		}
		for j, v := range [...]int64{s.DelaySendUs, s.DelayReceiveUs} {
			binary.LittleEndian.PutUint64(row[60+j*8:], uint64(v))
		}
	}
	return C.int32_t(len(samples))
}

//export sfu_configure_network
func sfu_configure_network(handle C.int64_t, epoch, capacity, extra, id C.int32_t) C.int32_t {
	value, ok := currentPeer(int64(handle))
	if !ok {
		return 0
	}
	value.congestionMu.RLock()
	defer value.congestionMu.RUnlock()
	if value.congestion == nil || value.networkEpoch != int32(epoch) {
		return 0
	}
	value.congestion.Configure(int(capacity), int(extra), int(id))
	return 1
}
