package main

import (
	"context"
	"crypto/sha256"
	"fmt"
	"image/png"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/egoist/mygo/ui"

	"paperleap/reader/library"
)

type updateTransport func(*http.Request) (*http.Response, error)

func (fn updateTransport) RoundTrip(req *http.Request) (*http.Response, error) { return fn(req) }

func TestUpdateDialogBackgroundDownloadAndCancel(t *testing.T) {
	dir := t.TempDir()
	t.Setenv("PAPERLEAP_DATA_DIR", dir)
	db, err := library.Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(t.Context())
	v := newViewer(ctx, db, dir)
	v.initOnline()
	queue := make(chan func(), 128)
	v.dispatch = func(fn func()) { queue <- fn }
	u := &v.updates
	u.version, u.exe = "0.5.4", filepath.Join(dir, "PAPERLEAP.exe")
	var downloads int
	data := strings.Repeat("example", 150000)
	started := make(chan struct{})
	u.client.Transport = updateTransport(func(req *http.Request) (*http.Response, error) {
		body := fmt.Sprintf(`{"tag_name":"v0.6.0","body":"• 优化双页阅读和章节切换。\n• 提升本地书库的封面加载速度。","assets":[{"name":"PAPERLEAP.exe","size":%d,"state":"uploaded","digest":"sha256:%x"}]}`, len(data), sha256.Sum256([]byte(data)))
		if req.URL.Host == "github.com" {
			downloads++
			if downloads == 1 {
				close(started)
				<-req.Context().Done()
				return nil, req.Context().Err()
			}
			body = data
		}
		return &http.Response{StatusCode: 200, Body: io.NopCloser(strings.NewReader(body)), ContentLength: int64(len(body))}, nil
	})
	tt := ui.NewTester(v.view, 960, 600)
	defer func() { cancel(); tt.Close(); v.shutdown(); db.Flush(); u.discard() }()
	click := func(label string) {
		t.Helper()
		if err := tt.Click(label); err != nil {
			t.Fatalf("%s: %v %q", label, err, tt.Texts())
		}
		tt.Frame()
	}
	wait := func(phase updatePhase) {
		t.Helper()
		timeout := time.After(4 * time.Second)
		for u.phase.Peek() != phase {
			select {
			case fn := <-queue:
				fn()
			case <-timeout:
				t.Fatalf("stalled: %q", tt.Texts())
			}
			tt.Frame()
		}
	}
	click("检查更新")
	wait(available)
	if !tt.HasExactText("发现新版本 v0.6.0") || downloads != 0 {
		t.Fatal(tt.Texts())
	}
	if out := os.Getenv("PAPERLEAP_TEST_CAPTURE_DIR"); out != "" {
		tt.Advance(400 * time.Millisecond)
		f, err := os.Create(filepath.Join(out, "update-available.png"))
		if err != nil {
			t.Fatal(err)
		}
		defer f.Close()
		if err := png.Encode(f, tt.Image()); err != nil {
			t.Fatal(err)
		}
	}
	click("启动时自动检查更新")
	if !db.Preferences().DisableUpdateCheck {
		t.Fatal("automatic checks still enabled")
	}
	click("下载更新")
	select {
	case <-started:
	case <-time.After(4 * time.Second):
		t.Fatal("download did not start")
	}
	click("取消下载")
	wait(available)
	click("下载更新")
	click("后台下载")
	wait(readyToInstall)
	if v.dialog.Peek() != "" || u.restart || downloads != 2 {
		t.Fatal("reopened or restarted without consent")
	}
	click("重启更新")
	if !tt.HasExactText("重启并更新") {
		t.Fatal(tt.Texts())
	}
	click("稍后再说")
	path := u.staged
	if err := u.finish(nil); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(path); path == "" || !os.IsNotExist(err) {
		t.Fatal(path, err)
	}
}
