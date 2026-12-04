package mihomo

import (
	"context"
	"errors"
	"net/netip"
	"sync"
	"sync/atomic"
	"syscall"

	"github.com/metacubex/mihomo/component/dialer"
	constant "github.com/metacubex/mihomo/constant"
	"github.com/metacubex/mihomo/hub/executor"
	"github.com/metacubex/mihomo/listener/sing"
	"github.com/metacubex/mihomo/listener/sing_tun"
	"github.com/metacubex/mihomo/log"
	"github.com/metacubex/mihomo/tunnel"
	"github.com/metacubex/mihomo/tunnel/statistic"
	tun "github.com/metacubex/sing-tun"
	"golang.org/x/sys/unix"
)

var processUsed atomic.Bool

type AndroidCallbacks interface {
	Protect(fd int) bool
	Owner(protocol int, source []byte, sourcePort int, target []byte, targetPort int) string
}

type Session struct {
	stack     tun.Stack
	device    tun.Tun
	cancel    context.CancelFunc
	callbacks *sessionCallbacks
	close     sync.Once
	closeErr  error
}

type sessionCallbacks struct {
	mu       sync.RWMutex
	delegate AndroidCallbacks
}

func (callbacks *sessionCallbacks) protect(_ string, _ string, conn syscall.RawConn) error {
	callbacks.mu.RLock()
	defer callbacks.mu.RUnlock()
	if callbacks.delegate == nil {
		return errors.New("Android VPN session closed")
	}
	var protected bool
	if err := conn.Control(func(fd uintptr) { protected = callbacks.delegate.Protect(int(fd)) }); err != nil {
		return err
	}
	if !protected {
		return errors.New("Android rejected socket protection")
	}
	return nil
}

func (callbacks *sessionCallbacks) owner(protocol int, source, target netip.AddrPort) string {
	callbacks.mu.RLock()
	defer callbacks.mu.RUnlock()
	if callbacks.delegate == nil {
		return ""
	}
	return callbacks.delegate.Owner(protocol, source.Addr().AsSlice(), int(source.Port()), target.Addr().AsSlice(), int(target.Port()))
}

func Start(profile []byte, borrowedFD int, ipv4, ipv6, dns, home string, mtu int, platform AndroidCallbacks) (_ *Session, err error) {
	first, err := netip.ParsePrefix(ipv4)
	if err != nil || !first.Addr().Is4() || !first.Contains(first.Addr().Next()) {
		return nil, errors.New("invalid IPv4 TUN prefix")
	}
	second, err := netip.ParsePrefix(ipv6)
	if err != nil || !second.Addr().Is6() || second.Addr().Is4In6() || !second.Contains(second.Addr().Next()) {
		return nil, errors.New("invalid IPv6 TUN prefix")
	}
	virtualDNS, err := netip.ParseAddr(dns)
	if err != nil || virtualDNS.Zone() != "" || virtualDNS == first.Addr() || virtualDNS == second.Addr() ||
		!(first.Contains(virtualDNS) || second.Contains(virtualDNS)) {
		return nil, errors.New("DNS address must be inside the Android TUN network")
	}
	if borrowedFD < 0 || mtu < 1280 || mtu > 65535 || platform == nil || home == "" {
		return nil, errors.New("invalid Android TUN settings")
	}
	raw, err := prepareProfile(profile)
	if err != nil {
		return nil, err
	}
	if !processUsed.CompareAndSwap(false, true) {
		return nil, errors.New("start the Android engine in a fresh VPN process")
	}

	ctx, cancel := context.WithCancel(context.Background())
	callbacks := &sessionCallbacks{delegate: platform}
	session := &Session{cancel: cancel, callbacks: callbacks}
	defer func() {
		if err != nil {
			err = errors.Join(err, session.Close())
		}
	}()
	dialer.DefaultSocketHook = callbacks.protect
	constant.SetHomeDir(home)
	log.SetLevel(log.SILENT)
	settings, err := parseEngineConfig(raw)
	if err != nil {
		return nil, err
	}

	handler, err := sing.NewListenerHandler(sing.ListenerConfig{Tunnel: tunnel.Tunnel, Type: constant.TUN})
	if err != nil {
		return nil, errors.New("unable to configure Android packet handler")
	}
	options := tun.Options{
		Inet4Address: []netip.Prefix{first},
		Inet6Address: []netip.Prefix{second},
		DNSMode:      tun.DNSModeDisabled,
		MTU:          uint32(mtu),
	}
	ownedFD, err := unix.FcntlInt(uintptr(borrowedFD), unix.F_DUPFD_CLOEXEC, 3)
	if err != nil {
		return nil, errors.New("unable to duplicate Android TUN descriptor")
	}
	options.FileDescriptor = ownedFD
	session.device, err = tun.New(options)
	if err != nil {
		_ = unix.Close(ownedFD)
		return nil, errors.New("unable to open Android TUN device")
	}
	ingress := scopedHandler{
		owner: callbacks.owner,
		ListenerHandler: &sing_tun.ListenerHandler{
			ListenerHandler: handler,
			DnsAddrPorts:    []netip.AddrPort{netip.AddrPortFrom(virtualDNS, 53)},
			Inet4Address:    options.Inet4Address,
			Inet6Address:    options.Inet6Address,
		},
	}
	session.stack, err = tun.NewStack("gvisor", tun.StackOptions{
		Context:    ctx,
		Tun:        session.device,
		TunOptions: options,
		Handler:    ingress,
		Logger:     log.SingLogger,
		UDPTimeout: sing.UDPTimeout,
	})
	if err != nil {
		return nil, errors.New("unable to construct Android packet stack")
	}
	executor.ApplyConfig(settings, true)
	if err = session.stack.Start(); err != nil {
		return nil, errors.New("unable to start Android packet stack")
	}
	return session, nil
}

func (session *Session) Close() error {
	session.close.Do(func() {
		session.cancel()
		session.callbacks.mu.Lock()
		session.callbacks.delegate = nil
		session.callbacks.mu.Unlock()
		tunnel.OnSuspend()
		if session.stack != nil {
			session.closeErr = session.stack.Close()
		}
		if session.device != nil {
			session.closeErr = errors.Join(session.closeErr, session.device.Close())
		}
		statistic.DefaultManager.Range(func(connection statistic.Tracker) bool {
			session.closeErr = errors.Join(session.closeErr, connection.Close())
			return true
		})
		executor.Shutdown()
	})
	return session.closeErr
}
