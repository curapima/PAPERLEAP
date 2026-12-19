package main

import (
	"bytes"
	"context"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/egoist/mygo/ui"

	"paperleap/reader"
	"paperleap/reader/library"
)

func TestReaderControlsDriveDemoSession(t *testing.T) {
	doc, err := openDemo()
	if err != nil {
		t.Fatal(err)
	}
	session, err := reader.NewSession(doc, reader.Options{})
	if err != nil {
		doc.Close()
		t.Fatal(err)
	}
	defer session.Close()
	ctx, cancel := context.WithCancel(t.Context())
	queue := make(chan func(), 32)
	db, err := library.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	defer db.Flush()
	v := newViewer(ctx, db, t.TempDir())
	v.screen.Set(readingScreen)
	v.layout = reader.Layout{Zoom: 1, Order: reader.ReadingOrder{CoverSingle: true}}
	v.dispatch = func(fn func()) {
		select {
		case queue <- fn:
		case <-ctx.Done():
		}
	}
	tt := ui.NewTester(v.view, 960, 600)
	defer tt.Close()
	defer func() {
		cancel()
		if v.cursorTimer != nil {
			v.cursorTimer.Stop()
		}
		if v.nextResize != nil {
			v.nextResize.Stop()
		}
		if v.statsTimer != nil {
			v.statsTimer.Stop()
		}
	}()
	v.session = session
	v.render(false, true)
	// Drive the window queue until the real CBZ frame reaches the view.
	check := func(label string, pages ...int) {
		t.Helper()
		deadline := time.After(6 * time.Second)
		for v.busy || v.opening {
			select {
			case fn := <-queue:
				fn()
			case <-deadline:
				t.Fatalf("timed out waiting for %s", label)
			}
		}
		tt.Frame()
		if !tt.HasExactText(label) || v.problem != "" || len(v.surface.Pages) != len(pages) {
			t.Fatalf("expected %s, got %q (%s)", label, tt.Texts(), v.problem)
		}
		for i, number := range pages {
			if p := v.surface.Pages[i]; p.Number != number || p.Bitmap == nil {
				t.Fatalf("slot %d: expected page %d, got %+v", i, number, p)
			}
		}
	}
	click := func(label string) {
		t.Helper()
		if err := tt.Click(label); err != nil {
			t.Fatal(err)
		}
	}
	check("1 / 9", 0)
	// Hold the bitmap fixed so any overlay during enhancement is visible.
	page := tt.Image()
	v.busy, v.surface.Preview = true, true
	v.stage.Repaint()
	tt.Frame()
	if !bytes.Equal(page.Pix, tt.Image().Pix) {
		t.Fatal("enhancement preview should leave the page unobstructed")
	}
	v.busy, v.surface.Preview = false, false
	click("双页")
	tt.Key(0, ui.KeyRight)
	check("2–3 / 9", 1, 2)
	tt.Key(0, ui.KeyR)
	check("2–3 / 9", 2, 1)
	tt.Key(0, ui.KeyLeft)
	check("4–5 / 9", 4, 3)
	tt.Key(0, ui.KeyEnd)
	tt.Key(0, ui.KeyHome)
	tt.Key(0, ui.KeyPageDown)
	check("2–3 / 9", 2, 1)
	click("单页")
	check("2 / 9", 1)
	r, ok := tt.Find("阅读进度")
	if !ok {
		t.Fatal("missing progress bar")
	}
	if v.pageAt(8) != 8 || v.pageAt(r.W-8) != 0 {
		t.Fatal("RTL slider should run from page nine to one")
	}
	tt.MoveTo(r.Center())
	if !tt.HasExactText("第 5 页 · 56%") {
		t.Fatal("missing page preview", tt.Texts())
	}
	tt.ClickAt(r.Center())
	check("5 / 9", 4)
	tt.Key(0, ui.KeyF)
	check("5 / 9", 4)
	if v.pan.Y <= 0 || v.pan.Y != v.topOffset() {
		t.Fatalf("fit width did not start at top: %v", v.pan)
	}
	v.zoomAt(1.2, 0, 0)
	tt.Key(0, ui.Key0)
	check("5 / 9", 4)
	if v.pan.Y != v.topOffset() || v.layout.Fit != reader.FitWidth || v.layout.Zoom != 1 {
		t.Fatalf("reset left pan %v", v.pan)
	}
	v.elapsed = 45 * time.Microsecond
	v.refresh()
	tt.Frame()
	if !strings.Contains(strings.Join(tt.Texts(), " "), "0 ms") {
		t.Fatal(tt.Texts())
	}
	missing := filepath.Join(t.TempDir(), "missing.cbz")
	v.drop([]string{missing})
	var failedID uint64
	for attempt := 1; attempt <= 2; attempt++ {
		if attempt == 2 {
			tt.Key(0, ui.KeyF5)
		}
		deadline := time.After(5 * time.Second)
		for v.opening {
			select {
			case fn := <-queue:
				fn()
			case <-deadline:
				t.Fatal("open did not report a missing file")
			}
		}
		if attempt == 1 {
			failedID = v.bookID
		}
		if failedID == 0 || v.bookID != failedID+uint64(attempt-1) || v.retryPath != missing || !strings.Contains(v.problem, "missing.cbz") {
			t.Fatalf("attempt %d failed to preserve retry path: %q", attempt, v.problem)
		}
	}
	tt.Key(0, ui.KeyEscape)
	check("5 / 9", 4)
	tt.Key(0, ui.KeyF)
	check("5 / 9", 4)
	if !tt.HasExactText("实际大小") {
		t.Fatal("fit dropdown not synchronized")
	}
	tt.Key(0, ui.KeyF)
	check("5 / 9", 4)
	if !tt.HasExactText("适合页面") {
		t.Fatal("fit mode did not cycle")
	}
	// In a normal window even taps close to the center turn pages.
	box := v.stage.Bounds()
	tt.ClickAt(ui.Point{X: box.X + box.W*.44, Y: box.Y + box.H/2})
	check("6 / 9", 5)
	tt.ClickAt(ui.Point{X: box.X + box.W*.56, Y: box.Y + box.H/2})
	check("5 / 9", 4)
	tt.Key(0, ui.KeyM)
	check("4–5 / 9", 4, 3)
	if v.surface.Gap != 14 {
		t.Fatal("windowed pages should have two inner margins and borders")
	}
	tt.Key(0, ui.KeyC)
	check("3–4 / 9", 3, 2)
	tt.Key(0, ui.KeyE)
	check("3–4 / 9", 3, 2)
	if !tt.HasExactText("黑白增强") {
		t.Fatal("enhancement dropdown not synchronized")
	}
	tt.Key(0, ui.KeyE)
	check("3–4 / 9", 3, 2)
	v.setFull(true)
	tt.Frame()
	if tt.HasExactText("添加书库") || tt.HasExactText("目录") {
		t.Fatal("fullscreen chrome should be hidden")
	}
	box = v.stage.Bounds()
	for _, y := range []float32{1, box.H - 1} {
		tt.MoveTo(ui.Point{X: box.Center().X, Y: box.Y + y})
		if v.toolbar.Peek() {
			t.Fatalf("hover at y=%v opened the fullscreen controls", y)
		}
	}
	tt.ClickAt(box.Center())
	tt.Advance(40 * time.Millisecond)
	top, hasTop := tt.Find("目录")
	bottom, hasBottom := tt.Find("跳页")
	tt.Advance(250 * time.Millisecond)
	shownTop, okTop := tt.Find("目录")
	shownBottom, okBottom := tt.Find("跳页")
	if !hasTop || !hasBottom || !okTop || !okBottom || top.Y >= shownTop.Y || bottom.Y <= shownBottom.Y {
		t.Fatalf("expected bars to slide in from opposite edges, top %v -> %v, bottom %v -> %v", top, shownTop, bottom, shownBottom)
	}
	if !tt.HasExactText("阅读进度") || !tt.HasExactText("退出全屏") || tt.HasExactText("添加书库") {
		t.Fatal(tt.Texts())
	}
	tt.ClickAt(box.Center())
	if v.toolbar.Peek() || !tt.Animating() {
		t.Fatal("fullscreen overlay failed to animate out")
	}
	tt.Advance(200 * time.Millisecond)
	if tt.HasExactText("目录") || tt.HasExactText("跳页") || tt.Animating() {
		t.Fatal("fullscreen controls remained after dismissal")
	}
	tt.ClickAt(ui.Point{X: box.X + box.W*.2, Y: box.Center().Y})
	if v.toolbar.Peek() || v.anchor != 4 {
		t.Fatal("left click should advance the RTL spread with controls hidden")
	}
	v.setFull(false)
	tt.Frame()
	if !tt.HasExactText("添加书库") {
		t.Fatal(tt.Texts())
	}
}

func TestPanLimitsAndFullscreenBounds(t *testing.T) {
	if clampPan(90, 200, 240) != 0 || clampPan(-80, 300, 200) != -50 || clampPan(30, 300, 200) != 30 {
		t.Fatal("pan escaped image edges")
	}
	vp := viewport{w: 1024, h: 800, scale: 1.5}
	if w, h, dpi := vp.available(); w != 968 || h != 744 || dpi != 1.5 {
		t.Fatalf("window bounds %v %v %v", w, h, dpi)
	}
	vp.full = true
	if w, h, _ := vp.available(); w != 1024 || h != 800 {
		t.Fatalf("fullscreen bounds %v %v", w, h)
	}
}
