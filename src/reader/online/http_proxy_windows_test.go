package online

import (
	"net/http"
	"testing"

	"golang.org/x/net/http/httpproxy"
)

func TestWindowsProxyUsesExactKomiicMainlandException(t *testing.T) {
	plain, secure := proxyServers("http=localhost:8080;https=localhost:7890")
	proxy := proxySelector(&httpproxy.Config{HTTPProxy: plain, HTTPSProxy: secure}, "<local>;*.local.test;192.168.*")
	for address, want := range map[string]string{
		"https://komiic.cc/api/login":   "",
		"https://komiic.com/api/query":  "localhost:7890",
		"https://komiic.cc.other.test/": "localhost:7890",
		"http://example.test":           "localhost:8080",
		"http://intranet":               "",
		"https://cdn.local.test":        "",
		"https://192.168.0.1":           "",
	} {
		r, err := http.NewRequest("GET", address, nil)
		if err != nil {
			t.Fatal(err)
		}
		u, err := proxy(r)
		if err != nil || u == nil && want != "" || u != nil && u.Host != want {
			t.Fatal(address, u, err)
		}
	}
}
