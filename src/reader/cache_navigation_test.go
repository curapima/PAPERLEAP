package reader

import (
	"archive/zip"
	"bytes"
	"context"
	"io"
	"os"
	"path/filepath"
	"testing"
)

func TestReadySpreadRequiresEverySlotAndExactLayout(t *testing.T) {
	dir := t.TempDir()
	for _, name := range []string{"a.png", "b.png"} {
		if err := os.WriteFile(filepath.Join(dir, name), imageFixture(t, 60, 90, "png"), 0600); err != nil {
			t.Fatal(err)
		}
	}
	doc, err := OpenImages(dir)
	if err != nil {
		t.Fatal(err)
	}
	session, err := NewSession(doc, Options{})
	if err != nil {
		doc.Close()
		t.Fatal(err)
	}
	defer session.Close()
	l := Layout{Width: 900, Height: 572, Order: ReadingOrder{Double: true}}
	spread := l.Order.Spread(0, 2)
	sizes := make([]Size, 2)
	for i := range sizes {
		sizes[i], err = doc.Size(t.Context(), i)
		if err != nil {
			t.Fatal(err)
		}
	}
	f, err := l.Plan(spread, sizes)
	if err != nil {
		t.Fatal(err)
	}
	first, err := session.Engine().Render(t.Context(), f.Slots[0].Request)
	if err != nil {
		t.Fatal(err)
	}
	partial := testNavigate(t, session, 0, l, false)
	if partial.Ready {
		t.Fatal("partial hit marked ready")
	}
	got := completed(t, partial)
	if got.CacheHits != 1 || session.Engine().Stats().Hits != 1 || got.Slots[0].Image != first {
		t.Fatal("double counted a partial hit", got, session.Engine().Stats())
	}
	l.Order.RTL = true
	hit := testNavigate(t, session, 0, l, false)
	if !hit.Ready || len(hit.Updates) != 1 || session.Current(partial) {
		t.Fatal("warm spread not synchronously available")
	}
	result := completed(t, hit)
	if result.CacheHits != 2 || result.Slots[1].Image != first || result.Slots[0].Request.Page != 1 {
		t.Fatal(result)
	}
	if _, open := <-hit.Updates; open {
		t.Fatal("unexpected extra update")
	}
	l.Filters = Monochrome
	if testNavigate(t, session, 0, l, false).Ready {
		t.Fatal("incorrect filter hit")
	}
	session.Suspend()
	if session.Current(hit) {
		t.Fatal("stale ready turn")
	}
}

func TestReadyOnlineSpreadSurvivesEncodedEviction(t *testing.T) {
	data := imageFixture(t, 72, 93, "png")
	c, err := NewChapter([]Size{{}}, func(context.Context, int, Priority) ([]byte, error) { return data, nil }, ChapterOptions{ByteBudget: 1})
	if err != nil {
		t.Fatal(err)
	}
	s, err := NewSession(c, Options{})
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	l := Layout{Width: 320, Height: 470}
	f := completed(t, testNavigate(t, s, 0, l, false))
	next := testNavigate(t, s, 0, l, false)
	if !next.Ready || completed(t, next).Slots[0].Image != f.Slots[0].Image {
		t.Fatal("online page unnecessarily reloaded")
	}
}

func TestRefiningSameSpreadSkipsPreviewAndRespectsNativeInput(t *testing.T) {
	dir := t.TempDir()
	if err := os.WriteFile(filepath.Join(dir, "a.png"), imageFixture(t, 300, 450, "png"), 0600); err != nil {
		t.Fatal(err)
	}
	doc, err := OpenImages(dir)
	if err != nil {
		t.Fatal(err)
	}
	ai, _ := NewAI("", nil, nil)
	defer ai.Close()
	s, err := NewSession(doc, Options{AI: ai})
	if err != nil {
		doc.Close()
		t.Fatal(err)
	}
	defer s.Close()
	l := Layout{Width: 300, Height: 450, Filters: ComicHD}
	turn := testNavigate(t, s, 0, l, false)
	preview := engineWait(t, turn.Updates)
	if !preview.Preview {
		t.Fatal("first page missing preview")
	}
	_ = completed(t, turn)
	if stats := s.Engine().Stats(); stats.Hits != 1 || stats.Misses != 2 {
		t.Fatal("model did not reuse exact preview", stats)
	}
	l.SkipPreview = true
	l.Zoom = 2
	next := testNavigate(t, s, 0, l, false)
	final := completed(t, next)
	if final.Slots[0].Image.Rect.Dx() != 600 || s.Engine().Stats().Misses != 3 {
		t.Fatal("refinement produced extra preview", s.Engine().Stats())
	}
	l.Filters = 0
	raw := completed(t, testNavigate(t, s, 0, l, false))
	r := raw.Slots[0].Request
	r.Flags |= ComicHD
	r.nativeInput = true
	if s.Engine().cachedAIInput(r) != nil {
		t.Fatal("upscaled bitmap replaced native input")
	}
}

func TestZipRawCacheReusesVerifiedBytesAndEvictsOldEntries(t *testing.T) {
	var buf bytes.Buffer
	z := zip.NewWriter(&buf)
	data := imageFixture(t, 200, 240, "png")
	for _, name := range []string{"01.png", "02.png", "03.png"} {
		f, err := z.Create(name)
		if err != nil {
			t.Fatal(err)
		}
		if _, err = f.Write(data); err != nil {
			t.Fatal(err)
		}
	}
	if err := z.Close(); err != nil {
		t.Fatal(err)
	}
	path := filepath.Join(t.TempDir(), "book.cbz")
	writeImageFixture(t, path, buf.Bytes())
	doc, err := OpenImages(path)
	if err != nil {
		t.Fatal(err)
	}
	defer doc.Close()
	d := doc.(*imageDocument)
	cache := d.zipRaw
	cache.budget = 2 * len(data)
	var opens [3]int
	for i, page := range d.pages {
		open := page.open
		page.open = func() (io.ReadCloser, error) { opens[i]++; return open() }
	}
	for n, index := range []int{0, 1, 0, 2, 0, 1} {
		if _, err := doc.Render(t.Context(), FullPage(index, 128+n)); err != nil {
			t.Fatal(err)
		}
	}
	if opens != [3]int{1, 2, 1} || cache.used > cache.budget {
		t.Fatal("unexpected entry reads", opens, cache.used)
	}
	cache.put(9, make([]byte, cache.budget+1))
	if _, ok := cache.get(9); ok {
		t.Fatal("oversize cache entry")
	}
	if err := doc.Close(); err != nil {
		t.Fatal(err)
	}
	if cache.used != 0 || cache.recent.Len() != 0 || len(cache.entries) != 0 {
		t.Fatal("close retained encoded pages")
	}
}
