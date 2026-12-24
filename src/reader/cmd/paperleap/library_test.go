package main

import (
	"archive/zip"
	"context"
	"fmt"
	"image"
	"image/color"
	"image/draw"
	"image/png"
	"os"
	"path/filepath"
	"testing"
	"time"

	"github.com/egoist/mygo/ui"

	"paperleap/reader"
	"paperleap/reader/gamepad"
	"paperleap/reader/library"
)

func TestLibraryReadReturnAndResume(t *testing.T) {
	dir := t.TempDir()
	t.Setenv("PAPERLEAP_DATA_DIR", filepath.Join(dir, "profile"))
	db, err := library.Open(library.DataDir())
	if err != nil {
		t.Fatal(err)
	}
	series := filepath.Join(dir, "纸上旅行")
	if err := os.Mkdir(series, 0700); err != nil {
		t.Fatal(err)
	}
	for _, name := range []string{"山海线 01", "山海线 02", "远方的列车", "六月晴空", "第七站", "群山之间"} {
		f, err := os.Create(filepath.Join(series, name+".cbz"))
		if err != nil {
			t.Fatal(err)
		}
		z := zip.NewWriter(f)
		if err := z.AddFS(demoPages); err != nil {
			t.Fatal(err)
		}
		if err := z.Close(); err != nil {
			t.Fatal(err)
		}
		if err := f.Close(); err != nil {
			t.Fatal(err)
		}
	}
	ctx, cancel := context.WithCancel(t.Context())
	queue := make(chan func(), 128)
	v := newViewer(ctx, db, dir)
	v.layout.Filters = 0
	v.dispatch = func(fn func()) {
		select {
		case queue <- fn:
		case <-ctx.Done():
		}
	}
	v.initOnline()
	tt := ui.NewTester(v.view, 1360, 880)
	defer func() { cancel(); tt.Close(); v.shutdown(); db.Flush() }()
	wait := func(check func() bool) {
		t.Helper()
		deadline := time.After(6 * time.Second)
		for !check() {
			select {
			case fn := <-queue:
				fn()
			case <-time.After(10 * time.Millisecond):
			case <-deadline:
				t.Fatalf("stalled on %q, error %s, viewport %+v", tt.Texts(), v.problem, v.viewport)
			}
			tt.Frame()
		}
	}
	click := func(label string) {
		t.Helper()
		if err := tt.Click(label); err != nil {
			t.Fatalf("click %s: %v, %q", label, err, tt.Texts())
		}
	}
	shot := func(name string) {
		if out := os.Getenv("PAPERLEAP_TEST_CAPTURE_DIR"); out != "" {
			tt.Advance(400 * time.Millisecond)
			f, err := os.Create(filepath.Join(out, name+".png"))
			if err != nil {
				t.Fatal(err)
			}
			defer f.Close()
			if err := png.Encode(f, tt.Image()); err != nil {
				t.Fatal(err)
			}
		}
	}
	shot("native-home")
	if err := db.AddRoot(series); err != nil {
		t.Fatal(err)
	}
	v.home()
	tt.Frame()
	coversReady := func() bool { return v.local.backdrop.Peek() != nil && len(v.covers) == 0 && len(queue) == 0 }
	wait(coversReady)
	shot("native-roots")
	oldPrint := v.local.backdrop.Peek()
	click("纸上旅行")
	tt.MoveTo(ui.Point{X: 680, Y: 70})
	wait(func() bool {
		return tt.HasExactText("山海线 01") && v.local.backdrop.Peek() != oldPrint && coversReady()
	})
	shot("native-library")
	selection := v.local.selection.Peek()
	v.padInput(gamepad.Input{ScrollY: 90})
	tt.Frame()
	if v.local.scroll.Y() <= 0 || v.local.selection.Peek() != selection {
		t.Fatal("stick should scroll without changing the selection")
	}
	v.local.scroll.ScrollTo(0, 0)
	tt.Frame()
	first, found := tt.Find("山海线 01")
	second, next := tt.Find("山海线 02")
	if !found || !next || second.X-first.X != 220 || v.local.cols != 5 {
		t.Fatalf("unexpected card positions %+v %+v, columns %d", first, second, v.local.cols)
	}
	tt.Key(ui.Ctrl, ui.KeyF)
	tt.Type("不存在")
	if !tt.HasExactText("重置筛选") || !tt.HasExactText("已筛选 0 / 6") {
		t.Fatal("missing empty filter state", tt.Texts())
	}
	tt.Key(ui.Ctrl, ui.KeyF)
	tt.Type("山海")
	if tt.HasExactText("六月晴空") || !tt.HasExactText("山海线 02") {
		t.Fatal("filter did not apply")
	}
	tt.Key(0, ui.KeyEscape)
	if v.local.folder != series || v.local.query.Peek() != "" || !tt.HasExactText("六月晴空") {
		t.Fatal("Esc failed to clear the current filter")
	}
	tt.Type("山海")
	click("山海线 01")
	ready := func() bool { return v.isReading() && !v.opening && !v.busy && len(v.surface.Pages) > 0 }
	wait(ready)
	tt.Key(0, ui.KeyG)
	shot("native-jump")
	tt.Type("4")
	tt.Key(0, ui.KeyEnter)
	wait(func() bool { return ready() && v.anchor == 3 })
	shot("native-spread")
	click("阅读设置")
	click("暖纸")
	if err := tt.Focus("全屏留白百分比"); err != nil {
		t.Fatal(err)
	}
	tt.Key(0, ui.KeyRight)
	if v.margin != .5 || db.Preferences().Margin != .5 {
		t.Fatalf("step size: %v", v.margin)
	}
	shot("native-settings")
	tt.Key(0, ui.KeyEscape)
	tt.MoveTo(ui.Point{X: 680, Y: 440})
	tt.Key(0, ui.KeyB)
	wait(func() bool { return tt.HasExactText("山海线 02") })
	shot("native-drawer")
	tt.Key(0, ui.KeyEscape)
	tt.Key(0, ui.KeyF1)
	shot("native-help")
	tt.Key(0, ui.KeyEscape)
	v.padInput(gamepad.Input{Commands: []gamepad.Command{gamepad.Next}})
	wait(func() bool { return ready() && v.anchor == 5 })
	tt.Key(0, ui.KeyEnd)
	wait(func() bool { return ready() && v.anchor == 7 })
	tt.Key(0, ui.KeyPageDown)
	wait(func() bool { return ready() && v.title == "山海线 02" && v.anchor == 0 })
	tt.Key(0, ui.KeyPageDown)
	wait(func() bool { return ready() && v.anchor == 1 })
	session := v.session
	tt.Key(0, ui.KeyEscape)
	if v.isReading() || v.local.folder != series || v.local.query.Peek() != "山海" {
		t.Fatalf("lost browsing location: screen=%v, folder=%q, query=%q, dialog=%q", v.screen.Peek(), v.local.folder, v.local.query.Peek(), v.dialog.Peek())
	}
	wait(func() bool {
		return tt.HasExactText("上次阅读") && tt.HasExactText("已筛选 2 / 6") && coversReady()
	})
	shot("native-filter")
	click("回到阅读")
	wait(ready)
	if v.session != session || v.anchor != 1 {
		t.Fatal("failed to return to the same reading session")
	}
	tt.Key(0, ui.KeyEscape)
	oldPrint = v.local.backdrop.Peek()
	click("书库首页")
	wait(func() bool {
		return tt.HasExactText("继续阅读") && tt.HasExactText("山海线 02") && v.local.backdrop.Peek() != oldPrint && coversReady()
	})
	shot("native-resume")
	if err := tt.RightClick("山海线 01"); err != nil {
		t.Fatal(err)
	}
	if err := tt.ChooseMenuItem("从继续阅读中移除"); err != nil {
		t.Fatal(err, tt.Menu())
	}
	removed := filepath.Join(series, "山海线 01.cbz")
	if _, ok := db.Find(removed); ok || tt.HasExactText("山海线 01") {
		t.Fatal("removed item remained in recents")
	}
	if _, err := os.Stat(removed); err != nil {
		t.Fatal("removing history affected the source book", err)
	}
	click("山海线 02")
	wait(func() bool { return ready() && v.title == "山海线 02" && v.anchor == 1 })
	if err := db.Flush(); err != nil {
		t.Fatal(err)
	}
	restored, err := library.Open(library.DataDir())
	if err != nil {
		t.Fatal(err)
	}
	if p, ok := restored.Find(v.path); !ok || p.PageIndex != 1 || restored.Preferences().Theme != 1 {
		t.Fatal("progress or preferences lost on restart")
	}
	if len(tt.Untracked()) > 0 || len(tt.OwnedWrites()) > 0 {
		t.Log("MyGo diagnostics", tt.Untracked(), tt.OwnedWrites())
	}
}

