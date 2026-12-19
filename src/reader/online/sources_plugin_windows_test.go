package online

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// A temporary copy of this test executable serves as a standalone native
// source. Exercise real redirected pipes, process exit, and cancellation.
func TestMain(m *testing.M) {
	if filepath.Base(os.Args[0]) != "example.Source.exe" {
		os.Exit(m.Run())
	}
	var req pluginRequest
	if len(os.Args) != 1 || json.NewDecoder(os.Stdin).Decode(&req) != nil || req.Version != 1 {
		os.Exit(1)
	}
	switch req.Action {
	case "search":
		switch req.Keyword {
		case "hang":
			time.Sleep(1 * time.Minute)
		case "overflow":
			fmt.Print(strings.Repeat("x", maxDocument+1))
		case "invalid":
			fmt.Print("invalid")
		default:
			_ = json.NewEncoder(os.Stdout).Encode(pluginResponse{Comics: []Comic{{ID: "test", Title: req.Keyword}}})
		}
	case "chapters":
		fmt.Print(`{"chapters":[{"id":"ch","title":"第一话"}]}`)
	case "pages":
		if req.ChapterID == "bad" {
			fmt.Print(`{"pages":[{"id":"1","url":"file:///local"}]}`)
		} else {
			fmt.Print(`{"pages":[{"id":"1","url":"https://cdn.test/1.png","headers":{"Referer":"https://source.test/"}}]}`)
		}
	default:
		os.Exit(2)
	}
	os.Exit(0)
}

func installPlugin(t *testing.T, root, id, manifest string) string {
	t.Helper()
	dir := filepath.Join(root, "plugins", id)
	if err := os.MkdirAll(dir, 0700); err != nil {
		t.Fatal(err)
	}
	prefix := filepath.Join(dir, id+".Source")
	if err := os.WriteFile(prefix+".json", []byte(manifest), 0600); err != nil {
		t.Fatal(err)
	}
	return prefix + ".exe"
}

func TestManifestIsPassiveAndCannotReplaceBuiltins(t *testing.T) {
	root := t.TempDir()
	for _, id := range []string{"komiic", "foo", "bad", "empty", "different"} {
		meta := fmt.Sprintf(`{"version":1,"id":%q,"name":"test","website":"https://source.test/"}`, id)
		switch id {
		case "bad":
			meta = strings.Replace(meta, "https://", "http://", 1)
		case "different":
			meta = strings.Replace(meta, "different", "abc", 1)
		}
		path := installPlugin(t, root, id, meta)
		if id == "empty" {
			continue
		}
		if err := os.WriteFile(path, []byte("not a program"), 0600); err != nil {
			t.Fatal(err)
		}
	}
	sources := Sources(root)
	if len(sources) != 17 || sources[16].ID != "foo" || !sources[16].External || sources[1].External {
		t.Fatal("unexpected plugin set", sources)
	}
	s := sources[16]
	if _, _, err := s.Search(t.Context(), "", 0, 20); err == nil || !strings.Contains(err.Error(), "确认") {
		t.Fatal("missing consent gate", err)
	}
	if !sources[1].ConfirmPlugin() {
		t.Fatal("built-in source requested trust")
	}
}

func TestNativeSourceProcessProtocolAndBounds(t *testing.T) {
	root := filepath.Join(t.TempDir(), "目录 with spaces")
	path := installPlugin(t, root, "example", `{"version":1,"id":"example","name":"测试","website":"https://source.test/"}`)
	exe, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	in, err := os.Open(exe)
	if err != nil {
		t.Fatal(err)
	}
	defer in.Close()
	out, err := os.Create(path)
	if err != nil {
		t.Fatal(err)
	}
	_, copyErr := io.Copy(out, in)
	if err = out.Close(); err != nil || copyErr != nil {
		t.Fatal(err, copyErr)
	}
	list := Sources(root)
	s := list[len(list)-1]
	if s.ID != "example" {
		t.Fatal("missing program")
	}
	s.plugin.trusted.Store(true)
	ctx := t.Context()
	q := "一 & 二 \"三\""
	results, more, err := s.Search(ctx, q, 0, 20)
	if err != nil || more || len(results) != 1 || results[0].Title != q {
		t.Fatal(results, more, err)
	}
	chapters, err := s.Chapters(ctx, "test")
	if err != nil || len(chapters) != 1 || chapters[0].Group != "章节" {
		t.Fatal(chapters, err)
	}
	pages, err := s.Pages(ctx, "test", "ch")
	if err != nil || len(pages) != 1 || pages[0].URL != "https://cdn.test/1.png" {
		t.Fatal(pages, err)
	}
	if _, err = s.Pages(ctx, "test", "bad"); err == nil {
		t.Fatal("file URL accepted")
	}
	if _, _, err = s.Search(ctx, "overflow", 0, 10); err == nil || !strings.Contains(err.Error(), "8 MiB") {
		t.Fatal("no output limit", err)
	}
	if _, _, err = s.Search(ctx, "invalid", 0, 10); !errors.Is(err, errFormat) {
		t.Fatal("malformed JSON", err)
	}
	timed, cancel := context.WithTimeout(ctx, 150*time.Millisecond)
	defer cancel()
	if _, _, err = s.Search(timed, "hang", 0, 10); !errors.Is(err, context.DeadlineExceeded) {
		t.Fatal("cancellation", err)
	}
	if err = os.WriteFile(path, []byte("replaced"), 0600); err != nil {
		t.Fatal(err)
	}
	if _, _, err = s.Search(ctx, "", 0, 10); err == nil || !strings.Contains(err.Error(), "变更") {
		t.Fatal("changed source", err)
	}
}
