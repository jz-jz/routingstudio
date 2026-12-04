package mihomo

import (
	"context"
	"errors"
	"io"
	"net"
	"net/netip"
	"strings"
	"testing"
	"time"

	constant "github.com/metacubex/mihomo/constant"
	"github.com/metacubex/mihomo/hub/executor"
	"github.com/metacubex/mihomo/listener/sing"
	"github.com/metacubex/mihomo/listener/sing_tun"
	"github.com/metacubex/mihomo/log"
	"github.com/metacubex/mihomo/tunnel"
	"github.com/metacubex/sing/common/metadata"
)

func TestProfileBoundary(test *testing.T) {
	for name, profile := range map[string]string{
		"empty":        "",
		"oversize":     strings.Repeat(" ", maxProfileBytes+1),
		"empty rules":  "rules: []",
		"listeners":    "rules: [MATCH,REJECT]\nlisteners: []",
		"controller":   "rules: [MATCH,REJECT]\nexternal-controller: 127.0.0.1:8000",
		"tun":          "rules: [MATCH,REJECT]\ntun: {auto-route: true}",
		"documents":    "rules:\n  - MATCH,REJECT\n---\n",
		"duplicate":    "rules:\n  - MATCH,REJECT\nrules:\n  - MATCH,DIRECT",
		"mode":         "rules: []\nmode: global",
		"invalid yaml": "rules: [\n",
		"missing dns":  "rules:\n  - MATCH,REJECT\n",
		"disabled dns": "rules:\n  - MATCH,REJECT\ndns:\n  enable: false\n",
	} {
		test.Run(name, func(test *testing.T) {
			if ValidateProfile([]byte(profile)) {
				test.Fatal("unsupported profile was accepted")
			}
		})
	}
	if !ValidateProfile([]byte("rules:\n  - DOMAIN,example.invalid,DIRECT\ndns:\n  enable: true\n")) {
		test.Fatal("valid Android profile was rejected")
	}
	profile, err := prepareProfile([]byte("rules:\n  - DOMAIN,example.invalid,DIRECT\ndns:\n  enable: true\n  listen: 0.0.0.0:53\n  listen-routing-mark: 10\n"))
	if err != nil {
		test.Fatal(err)
	}
	if profile.DNS.Listen != "" || profile.DNS.ListenRoutingMark != 0 || profile.Tun.Enable ||
		profile.AllowLan || profile.Mode != tunnel.Rule || profile.LogLevel != log.SILENT ||
		profile.Rule[len(profile.Rule)-1] != "MATCH,REJECT" {
		test.Fatal("profile runtime control boundary was not enforced")
	}
	parsed, err := parseEngineConfig(profile)
	if err != nil || len(parsed.Rules) != 2 || parsed.Rules[0].RuleType() != constant.Domain ||
		parsed.Rules[0].Adapter() != "DIRECT" || parsed.Rules[1].Adapter() != "REJECT" {
		test.Fatalf("domain and fallback rules not accepted by Mihomo: %v", err)
	}
}

func TestEasyTierProfileStaysOutboundOnly(test *testing.T) {
	const base = "rules:\n  - MATCH,overlay\ndns:\n  enable: true\nproxies:\n  - name: overlay\n    type: easytier\n    network-name: lab\n    peers: [tcp://127.0.0.1:1]\n"
	if !ValidateProfile([]byte(base)) {
		test.Fatal("an outbound-only EasyTier node was rejected")
	}
	if !ValidateProfile([]byte(base + "    no-listener: true\n    enable-exit-node: false\n    listeners: []\n")) {
		test.Fatal("explicitly disabled inbound settings were rejected")
	}
	for name, setting := range map[string]string{
		"listener":                "LISTENERS: [tcp://127.0.0.1:0]",
		"default listener":        "no-listener: false",
		"mapped listener":         "mapped-listeners: [tcp://127.0.0.1:1]",
		"shared subnet":           "proxy-networks: [192.0.2.0/24]",
		"exit node":               "enable-exit-node: true",
		"alias overrides default": "no-listener: null\n    No-Listener: false",
		"underscore listener":     "no_listener: false",
		"underscore shared route": "PROXY_NETWORKS: [192.0.2.0/24]",
	} {
		test.Run(name, func(test *testing.T) {
			if ValidateProfile([]byte(base + "    " + setting + "\n")) {
				test.Fatal("EasyTier profile was accepted with an inbound capability")
			}
		})
	}
}

