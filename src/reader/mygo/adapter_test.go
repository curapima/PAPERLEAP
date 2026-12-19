package mygo

import (
	"image"
	"image/color"
	"image/png"
	"os"
	"path/filepath"
	"testing"
	"time"

	"github.com/egoist/mygo/ui"
	"paperleap/reader"
)

func TestMyGoRendersLatestSpreadAndDropsStalePost(t *testing.T) {
	dir := t.TempDir()
	for i, c := range []color.RGBA{{245, 50, 20, 255}, {10, 30, 240, 255}} {
		img := image.NewRGBA(image.Rect(0, 0, 1, 1))
		img.SetRGBA(0, 0, c)
		f, err := os.Create(filepath.Join(dir, []string{"a.png", "b.png"}[i]))
		if err != nil {
			t.Fatal(err)
		}
		if err = png.Encode(f, img); err != nil {
			t.Fatal(err)
		}
		if err = f.Close(); err != nil {
			t.Fatal(err)
		}
	}
	doc, err := reader.Open(dir, "")
	if err != nil {
		t.Fatal(err)
	}
	s, err := reader.NewSession(doc, reader.Options{})
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	posted := make(chan func(), 6)
	publishCount := 0
	var surface Surface
	show := func(l reader.Layout) func() {
		t.Helper()
		err := Navigate(t.Context(), s, 0, l, false, func(fn func()) { posted <- fn }, func(sf Surface, err error) {
			if err != nil {
				t.Fatal(err)
			}
			surface = sf
			publishCount++
		})
		if err != nil {
			t.Fatal(err)
		}
		select {
		case fn := <-posted:
			return fn
		case <-time.After(5 * time.Second):
			t.Fatal("timed out waiting for frame")
			return nil
		}
	}
	stale := show(reader.Layout{Width: 128, Height: 128})
	latest := show(reader.Layout{Width: 280, Height: 128, Order: reader.ReadingOrder{Double: true, RTL: true}})
	latest()
	stale()
	if publishCount != 1 || len(surface.Pages) != 2 || surface.Pages[0].Number != 1 || surface.Gap != 24 {
		t.Fatalf("unexpected surface %+v", surface)
	}
	show(reader.Layout{Width: 280, Height: 128, Order: reader.ReadingOrder{Double: true, RTL: true}})()
	if surface.CacheHits != 2 {
		t.Fatalf("repeat turn had %d cached pages, want 2", surface.CacheHits)
	}
	// Exercise the real MyGo image renderer without creating an OS window.
	for i, page := range surface.Pages {
		shot := ui.Render(func() { ui.Image(page.Bitmap) }, 128, 128, 1)
		c := shot.RGBAAt(64, 64)
		if c.A != 255 || i == 0 && c.B < 230 || i == 1 && c.R < 230 {
			t.Fatalf("page %d rendered as %v", page.Number, c)
		}
	}
	closed := show(reader.Layout{Width: 128, Height: 128})
	s.Suspend()
	closed()
	if publishCount != 2 {
		t.Fatal("stale update escaped suspension")
	}
}