func TestFullscreenMarginsKeepGutter(t *testing.T) {
	vp := viewport{w: 1400, h: 1000, scale: 1.25, full: true, margin: 12.5}
	w, h, dpi := vp.available()
	if w != 1150 || h != 750 || dpi != 1.25 {
		t.Fatal(w, h, dpi)
	}
	l := reader.Layout{Fullscreen: true, Width: w, Height: h, DPI: dpi}
	plan, err := l.Plan(reader.Spread{Pages: []int{0, 1}}, []reader.Size{{Width: 500, Height: 800}, {Width: 500, Height: 800}})
	if err != nil || plan.Gap <= 0 || plan.Slots[0].Height != 750 {
		t.Fatal(plan, err)
	}
}

func TestFilteredDoesNotReorderSource(t *testing.T) {
	a, b := card{}, card{}
	a.title = "Book 9"
	b.title = "Book 10"
	b.at = time.Now()
	folder := card{item: library.Item{Folder: true}}
	folder.title, folder.subtitle = "Albums", "文件夹"
	all := []card{a, b, folder}
	got := filtered(all, "book", "名称倒序")
	if len(got) != 2 || got[0].title != b.title || all[0].title != a.title {
		t.Fatal(got)
	}
	got = filtered(all, "", "仅看未读")
	if len(got) != 1 || got[0].title != a.title {
		t.Fatal(got)
	}
	got = filtered(all, "", "最近阅读优先")
	if got[0].title != b.title || !got[1].item.Folder || countLabel(got) != "1 个文件夹 · 2 本书" {
		t.Fatal(got)
	}
	if got = filtered(all, "  文件夹 ", "自然排序"); len(got) != 1 || !got[0].item.Folder {
		t.Fatal(got)
	}
}

