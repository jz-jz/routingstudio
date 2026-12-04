package mihomo

import (
	"encoding/json"
	"errors"
	"net/netip"
	"regexp"
	"slices"
	"strings"

	"github.com/metacubex/mihomo/config"
	"go.yaml.in/yaml/v3"
)

var androidPackageName = regexp.MustCompile(`^[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+$`)
var domainLabel = regexp.MustCompile(`^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$`)

func QuickRuleOutlets(profile []byte) (string, error) {
	raw, err := prepareProfile(profile)
	if err != nil {
		return "", err
	}
	encoded, err := json.Marshal(quickRuleOutlets(raw))
	return string(encoded), err
}

func PrependQuickRule(profile []byte, app, domain, outlet string) ([]byte, error) {
	raw, err := prepareProfile(profile)
	if err != nil {
		return nil, err
	}
	if !slices.Contains(quickRuleOutlets(raw), outlet) {
		return nil, errors.New("unknown or unsupported rule outlet")
	}
	if app != "" && (len(app) > 255 || !androidPackageName.MatchString(app)) {
		return nil, errors.New("invalid Android application package name")
	}
	domain = strings.TrimSpace(domain)
	if domain != "" {
		domain = strings.TrimSuffix(strings.ToLower(domain), ".")
		if !validDomainSuffix(domain) {
			return nil, errors.New("invalid domain suffix")
		}
	} else if app == "" {
		return nil, errors.New("an application or domain is required")
	}

	var rule string
	switch {
	case app == "":
		rule = "DOMAIN-SUFFIX," + domain + "," + outlet
	case domain == "":
		rule = "PROCESS-NAME," + app + "," + outlet
	default:
		rule = "AND,((PROCESS-NAME," + app + "),(DOMAIN-SUFFIX," + domain + "))," + outlet
	}

	var document yaml.Node
	if err := yaml.Unmarshal(profile, &document); err != nil {
		return nil, errors.New("profile cannot be edited")
	}
	mapping := document.Content[0]
	for index := 0; index < len(mapping.Content); index += 2 {
		key, rules := mapping.Content[index], mapping.Content[index+1]
		if key.Value != "rules" {
			continue
		}
		if rules.Kind != yaml.SequenceNode || rules.Anchor != "" {
			break
		}
		if raw.Rule[0] == rule {
			return profile, nil
		}
		node := &yaml.Node{Kind: yaml.ScalarNode, Tag: "!!str", Value: rule}
		rules.Content = append([]*yaml.Node{node}, rules.Content...)
		updated, err := yaml.Marshal(&document)
		if err != nil || !ValidateProfile(updated) {
			return nil, errors.New("updated profile exceeds the supported format or size")
		}
		return updated, nil
	}
	return nil, errors.New("quick rules require an explicit, unanchored rules list")
}

func quickRuleOutlets(raw *config.RawConfig) []string {
	outlets := []string{"DIRECT", "REJECT"}
	for _, section := range [][]map[string]any{raw.Proxy, raw.ProxyGroup} {
		for _, definition := range section {
			name, ok := definition["name"].(string)
			if ok && name != "" && strings.TrimSpace(name) == name &&
				!strings.ContainsAny(name, ",()\r\n") && !slices.Contains(outlets, name) {
				outlets = append(outlets, name)
			}
		}
	}
	return outlets
}

func validDomainSuffix(domain string) bool {
	if len(domain) > 253 || !strings.Contains(domain, ".") {
		return false
	}
	if _, err := netip.ParseAddr(domain); err == nil {
		return false
	}
	for _, label := range strings.Split(domain, ".") {
		if !domainLabel.MatchString(label) {
			return false
		}
	}
	return true
}
