package mihomo

import (
	"bytes"
	"errors"
	"io"
	"strings"

	"github.com/metacubex/mihomo/common/structure"
	"github.com/metacubex/mihomo/component/process"
	"github.com/metacubex/mihomo/config"
	"github.com/metacubex/mihomo/log"
	"github.com/metacubex/mihomo/tunnel"
	"go.yaml.in/yaml/v3"
)

const maxProfileBytes = 1 << 20

type routingProfile struct {
	Proxies  []map[string]any    `yaml:"proxies"`
	Groups   []map[string]any    `yaml:"proxy-groups"`
	Rules    []string            `yaml:"rules"`
	SubRules map[string][]string `yaml:"sub-rules"`
	Hosts    map[string]any      `yaml:"hosts"`
	DNS      config.RawDNS       `yaml:"dns"`
}

func ValidateProfile(profile []byte) bool {
	_, err := prepareProfile(profile)
	return err == nil
}

func prepareProfile(profile []byte) (*config.RawConfig, error) {
	if len(profile) == 0 || len(profile) > maxProfileBytes {
		return nil, errors.New("invalid profile size")
	}
	raw := config.DefaultRawConfig()
	imported := routingProfile{DNS: raw.DNS}
	decoder := yaml.NewDecoder(bytes.NewReader(profile))
	decoder.KnownFields(true)
	if err := decoder.Decode(&imported); err != nil {
		return nil, errors.New("profile contains invalid or unsupported settings")
	}
	var extra yaml.Node
	if err := decoder.Decode(&extra); err != io.EOF {
		return nil, errors.New("expected a single profile document")
	}
	if len(imported.Rules) == 0 {
		return nil, errors.New("profile has no routing rules")
	}
	if !imported.DNS.Enable {
		return nil, errors.New("Android requires an enabled DNS profile")
	}
	if err := validateEasyTierOutbounds(imported.Proxies); err != nil {
		return nil, err
	}

	raw.Proxy = imported.Proxies
	raw.ProxyGroup = imported.Groups
	raw.Rule = append(imported.Rules, "MATCH,REJECT")
	raw.SubRules = imported.SubRules
	raw.Hosts = imported.Hosts
	raw.DNS = imported.DNS
	raw.DNS.Listen = ""
	raw.DNS.ListenRoutingMark = 0
	raw.Mode = tunnel.Rule
	raw.LogLevel = log.SILENT
	raw.FindProcessMode = process.FindProcessOff
	raw.Profile.StoreSelected = false
	raw.Profile.StoreFakeIP = false
	return raw, nil
}

func validateEasyTierOutbounds(proxies []map[string]any) error {
	for _, proxy := range proxies {
		if proxy["type"] != "easytier" {
			continue
		}
		for option, value := range proxy {
			if value == nil {
				continue
			}
			option = structure.DefaultKeyReplacer.Replace(option)
			switch {
			case strings.EqualFold(option, "no-listener"):
				if value == true {
					continue
				}
			case strings.EqualFold(option, "enable-exit-node"):
				if value == false {
					continue
				}
			case strings.EqualFold(option, "listeners"), strings.EqualFold(option, "mapped-listeners"),
				strings.EqualFold(option, "proxy-networks"):
				if entries, ok := value.([]any); ok && len(entries) == 0 {
					continue
				}
			default:
				continue
			}
			return errors.New("Android EasyTier nodes cannot listen or share local routes")
		}
	}
	return nil
}

func parseEngineConfig(profile *config.RawConfig) (*config.Config, error) {
	parsed, err := config.ParseRawConfig(profile)
	if err != nil {
		return nil, errors.New("routing rules or proxy settings are invalid")
	}
	return parsed, nil
}
