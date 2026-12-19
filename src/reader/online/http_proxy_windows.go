package online

import (
	"net/http"
	"net/url"
	"path"
	"strings"

	"golang.org/x/net/http/httpproxy"
	"golang.org/x/sys/windows/registry"
)

// Respect explicit proxy environment variables and otherwise use the current
// Windows user's manual proxy, including host exclusions. The mainland
// Komiic endpoint has always used a direct route.
func sourceProxy() func(*http.Request) (*url.URL, error) {
	cfg := httpproxy.FromEnvironment()
	var bypass string
	if cfg.HTTPProxy == "" && cfg.HTTPSProxy == "" {
		key, err := registry.OpenKey(registry.CURRENT_USER, `Software\Microsoft\Windows\CurrentVersion\Internet Settings`, registry.QUERY_VALUE)
		if err == nil {
			defer key.Close()
			if enabled, _, _ := key.GetIntegerValue("ProxyEnable"); enabled != 0 {
				server, _, _ := key.GetStringValue("ProxyServer")
				bypass, _, _ = key.GetStringValue("ProxyOverride")
				cfg.HTTPProxy, cfg.HTTPSProxy = proxyServers(server)
			}
		}
	}
	return proxySelector(cfg, bypass)
}

func proxyServers(raw string) (plain, secure string) {
	if !strings.Contains(raw, "=") {
		return raw, raw
	}
	for entry := range strings.SplitSeq(raw, ";") {
		scheme, server, ok := strings.Cut(strings.TrimSpace(entry), "=")
		if !ok {
			continue
		}
		switch strings.ToLower(scheme) {
		case "http":
			plain = server
		case "https":
			secure = server
		}
	}
	return
}

func proxySelector(cfg *httpproxy.Config, bypass string) func(*http.Request) (*url.URL, error) {
	proxy := cfg.ProxyFunc()
	exceptions := strings.Split(strings.ToLower(bypass), ";")
	return func(r *http.Request) (*url.URL, error) {
		host := strings.ToLower(r.URL.Hostname())
		if host == "komiic.cc" {
			return nil, nil
		}
		for _, pattern := range exceptions {
			pattern = strings.TrimSpace(pattern)
			if pattern == "<local>" && !strings.ContainsAny(host, ".:") {
				return nil, nil
			}
			if match, _ := path.Match(pattern, host); match {
				return nil, nil
			}
		}
		return proxy(r.URL)
	}
}