func TestQuickRuleTypesAndPrecedence(test *testing.T) {
	const profile = `
proxies:
  - {name: Office, type: socks5, server: 127.0.0.1, port: 1080}
proxy-groups:
  - {name: Work, type: select, proxies: [Office, DIRECT]}
rules:
  - MATCH,REJECT
dns: {enable: true}
`
	outlets, err := QuickRuleOutlets([]byte(profile))
	if err != nil || outlets != `["DIRECT","REJECT","Office","Work"]` {
		test.Fatalf("unexpected eligible outlets: %q, %v", outlets, err)
	}

	for _, scenario := range []struct {
		app, domain     string
		matchingApp     string
		matchingHost    string
		nonMatchingApp  string
		nonMatchingHost string
	}{
		{"net.example.app", "", "net.example.app", "elsewhere.invalid", "net.example.other", "elsewhere.invalid"},
		{"", "Example.invalid.", "net.example.other", "sub.example.invalid", "net.example.other", "notexample.invalid"},
		{"net.example.app", "example.invalid", "net.example.app", "sub.example.invalid", "net.example.other", "sub.example.invalid"},
		{"net.example.app", "example.invalid", "net.example.app", "sub.example.invalid", "net.example.app", "elsewhere.invalid"},
	} {
		updated, err := PrependQuickRule([]byte(profile), scenario.app, scenario.domain, "Work")
		if err != nil {
			test.Fatal(err)
		}
		raw, err := prepareProfile(updated)
		if err != nil {
			test.Fatal(err)
		}
		parsed, err := parseEngineConfig(raw)
		if err != nil {
			test.Fatal(err)
		}
		if len(parsed.Rules) != 3 || parsed.Rules[1].Adapter() != "REJECT" || len(raw.Proxy) != 1 ||
			len(raw.ProxyGroup) != 1 || !raw.DNS.Enable {
			test.Fatal("adding a rule changed the previous rules, nodes or DNS")
		}
		matches, outlet := parsed.Rules[0].Match(&constant.Metadata{
			Process: scenario.matchingApp, Host: scenario.matchingHost,
		}, constant.RuleMatchHelper{})
		unrelated, _ := parsed.Rules[0].Match(&constant.Metadata{
			Process: scenario.nonMatchingApp, Host: scenario.nonMatchingHost,
		}, constant.RuleMatchHelper{})
		if !matches || outlet != "Work" || unrelated {
			test.Fatalf("unexpected matching for application %q and domain %q", scenario.app, scenario.domain)
		}
		repeated, err := PrependQuickRule(updated, scenario.app, scenario.domain, "Work")
		if err != nil || string(repeated) != string(updated) {
			test.Fatal("saving the same top-priority rule twice changed the profile")
		}
	}
}

func TestQuickRuleRejectsInvalidInput(test *testing.T) {
	const profile = "rules:\n  - MATCH,REJECT\ndns: {enable: true}\n"
	for _, input := range [][3]string{
		{"", "", "DIRECT"},
		{"net.example.app,DIRECT", "", "REJECT"},
		{"", "https://example.invalid", "DIRECT"},
		{"", "example.invalid,DIRECT", "REJECT"},
		{"", "*..invalid", "DIRECT"},
		{"net.example.app", ".", "DIRECT"},
		{"", "192.0.2.8", "DIRECT"},
		{"", "example.invalid", "missing"},
		{"", "example.invalid", "DIRECT\nMATCH,DIRECT"},
	} {
		if updated, err := PrependQuickRule([]byte(profile), input[0], input[1], input[2]); err == nil || updated != nil {
			test.Fatalf("accepted invalid rule input: %q", input)
		}
	}
	const anchored = "rules: &shared ['MATCH,REJECT']\ndns: {enable: true}\n"
	if updated, err := PrependQuickRule([]byte(anchored), "", "example.invalid", "DIRECT"); err == nil || updated != nil {
		test.Fatal("quick edit changed a potentially shared rules anchor")
	}
}