func TestLibraryFolderRevealsLastReadWithoutOpeningAllCards(t *testing.T) {
	dir := t.TempDir()
	db, err := library.Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(t.Context())
	v := newViewer(ctx, db, dir)
	v.local.folder = dir
	v.local.trail = []string{dir}
	for i := range 1200 {
		name := fmt.Sprintf("卷 %04d", i)
		v.local.folders = append(v.local.folders, library.Item{Name: name, Label: "CBZ", Path: filepath.Join(dir, name+".cbz")})
	}
	db.Record(v.local.folders[798].Path, 3, 9)
	tt := ui.NewTester(v.view, 1360, 880)
	defer func() { cancel(); tt.Close(); v.shutdown(); db.Flush() }()
	tt.Frame()
	if !tt.HasExactText("卷 0798") || !tt.HasExactText("上次阅读") || tt.HasExactText("卷 0000") || len(tt.Texts()) > 200 {
		t.Fatal("unexpected realized rows", tt.Texts())
	}
	tt.Resize(960, 720)
	if v.local.cols != 3 {
		t.Fatal("grid failed to reflow", v.local.cols)
	}
}

func TestRecentSkipsMissingBooksAndPreservesOrder(t *testing.T) {
	dir := t.TempDir()
	all := []library.Progress{{Path: filepath.Join(dir, "missing.cbz")}}
	for i := range 14 {
		path := filepath.Join(dir, fmt.Sprint(i))
		if err := os.Mkdir(path, 0700); err != nil {
			t.Fatal(err)
		}
		all = append(all, library.Progress{Path: path})
	}
	visible := existingRecent(t.Context(), all)
	if len(visible) != 12 || visible[0] != all[1] || visible[11] != all[12] {
		t.Fatalf("unexpected recents: %+v", visible)
	}
}

