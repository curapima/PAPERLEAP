package reader

import (
	"archive/zip"
	"bytes"
	"fmt"
	"image"
	"image/color"
	"image/png"
	"os"
	"path/filepath"
	"testing"
)

// Drive the real local reader through a book larger than its cache. Each
// source has a unique center color to catch a stale frame with a valid size.
func TestCBZReadingSessionUnderCachePressure(t *testing.T) {
	const pages = 80
	var data bytes.Buffer
	z := zip.NewWriter(&data)
	for n := pages - 1; n >= 0; n-- {
		entry, err := z.Create(fmt.Sprintf("chapter/p%d.png", n+1))
		if err != nil {
			t.Fatal(err)
		}
		img := image.NewGray(image.Rect(0, 0, 64+n%3, 96))
		for i := range img.Pix {
			img.Pix[i] = byte(n + 40)
		}
		if err := png.Encode(entry, img); err != nil {
			t.Fatal(err)
		}
	}
	if err := z.Close(); err != nil {
		t.Fatal(err)
	}
	file := filepath.Join(t.TempDir(), "第 1 卷.cbz")
	if err := os.WriteFile(file, data.Bytes(), 0600); err != nil {
		t.Fatal(err)
	}
	doc, err := Open(file, "")
	if err != nil {
		t.Fatal(err)
	}
	session, err := NewSession(doc, Options{Workers: 3, CacheBytes: 1 << 20})
	if err != nil {
		doc.Close()
		t.Fatal(err)
	}
	defer session.Close()
	l := Layout{Width: 320, Height: 224, Fullscreen: true, Order: ReadingOrder{Double: true, RTL: true, CoverSingle: true}}
	check := func(page int, backward bool) {
		t.Helper()
		result := completed(t, testNavigate(t, session, page, l, backward))
		expected := l.Order.Spread(page, pages)
		if result.Anchor != expected.Anchor || len(result.Slots) != len(expected.Pages) {
			t.Fatal(result)
		}
		for i, slot := range result.Slots {
			n := expected.Pages[i]
			img := slot.Image
			got := img.RGBAAt(img.Rect.Dx()/2, img.Rect.Dy()/2)
			v := uint8(n + 40)
			if slot.Request.Page != n || got != (color.RGBA{v, v, v, 255}) {
				t.Fatalf("page %d has %v", n, got)
			}
		}
		if stats := session.Engine().Stats(); stats.Bytes > stats.Budget {
			t.Fatal(stats)
		}
	}
	for p := 0; ; {
		check(p, false)
		next := l.Order.Step(p, pages, false)
		if next == p {
			break
		}
		p = next
	}
	if session.Engine().Stats().Evictions == 0 {
		t.Fatal("cache pressure not exercised")
	}
	for _, p := range []int{42, 15, 8, 4, 2, 0} {
		check(p, true)
	}
	for i := range 100 {
		testNavigate(t, session, i*17%pages, l, false)
	}
	l.DPI = 1.25
	l.Zoom = 1.75
	check(37, false)
	session.Suspend()
	check(38, true)
	if err := session.Close(); err != nil {
		t.Fatal(err)
	}
	if err := os.Remove(file); err != nil {
		t.Fatal("archive handle leaked:", err)
	}
}