func TestTCPThroughRealRoutingCore(test *testing.T) {
	profile, err := prepareProfile([]byte("rules:\n  - PROCESS-NAME,org.example.allowed,DIRECT\ndns:\n  enable: true\n"))
	if err != nil {
		test.Fatal(err)
	}
	constant.SetHomeDir(test.TempDir())
	log.SetLevel(log.SILENT)
	parsed, err := parseEngineConfig(profile)
	if err != nil {
		test.Fatal(err)
	}
	executor.ApplyConfig(parsed, true)
	test.Cleanup(executor.Shutdown)
	server, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		test.Fatal(err)
	}
	defer server.Close()
	if err := server.SetDeadline(time.Now().Add(8 * time.Second)); err != nil {
		test.Fatal(err)
	}

	target := server.Addr().(*net.TCPAddr).AddrPort()
	approved := netip.MustParseAddrPort("192.0.2.10:10000")
	unmatched := netip.MustParseAddrPort("192.0.2.10:10001")
	unknown := netip.MustParseAddrPort("192.0.2.10:10002")
	listener, err := sing.NewListenerHandler(sing.ListenerConfig{Tunnel: tunnel.Tunnel, Type: constant.TUN})
	if err != nil {
		test.Fatal(err)
	}
	scoped := scopedHandler{
		ListenerHandler: &sing_tun.ListenerHandler{ListenerHandler: listener},
		owner: func(protocol int, source, destination netip.AddrPort) string {
			if protocol != tcpProtocol || destination != target {
				return ""
			}
			switch source {
			case approved:
				return "org.example.allowed"
			case unmatched:
				return "org.example.unmatched"
			default:
				return ""
			}
		},
	}

	backend := make(chan error, 1)
	go func() {
		conn, err := server.AcceptTCP()
		if err != nil {
			backend <- err
			return
		}
		defer conn.Close()
		if err := conn.SetDeadline(time.Now().Add(3 * time.Second)); err != nil {
			backend <- err
			return
		}
		message := make([]byte, len("allowed"))
		if _, err := io.ReadFull(conn, message); err != nil {
			backend <- err
			return
		}
		if string(message) != "allowed" {
			backend <- errors.New("unexpected application reached the backend")
			return
		}
		_, err = conn.Write([]byte("ack"))
		backend <- err
	}()

	for _, source := range []netip.AddrPort{unknown, unmatched, approved} {
		ingress, app := net.Pipe()
		if err := app.SetDeadline(time.Now().Add(2 * time.Second)); err != nil {
			test.Fatal(err)
		}
		done := make(chan error, 1)
		go func() {
			done <- scoped.NewConnection(context.Background(), ingress, metadata.Metadata{
				Source:      metadata.SocksaddrFromNetIP(source),
				Destination: metadata.SocksaddrFromNetIP(target),
			})
		}()
		if source == approved {
			if _, err := app.Write([]byte("allowed")); err != nil {
				test.Fatal(err)
			}
			reply := make([]byte, len("ack"))
			if _, err := io.ReadFull(app, reply); err != nil || string(reply) != "ack" {
				test.Fatalf("approved app did not reach the real backend: %q %v", reply, err)
			}
		} else {
			_, _ = app.Write([]byte("denied!"))
			if _, err := app.Read(make([]byte, 1)); !errors.Is(err, io.EOF) {
				test.Fatalf("unapproved app did not close without a response: %v", err)
			}
		}
		_ = app.Close()
		select {
		case err := <-done:
			if source == unknown && !errors.Is(err, errUnattributed) || source != unknown && err != nil {
				test.Fatalf("unexpected ingress result: %v", err)
			}
		case <-time.After(3 * time.Second):
			test.Fatal("connection did not shut down")
		}
	}
	if err := <-backend; err != nil {
		test.Fatal(err)
	}
}
