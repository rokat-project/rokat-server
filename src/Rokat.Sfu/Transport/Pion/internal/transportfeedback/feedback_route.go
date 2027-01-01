package transportfeedback

import (
	"github.com/pion/interceptor"
	"github.com/pion/rtcp"
	"github.com/pion/webrtc/v4"
	"strings"
	"sync"
	"sync/atomic"
)

type feedbackRouteFactory struct{}

func (feedbackRouteFactory) NewInterceptor(string) (interceptor.Interceptor, error) {
	return &feedbackRoute{}, nil
}

type feedbackRoute struct {
	interceptor.NoOp
	repair  sync.Map
	primary atomic.Uint32
}

func (f *feedbackRoute) BindRemoteStream(info *interceptor.StreamInfo, r interceptor.RTPReader) interceptor.RTPReader {
	if strings.EqualFold(info.MimeType, webrtc.MimeTypeRTX) {
		f.repair.Store(info.SSRC, true)
		return r
	}
	return interceptor.RTPReaderFunc(func(b []byte, a interceptor.Attributes) (int, interceptor.Attributes, error) {
		n, attr, err := r.Read(b, a)
		if n > 0 && err == nil {
			f.primary.Store(info.SSRC)
		}
		return n, attr, err
	})
}
func (f *feedbackRoute) UnbindRemoteStream(info *interceptor.StreamInfo) {
	f.repair.Delete(info.SSRC)
	f.primary.CompareAndSwap(info.SSRC, 0)
}
func (f *feedbackRoute) BindRTCPWriter(w interceptor.RTCPWriter) interceptor.RTCPWriter {
	return interceptor.RTCPWriterFunc(func(packets []rtcp.Packet, a interceptor.Attributes) (int, error) {
		primary := f.primary.Load()
		if primary > 0 {
			for _, p := range packets {
				if r, ok := p.(*rtcp.TransportLayerCC); ok {
					if _, repair := f.repair.Load(r.MediaSSRC); repair {
						r.MediaSSRC = primary
					}
				}
			}
		}
		return w.Write(packets, a)
	})
}
