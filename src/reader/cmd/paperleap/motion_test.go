package main

import (
	"context"
	"image"
	"image/color"
	"image/draw"
	"math"
	"testing"
	"time"

	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"
	"paperleap/reader"
	"paperleap/reader/library"
	bridge "paperleap/reader/mygo"
)

func TestSlideUsesFrameTimeAndLimitsJumps(t *testing.T) {
	start := time.Now()
	for _, step := range []time.Duration{6, 8, 16} {
		var slide pageSlide
		var prev float32
		for ms := time.Duration(0); ms < 180; ms += step {
			x := slide.advance(start.Add(ms * time.Millisecond))
			if x < prev || x-prev > .14 || (ms == 0 && x != 0) {
				t.Fatalf("at %d ms: %v -> %v", ms, prev, x)
			}
			if ms == 48 && math.Abs(float64(x)-.1754) > .001 {
				t.Fatalf("at 48 ms with %d ms frames: %v", step, x)
			}
			prev = x
		}
		if slide.advance(start.Add(slideDuration)) != 1 {
			t.Fatal("normal turn should finish on time")
		}
	}
	var slide pageSlide
	slide.advance(start)
	x := slide.advance(start.Add(40 * time.Millisecond))
	if x <= 0 || x > .04 {
		t.Fatalf("late first frame jumped to %v", x)
	}
	if slide.advance(start.Add(time.Second)) != 1 {
		t.Fatal("slide continued after a long pause")
	}
}

func TestSlideKeepsPreviewAndClipsWideMargins(t *testing.T) {
	page := func(c color.RGBA) bridge.Surface {
		img := image.NewRGBA(image.Rect(0, 0, 120, 160))
		draw.Draw(img, img.Bounds(), image.NewUniform(c), image.Point{}, draw.Src)
		return bridge.Surface{Pages: []bridge.Page{{Width: 120, Height: 160, Bitmap: ui.NewBitmap(img)}}}
	}
	red, blue, green := color.RGBA{R: 255, A: 255}, color.RGBA{B: 255, A: 255}, color.RGBA{G: 255, A: 255}
	v := &viewer{layout: reader.Layout{Zoom: 1}, surface: page(red)}
	tt := ui.NewTester(func() {
		v.stage = ui.Box().Style(s.Width(s.Fill), s.Height(s.Fill)).Draw(v.paint)
	}, 600, 200)
	defer tt.Close()
	for _, left := range []bool{true, false} {
		v.slide = pageSlide{previous: page(red), toLeft: left}
		v.surface = page(blue)
		v.surface.Preview = true
		v.stage.Repaint()
		tt.Frame()
		v.surface = page(green)
		v.stage.Repaint()
		for range 6 {
			tt.Frame()
		}
		mid := tt.Image()
		oldX, newX := 250, 350
		if !left {
			oldX, newX = newX, oldX
		}
		if mid.RGBAAt(oldX, 100) != red || mid.RGBAAt(newX, 100) != blue {
			t.Fatal("lost moving pages or replaced preview during the slide", left)
		}
		for _, x := range []int{180, 420} {
			if mid.RGBAAt(x, 100) != mid.RGBAAt(0, 100) {
				t.Fatal("page crossed the stationary margin", x)
			}
		}
		tt.Advance(slideDuration)
		if tt.Image().RGBAAt(300, 100) != green || len(v.slide.incoming.Pages) != 0 || tt.Animating() {
			t.Fatal("final bitmap did not replace the preview at rest")
		}
	}
}