func TestCoverVinylFadesGroovesOnAcrylicAndCapsResolution(t *testing.T) {
	size := printDimensions(ui.Size{Width: 3840, Height: 2160}, 2)
	if size.w*size.h > 3840*2160 || size.scale != 1 {
		t.Fatal(size)
	}
	size = printDimensions(ui.Size{Width: 200, Height: 100}, 1.5)
	if size.w != 300 || size.h != 150 {
		t.Fatal(size)
	}
	src := image.NewRGBA(image.Rect(0, 0, 10, 20))
	draw.Draw(src, src.Bounds(), image.NewUniform(color.RGBA{R: 150, A: 255}), image.Point{}, draw.Src)
	out := vinyl(t.Context(), src, size)
	minimum := func(x int) byte {
		dark, light := byte(255), byte(0)
		for y := 40; y <= 55; y++ {
			p := out.RGBAAt(x, y)
			if p.A != 255 || p.B != p.G || p.R < p.B {
				t.Fatal(p)
			}
			dark, light = min(dark, p.B), max(light, p.B)
		}
		if light < 180 || light >= 245 || int(light)-int(dark) < 60 {
			t.Fatalf("expected distinct grooves and lightly tinted gaps, got %d..%d", dark, light)
		}
		return dark
	}
	if minimum(10) <= minimum(285) {
		t.Fatal("missing left-to-right acrylic gradient")
	}
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	if vinyl(ctx, src, size) != nil {
		t.Fatal("cancelled print completed")
	}
}

func TestAcrylicDiffusesColourWithoutBlurringGrooves(t *testing.T) {
	src := image.NewRGBA(image.Rect(7, 10, 247, 250))
	draw.Draw(src, image.Rect(7, 10, 127, 250), image.NewUniform(color.RGBA{R: 220, A: 255}), image.Point{}, draw.Src)
	for _, scale := range []int{1, 2} {
		out := vinyl(t.Context(), src, vinylSize{240 * scale, 240 * scale, float64(scale)})
		// On the transparent side only the nearby edge picks up a red tint.
		near, far := out.RGBAAt(121*scale, 100*scale), out.RGBAAt(145*scale, 100*scale)
		if int(near.R)-int(near.G) < 8 || far.R != far.G || far.G != far.B || far.R < 245 {
			t.Fatalf("unexpected diffusion at %dx: near %v far %v", scale, near, far)
		}
		// A radial scan through 132 DIP crosses exactly 30 grooves at 4.4 DIP.
		count, inside := 0, false
		for y := 73 * scale; y < 205*scale; y++ {
			stroke := out.RGBAAt(90*scale, y).G < 150
			if stroke && !inside {
				count++
			}
			inside = stroke
		}
		if count != 30 {
			t.Fatalf("got %d grooves at %dx", count, scale)
		}
	}
}

func TestAcrylicKeepsBlackCoversNeutralAndLight(t *testing.T) {
	src := image.NewRGBA(image.Rect(0, 0, 47, 49))
	draw.Draw(src, src.Bounds(), image.Black, image.Point{}, draw.Src)
	size := vinylSize{181, 135, 1}
	out := vinyl(t.Context(), src, size)
	again := vinyl(t.Context(), src, size)
	for y := range size.h {
		for x := range size.w {
			c := out.RGBAAt(x, y)
			if c.R != c.G || c.G != c.B || c.R < 150 || c.A != 255 || c != again.RGBAAt(x, y) {
				t.Fatalf("unstable, tinted or dark acrylic at (%d, %d): %v", x, y, c)
			}
		}
	}
}

func TestSupersededOpenReleasesDocumentWithoutRecording(t *testing.T) {
	dir := t.TempDir()
	db, err := library.Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(t.Context())
	v := newViewer(ctx, db, dir)
	v.layout.Filters = 0
	queue := make(chan func(), 10)
	v.dispatch = func(fn func()) { queue <- fn }
	defer func() { cancel(); v.shutdown() }()
	doc, err := openDemo()
	if err != nil {
		t.Fatal(err)
	}
	path := doc.(*demoBook).path
	v.startBook(readingBook{title: "旧文档", progress: func(int, int) { t.Error("stale record") }}, func() (reader.Document, error) { return doc, nil })
	v.back()
	select {
	case apply := <-queue:
		apply()
	case <-time.After(5 * time.Second):
		t.Fatal("open did not finish")
	}
	v.work.Wait()
	if v.isReading() || v.session != nil || v.opening {
		t.Fatal("cancelled open took over the window")
	}
	if _, err := os.Stat(path); !os.IsNotExist(err) {
		t.Fatal("file still open", err)
	}
}
