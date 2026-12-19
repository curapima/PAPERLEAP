package online

import (
	"bytes"
	"context"
	"errors"
	"image"
	"image/png"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"paperleap/reader"
)

func TestShelfPreservesLegacyMetadataAndProgress(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "online-shelf.json")
	old := []byte(`{"Version":1,"Entries":[{"SourceId":"test","SourceName":"测试","Website":"https://example.org/","Comic":{"Id":"1","Title":"已收藏","CoverUrl":null},"AddedAt":"2026-03-01T00:00:00.0123456+08:00","IsOnShelf":true,"Progress":null}]}`)
	if err := os.WriteFile(path, old, 0600); err != nil {
		t.Fatal(err)
	}
	shelf := OpenShelf(dir)
	src := &Source{ID: "test"}
	if len(shelf.Books()) != 1 || len(shelf.Recent()) != 0 {
		t.Fatal(shelf.Warning())
	}
	book := Comic{ID: "2", Title: "未收藏"}
	latest := Progress{ChapterID: "3", Group: "book", PageIndex: 88, PageCount: 6, ReadAt: time.Now().UTC()}
	if err := shelf.Record(src, book, latest); err != nil {
		t.Fatal(err)
	}
	if err := shelf.Record(src, book, Progress{ReadAt: latest.ReadAt.Add(-time.Hour)}); err != nil {
		t.Fatal(err)
	}
	if len(shelf.Books()) != 1 || len(shelf.Recent()) != 1 {
		t.Fatal("reading added a book to the shelf")
	}
	if err := shelf.Set(src, book, true); err != nil {
		t.Fatal(err)
	}
	if err := shelf.Set(src, book, false); err != nil {
		t.Fatal(err)
	}
	if err := shelf.Close(); err != nil {
		t.Fatal(err)
	}
	shelf = OpenShelf(dir)
	defer shelf.Close()
	p := shelf.Find(src.ID, book.ID).Progress
	if p == nil || p.PageIndex != 5 || p.ChapterID != "3" || len(shelf.Books()) != 1 {
		t.Fatalf("bad resume after restart: %+v", p)
	}
	i, page, err := Resume([]Chapter{{ID: "3", Group: "chapter"}, {ID: "3", Group: "book"}}, p)
	if err != nil || i != 1 || page != 5 {
		t.Fatal(i, page, err)
	}
	if _, _, err = Resume([]Chapter{{ID: "3", Group: "chapter"}}, p); err == nil {
		t.Fatal("silently selected wrong group")
	}
}
func TestCorruptShelfRecoveryRetainsBackupAndProtectsUnknownData(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "online-shelf.json")
	fail := func(err error) {
		t.Helper()
		if err != nil {
			t.Fatal(err)
		}
	}
	fail(os.WriteFile(path, []byte("{"), 0600))
	shelf := OpenShelf(dir)
	src := &Source{ID: "test"}
	if shelf.Set(src, Comic{ID: "c"}, true) == nil {
		t.Fatal("corrupt file was writable")
	}
	fail(shelf.Close())
	if data, _ := os.ReadFile(path); string(data) != "{" {
		t.Fatal("damaged original changed")
	}
	backup := "{\"Version\":1,\"Entries\":[]}"
	fail(os.WriteFile(path+".bak", []byte(backup), 0600))
	shelf = OpenShelf(dir)
	fail(shelf.Set(src, Comic{ID: "c"}, true))
	fail(shelf.Close())
	if data, _ := os.ReadFile(path + ".bak"); string(data) != backup {
		t.Fatal("overwrote good backup with corrupt data")
	}
}

func TestIndexScopeMatchesSystemTextJson(t *testing.T) {
	got := scopeID("komiic-cn", "测试+🌻", Settings{APIBaseURL: "https://komiic.cc/", Authorization: "test+token"})
	if got != "84BEBCA66B9CCFABC6D27D47DB2E532A6D6C8E2251C594D74155D02E64E37B6E" {
		t.Fatal(got)
	}
}

type storeTransport func(*http.Request) *http.Response

func (f storeTransport) RoundTrip(req *http.Request) (*http.Response, error) { return f(req), nil }
func storeResponse(kind string, data []byte) *http.Response {
	return &http.Response{StatusCode: 200, Header: http.Header{"Content-Type": {kind}}, Body: io.NopCloser(bytes.NewReader(data))}
}
func pageImage(t *testing.T) []byte {
	var b bytes.Buffer
	if err := png.Encode(&b, image.NewRGBA(image.Rect(0, 0, 8, 16))); err != nil {
		t.Fatal(err)
	}
	return b.Bytes()
}

