package update

import (
	"context"
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

type transport func(*http.Request) (*http.Response, error)

func (fn transport) RoundTrip(req *http.Request) (*http.Response, error) { return fn(req) }

func response(body string) *http.Response {
	return &http.Response{StatusCode: 200, Body: io.NopCloser(strings.NewReader(body)), ContentLength: -1}
}

func TestStableReleases(t *testing.T) {
	for _, tc := range []struct {
		tag, fields   string
		want, invalid bool
	}{
		{"v0.5.10", "", true, false},
		{"1.0.0", "", true, false},
		{"v0.5.9", "", false, false},
		{"v0.5.8", "", false, false},
		{"v0.6.0-beta", "", false, true},
		{"v0.6.0", "\"draft\":true,", false, true},
		{"v0.6.0", "\"prerelease\":true,", false, true},
		{"v0.6.0/../file", "", false, true},
		{"v0.06.0", "", false, true},
	} {
		c := Client()
		c.Transport = transport(func(req *http.Request) (*http.Response, error) {
			if req.URL.String() != latest {
				t.Fatal(req.URL)
			}
			return response(fmt.Sprintf(`{%s"tag_name":%q,"assets":[{"name":"PAPERLEAP.exe","state":"uploaded","size":4,"digest":"sha256:%x"}]}`, tc.fields, tc.tag, sha256.Sum256([]byte("test")))), nil
		})
		r, err := Check(t.Context(), c, "0.5.9")
		if (r != nil) != tc.want || (err != nil) != tc.invalid {
			t.Errorf("%+v: %v %v", tc, r, err)
		}
	}
}

func TestRateLimitUsesOnlyMatchingReleaseAsset(t *testing.T) {
	c := Client()
	label := "PAPERLEAP.exe"
	c.Transport = transport(func(req *http.Request) (*http.Response, error) {
		res := response("")
		switch req.Method + " " + req.URL.String() {
		case "GET " + latest:
			res.StatusCode = http.StatusForbidden
		case "HEAD " + releases + "latest":
			res.StatusCode = http.StatusFound
			res.Header = http.Header{"Location": {releases + "tag/v1.2.3"}}
		case "GET " + releases + "expanded_assets/v1.2.3":
			return response(fmt.Sprintf(`<clipboard-copy aria-label="Copy to clipboard digest for %s" value="sha256:%x"></clipboard-copy>`, label, sha256.Sum256([]byte("data")))), nil
		case "HEAD " + downloads + "v1.2.3/PAPERLEAP.exe":
			res.ContentLength = 4
		default:
			t.Fatal(req.Method, req.URL)
		}
		return res, nil
	})
	if r, err := Check(t.Context(), c, "1.2.3"); err != nil || r != nil {
		t.Fatal(r, err)
	}
	if r, err := Check(t.Context(), c, "1.2.2"); err != nil || r == nil || r.Size != 4 || r.Tag != "v1.2.3" {
		t.Fatal(r, err)
	}
	label = "different.exe"
	if _, err := Check(t.Context(), c, "1.2.2"); err == nil {
		t.Fatal("accepted a different asset")
	}
}

func TestRejectUntrustedAssetsAndRedirects(t *testing.T) {
	for _, asset := range []string{`{}`, `{"name":"PAPERLEAP.exe","state":"uploaded","size":12,"digest":"sha256:ab"}`, `{"name":"other.exe","state":"uploaded","size":4,"digest":"sha256:` + strings.Repeat("0", 64) + `"}`} {
		c := Client()
		c.Transport = transport(func(*http.Request) (*http.Response, error) {
			return response(`{"tag_name":"v2.0.0","assets":[` + asset + `]}`), nil
		})
		if _, err := Check(t.Context(), c, "1.0.0"); err == nil {
			t.Fatal(asset)
		}
	}
	for _, dest := range []string{"http://release-assets.githubusercontent.com/file", "https://example.org/file", "https://github.com.attacker.invalid/file"} {
		c := Client()
		c.Transport = transport(func(req *http.Request) (*http.Response, error) {
			if req.URL.Host != "github.com" {
				t.Fatal("unexpected request", req.URL)
			}
			res := response("")
			res.StatusCode = 302
			res.Header = http.Header{"Location": {dest}}
			return res, nil
		})
		if _, err := fetch(t.Context(), c, http.MethodGet, downloads+"v1.0.0/PAPERLEAP.exe"); err == nil {
			t.Fatal(dest)
		}
	}
}

func release(data []byte) *Release {
	hash := sha256.Sum256(data)
	return &Release{Tag: "v2.0.0", Size: int64(len(data)), digest: hash[:]}
}

func TestDownloadRejectsChangedOrIncompleteFiles(t *testing.T) {
	dir := t.TempDir()
	exe := filepath.Join(dir, "阅读器.exe")
	r := release([]byte("data"))
	for _, body := range []string{"dat", "xxxx", "data!", "data"} {
		client := Client()
		client.Transport = transport(func(req *http.Request) (*http.Response, error) {
			if req.URL.String() != downloads+"v2.0.0/PAPERLEAP.exe" {
				t.Fatal(req.URL)
			}
			return response(body), nil
		})
		pct := 0
		path, err := r.Download(t.Context(), client, exe, func(n int) { pct = n })
		if body != "data" {
			files, _ := os.ReadDir(dir)
			if !errors.Is(err, errIntegrity) || len(files) != 0 {
				t.Fatal(body, files, err)
			}
		} else {
			if err != nil || pct != 100 {
				t.Fatal(err, pct)
			}
			if err := os.WriteFile(path, []byte("xxxx"), 0600); err != nil {
				t.Fatal(err)
			}
			if err := r.Install(exe, path); !errors.Is(err, errIntegrity) {
				t.Fatal(err)
			}
		}
	}
}

func TestFailedStartRestoresExecutable(t *testing.T) {
	dir := t.TempDir()
	exe, staged := filepath.Join(dir, "reader.exe"), filepath.Join(dir, "update.tmp")
	invalid := []byte("not executable")
	if err := os.WriteFile(exe, []byte("old"), 0600); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(staged, invalid, 0600); err != nil {
		t.Fatal(err)
	}
	err := release(invalid).Install(exe, staged)
	got, _ := os.ReadFile(exe)
	if err == nil || !strings.Contains(err.Error(), "已恢复旧版") || string(got) != "old" {
		t.Fatal(err, string(got))
	}
}

// Run a copy of the test binary twice to exercise replacement of a live
// Windows image, including paths with spaces and non-ASCII characters.
func TestMain(m *testing.M) {
	exe, err := os.Executable()
	if err != nil || exe != os.Getenv("PAPERLEAP_INSTALL_TEST") {
		os.Exit(m.Run())
	}
	if os.Getenv(backupEnv) != "" {
		cleanup := CleanupOnReady(exe)
		for range 100 {
			cleanup()
			entries, _ := os.ReadDir(filepath.Dir(exe))
			if len(entries) == 1 {
				break
			}
			time.Sleep(20 * time.Millisecond)
		}
		if err := os.WriteFile(exe+".started", nil, 0600); err != nil {
			panic(err)
		}
		return
	}
	data, err := os.ReadFile(exe + ".tmp")
	if err != nil {
		panic(err)
	}
	if err := release(data).Install(exe, exe+".tmp"); err != nil {
		panic(err)
	}
}

func TestRunningExecutableRestarts(t *testing.T) {
	dir := t.TempDir()
	dest := filepath.Join(dir, "我的 阅读器.exe")
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	data, err := os.ReadFile(self)
	if err != nil {
		t.Fatal(err)
	}
	for _, path := range []string{dest, dest + ".tmp"} {
		if err := os.WriteFile(path, data, 0700); err != nil {
			t.Fatal(err)
		}
	}
	ctx, cancel := context.WithTimeout(t.Context(), 10*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, dest)
	cmd.Env = append(os.Environ(), "PAPERLEAP_INSTALL_TEST="+dest, backupEnv+"=")
	if out, err := cmd.CombinedOutput(); err != nil {
		t.Fatalf("%s %v", out, err)
	}
	for ctx.Err() == nil {
		if _, err := os.Stat(dest + ".started"); err == nil {
			entries, _ := os.ReadDir(dir)
			if len(entries) != 2 {
				t.Fatal(entries)
			}
			return
		}
		time.Sleep(30 * time.Millisecond)
	}
	t.Fatal("updated process did not start")
}