func TestCoastUsesElapsedTimeAndStopsAtEdge(t *testing.T) {
	start := time.Now()
	run := func(dt time.Duration) *viewer {
		v := &viewer{coastTime: start, velocity: ui.Point{X: 17, Y: -22}, viewport: viewport{w: 200, h: 200}}
		for d := dt; d <= 96*time.Millisecond; d += dt {
			if !v.advanceCoast(start.Add(d), 1500, 1500) {
				t.Fatal("coast ended early")
			}
		}
		return v
	}
	slow, fast := run(16*time.Millisecond), run(8*time.Millisecond)
	if math.Abs(float64(slow.pan.X-fast.pan.X)) > .001 || math.Abs(float64(slow.pan.Y-fast.pan.Y)) > .001 || fast.pan.X < 30 || fast.pan.Y > -30 {
		t.Fatal(slow.pan, fast.pan)
	}
	if fast.advanceCoast(start.Add(104*time.Millisecond), 220, 220) || fast.pan != (ui.Point{X: 10, Y: -10}) || !fast.coastTime.IsZero() {
		t.Fatal("edge kept animating", fast.pan)
	}
	before := slow.pan
	if slow.advanceCoast(start.Add(time.Second), 1500, 1500) || slow.pan != before {
		t.Fatal("jump after pause")
	}
}

func TestScrubCoalescesAndCommitsReleasePosition(t *testing.T) {
	db, err := library.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	defer db.Flush()
	doc, err := reader.OpenImages("demo")
	if err != nil {
		t.Fatal(err)
	}
	s, err := reader.NewSession(doc, reader.Options{})
	if err != nil {
		doc.Close()
		t.Fatal(err)
	}
	defer s.Close()
	ctx, cancel := context.WithCancel(t.Context())
	queue := make(chan func(), 64)
	v := newViewer(ctx, db, t.TempDir())
	v.layout = reader.Layout{Zoom: 1}
	v.dispatch = func(fn func()) {
		select {
		case queue <- fn:
		case <-ctx.Done():
		}
	}
	v.screen.Set(readingScreen)
	tt := ui.NewTester(v.view, 1080, 720)
	defer tt.Close()
	defer func() {
		cancel()
		v.cancelScrub()
		if v.statsTimer != nil {
			v.statsTimer.Stop()
		}
		if v.nextResize != nil {
			v.nextResize.Stop()
		}
	}()
	v.session = s
	v.render(false, true)
	drain := func() {
		t.Helper()
		deadline := time.After(4 * time.Second)
		for v.busy {
			select {
			case fn := <-queue:
				fn()
			case <-deadline:
				t.Fatal("timed out")
			}
		}
		tt.Frame()
		if v.problem != "" {
			t.Fatal(v.problem)
		}
	}
	drain()
	start := v.surface.Pages[0].Bitmap
	if start == nil {
		t.Fatal("no cover")
	}
	commits := 0
	v.progress = func(page, count int) { commits++ }
	x := func(page int) float32 { return 8 + float32(page)*(v.track.Bounds().W-16)/8 }
	v.scrub(ui.PointerEvent{Kind: ui.PointerPress, X: x(1)})
	for i := range 40 {
		v.scrub(ui.PointerEvent{Kind: ui.PointerMove, X: x(1 + i%6)})
	}
	if commits != 0 || v.busy || v.surface.Anchor != 0 || v.scrubTimer == nil {
		t.Fatal("rendered intermediate position")
	}
	v.scrub(ui.PointerEvent{Kind: ui.PointerRelease, X: x(8)})
	drain()
	if v.scrubbing || v.scrubTimer != nil || v.anchor != 8 || v.surface.Anchor != 8 || len(v.slide.previous.Pages) != 0 || commits != 1 {
		t.Fatal("wrong release result", v.anchor, v.surface.Anchor, commits)
	}
	v.jump(0)
	if v.busy || v.surface.Pages[0].Bitmap != start || v.surface.CacheHits != 1 {
		t.Fatal("live cached cover was not published immediately")
	}
	v.lastTurn = time.Time{}
	v.jump(1)
	drain()
	if len(v.slide.previous.Pages) == 0 {
		t.Fatal("normal adjacent turn lost its animation")
	}
	v.jump(0)
	drain()
	if len(v.slide.previous.Pages) != 0 || v.surface.Anchor != 0 {
		t.Fatal("rapid reversal should not start another slide")
	}
}
