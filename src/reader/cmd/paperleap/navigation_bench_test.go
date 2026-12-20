package main

import (
	"context"
	"testing"
	"time"

	"github.com/egoist/mygo/ui"
	"paperleap/reader"
	"paperleap/reader/library"
)

// Measure the viewer through bitmap publication, including any event queue
// handoff. No desktop or GPU presentation is included in this number.
func BenchmarkViewerCachedTurn(b *testing.B) {
	v, drain := benchmarkViewer(b)
	v.viewport = viewport{w: 1280, h: 900, scale: 1.5}
	for _, page := range []int{0, 2, 0} {
		v.anchor = page
		v.render(false, true)
		drain()
	}
	b.ReportAllocs()
	posted := 0
	for b.Loop() {
		v.jump(2 - v.anchor)
		if v.busy {
			posted++
			drain()
		}
		if v.surface.Anchor != v.anchor || v.surface.CacheHits != 2 {
			b.Fatal("not a cached spread")
		}
	}
	b.ReportMetric(float64(posted)/float64(b.N), "async/turn")
}

// Four quick changes separated by one MyGo test frame. Count the extra
// frames required for the final page to stop moving after the last input.
func BenchmarkRapidTurns(b *testing.B) {
	v, drain := benchmarkViewer(b)
	tt := ui.NewTester(v.view, 1280, 900)
	defer tt.Close()
	for _, page := range []int{0, 2, 4, 6, 8, 0} {
		v.anchor = page
		v.render(false, true)
		drain()
		tt.Frame()
	}
	tt.Advance(300 * time.Millisecond)
	frames := 0
	b.ReportAllocs()
	for b.Loop() {
		back := v.anchor != 0
		for range 4 {
			v.step(back)
			drain()
			tt.Frame()
		}
		for n := 0; len(v.slide.previous.Pages) > 0; n++ {
			if n > 30 {
				b.Fatal("animation did not settle")
			}
			tt.Frame()
			frames++
		}
		if v.surface.Anchor != v.anchor || (v.anchor != 0 && v.anchor != 8) {
			b.Fatal("unexpected final page")
		}
	}
	b.ReportMetric(float64(frames)/float64(b.N), "extra-frames/burst")
}

func benchmarkViewer(b *testing.B) (*viewer, func()) {
	b.Helper()
	doc, err := reader.OpenImages("demo")
	if err != nil {
		b.Fatal(err)
	}
	s, err := reader.NewSession(doc, reader.Options{})
	if err != nil {
		doc.Close()
		b.Fatal(err)
	}
	db, err := library.Open(b.TempDir())
	if err != nil {
		s.Close()
		b.Fatal(err)
	}
	ctx, cancel := context.WithCancel(b.Context())
	queue := make(chan func(), 64)
	v := newViewer(ctx, db, b.TempDir())
	v.dispatch = func(fn func()) {
		select {
		case queue <- fn:
		case <-ctx.Done():
		}
	}
	v.layout = reader.Layout{Order: reader.ReadingOrder{Double: true}, Zoom: 1}
	v.screen.Set(readingScreen)
	v.session = s
	b.Cleanup(func() {
		cancel()
		s.Close()
		if v.statsTimer != nil {
			v.statsTimer.Stop()
		}
		if v.nextResize != nil {
			v.nextResize.Stop()
		}
		db.Flush()
	})
	return v, func() {
		for v.busy {
			select {
			case fn := <-queue:
				fn()
			case <-time.After(5 * time.Second):
				b.Fatal("turn stalled")
			}
		}
		if v.problem != "" {
			b.Fatal(v.problem)
		}
	}
}