func TestChapterDownloadResumesOfflineWithEncryptedIndexes(t *testing.T) {
	dir := t.TempDir()
	s := NewStore(dir)
	s.budget = 0
	s.standard.interval = 0
	src := Sources("")[0]
	if err := src.Configure(Settings{APIBaseURL: src.Website, Authorization: "accountA"}); err != nil {
		t.Fatal(err)
	}
	img := pageImage(t)
	api, images := 0, 0
	src.client.Transport = storeTransport(func(req *http.Request) *http.Response {
		if req.URL.Path == "/api/query" {
			api++
			data, _ := io.ReadAll(req.Body)
			if bytes.Contains(data, []byte("chaptersByComicId")) {
				return storeResponse("application/json", []byte(`{"data":{"chaptersByComicId":[{"id":"c","type":"chapter","serial":"1"}]}}`))
			}
			return storeResponse("application/json", []byte(`{"data":{"imagesByChapterId":[{"id":1,"kid":"secret_link_1"},{"id":2,"kid":"secret_link_2"}]}}`))
		}
		images++
		return storeResponse("image/png", img)
	})
	ctx := t.Context()
	if _, err := s.Chapters(ctx, src, "book", false); err != nil {
		t.Fatal(err)
	}
	first, cancel := context.WithCancel(ctx)
	defer cancel()
	err := s.Download(first, src, "book", "c", func(done, n int) {
		if done == 1 {
			cancel()
		}
	})
	if !errors.Is(err, context.Canceled) || images != 1 {
		t.Fatal(err, images)
	}
	if err = s.Download(ctx, src, "book", "c", nil); err != nil {
		t.Fatal(err)
	}
	if api != 2 || images != 2 {
		t.Fatal("index or image redownloaded", api, images)
	}
	files, err := os.ReadDir(filepath.Join(s.dir, "indexes"))
	if err != nil || len(files) != 2 {
		t.Fatal(err, files)
	}
	for _, file := range files {
		data, err := os.ReadFile(filepath.Join(s.dir, "indexes", file.Name()))
		if err != nil || bytes.Contains(data, []byte("secret_link")) || bytes.Contains(data, []byte("accountA")) {
			t.Fatal("plaintext index", err)
		}
	}
	src.client.Transport = storeTransport(func(req *http.Request) *http.Response {
		return &http.Response{StatusCode: 403, Body: http.NoBody}
	})
	s = NewStore(dir)
	if _, err = s.Pages(ctx, src, "book", "c", true); err == nil {
		t.Fatal("refresh succeeded offline")
	}
	if _, err := s.Chapters(ctx, src, "book", false); err != nil {
		t.Fatal(err)
	}
	pages, err := s.Pages(ctx, src, "book", "c", false)
	if err != nil || s.Downloaded(pages) != 2 {
		t.Fatal(err, s.Downloaded(pages))
	}
	doc, err := s.NewDocument(src, pages)
	if err != nil {
		t.Fatal(err)
	}
	defer doc.Close()
	if _, err = doc.Render(ctx, reader.FullPage(1, 128)); err != nil {
		t.Fatal(err)
	}
	if err = src.Configure(src.Default); err != nil {
		t.Fatal(err)
	}
	if len(s.CachedPages(src, "book", "c")) != 0 {
		t.Fatal("account indexes mixed")
	}
	if err = s.Remove(pages); err != nil || s.Downloaded(pages) != 0 {
		t.Fatal("remove failed", err)
	}
	if s.offline(Page{OfflineKey: "../" + strings.Repeat("0", 61)}) != "" {
		t.Fatal("unsafe path")
	}
}

func TestVisibleAndPrefetchShareTransferAndDiskBudget(t *testing.T) {
	src := Sources("")[0]
	data := pageImage(t)
	var count atomic.Int32
	src.client.Transport = storeTransport(func(req *http.Request) *http.Response { count.Add(1); return storeResponse("image/png", data) })
	s := NewStore(t.TempDir())
	s.budget = int64(len(data))
	ctx := t.Context()
	p := Page{URL: "https://example.org/p"}
	var group sync.WaitGroup
	for i := range 12 {
		group.Go(func() {
			_, err := s.Image(ctx, src, p, reader.Priority(1+i%2))
			if err != nil {
				t.Error(err)
			}
		})
	}
	group.Wait()
	if count.Load() != 1 || len(s.pending) != 0 {
		t.Fatal(count.Load(), len(s.pending))
	}
	if _, err := s.Image(ctx, src, Page{URL: p.URL + "2"}, reader.Visible); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(filepath.Join(s.dir, imageKey(src.ID, p))); !os.IsNotExist(err) {
		t.Fatal("oldest entry still present")
	}
}

func TestRetryRepairsOnlyMatchingCorruptOfflineBytes(t *testing.T) {
	src := Sources("")[0]
	s := NewStore(t.TempDir())
	data := pageImage(t)
	broken := data[:33]
	if _, err := reader.ImageSize(broken); err != nil {
		t.Fatal(err)
	}
	p := Page{URL: "https://example.org/page", OfflineKey: hashText("test")}
	if err := writeAtomic(s.offline(p), broken); err != nil {
		t.Fatal(err)
	}
	if err := writeAtomic(filepath.Join(s.dir, imageKey(src.ID, p)), broken); err != nil {
		t.Fatal(err)
	}
	var requests atomic.Int32
	src.client.Transport = storeTransport(func(*http.Request) *http.Response {
		if requests.Add(1) == 1 {
			return storeResponse("image/png", broken)
		}
		return storeResponse("image/png", data)
	})
	doc, err := s.NewDocument(src, []Page{p})
	if err != nil {
		t.Fatal(err)
	}
	defer doc.Close()
	render := func() error { _, err := doc.Render(t.Context(), reader.FullPage(0, 128)); return err }
	if render() == nil || render() == nil {
		t.Fatal("truncated image unexpectedly succeeded")
	}
	if !bytes.Equal(readImageFile(s.offline(p)), broken) {
		t.Fatal("failed retry overwrote the existing file")
	}
	if err := render(); err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(readImageFile(s.offline(p)), data) {
		t.Fatal("offline file was not repaired")
	}
	s.rejectImage(src.ID, p, broken)
	if _, err := s.Image(t.Context(), src, p, reader.Visible); err != nil || requests.Load() != 2 {
		t.Fatal("late error invalidated fresh data", err)
	}
}
