package mihomo

import (
	"context"
	"errors"
	"net"
	"net/netip"
	"time"

	constant "github.com/metacubex/mihomo/constant"
	"github.com/metacubex/mihomo/listener/sing"
	"github.com/metacubex/mihomo/listener/sing_tun"
	tun "github.com/metacubex/sing-tun"
	"github.com/metacubex/sing/common/buf"
	"github.com/metacubex/sing/common/metadata"
	"github.com/metacubex/sing/common/network"
)

const tcpProtocol = 6
const udpProtocol = 17

var errUnattributed = errors.New("connection owner is outside the Android VPN session")

type ownerLookup func(protocol int, source, target netip.AddrPort) string

type scopedHandler struct {
	*sing_tun.ListenerHandler
	owner ownerLookup
}

func (handler scopedHandler) attribute(ctx context.Context, protocol int, flow metadata.Metadata) (context.Context, bool) {
	if ctx.Err() != nil || !flow.Source.IsIP() || !flow.Destination.IsIP() {
		return ctx, false
	}
	packageName := handler.owner(protocol, flow.Source.Unwrap().AddrPort(), flow.Destination.Unwrap().AddrPort())
	if packageName == "" {
		return ctx, false
	}
	return sing.WithAdditions(ctx, func(flow *constant.Metadata) { flow.Process = packageName }), true
}

func (handler scopedHandler) NewConnection(ctx context.Context, conn net.Conn, flow metadata.Metadata) error {
	scoped, ok := handler.attribute(ctx, tcpProtocol, flow)
	if !ok {
		_ = conn.Close()
		return errUnattributed
	}
	return handler.ListenerHandler.NewConnection(scoped, conn, flow)
}

func (handler scopedHandler) NewPacket(ctx context.Context, key netip.AddrPort, packet *buf.Buffer, flow metadata.Metadata, init func(network.PacketConn) network.PacketWriter) {
	scoped, ok := handler.attribute(ctx, udpProtocol, flow)
	if !ok {
		packet.Release()
		return
	}
	handler.ListenerHandler.NewPacket(scoped, key, packet, flow, init)
}

func (handler scopedHandler) PrepareConnection(string, metadata.Socksaddr, metadata.Socksaddr, tun.DirectRouteContext, time.Duration) (tun.DirectRouteDestination, error) {
	return nil, tun.ErrDrop
}
