package main

import (
	"math"
	"time"

	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"

	"paperleap/reader"
	bridge "paperleap/reader/mygo"
)

type viewport struct {
	w, h, scale float32
	full        bool
	margin      float64
}

func (b viewport) available() (float64, float64, float64) {
	// MainWindow.GetLayoutSettings reserves 56 DIPs across each axis.
	margin := float32(28)
	if b.full {
		margin = b.h * float32(b.margin/100)
	}
	return float64(max(1, b.w-2*margin)), float64(max(1, b.h-2*margin)), float64(b.scale)
}

// Display the old texture during a resize. Only request fresh device pixels
// once the window or a pinch gesture has settled.
func (v *viewer) scheduleResize() {
	if v.nextResize != nil {
		v.nextResize.Stop()
	}
	id := v.turnID
	delay := 100 * time.Millisecond
	if len(v.surface.Pages) == 0 {
		delay = 0
	}
	v.nextResize = time.AfterFunc(delay, func() {
		v.post(func() {
			// A later navigation already rendered at the new viewport size.
			if v.turnID == id {
				v.render(false, len(v.surface.Pages) == 0)
			}
		})
	})
}

func (v *viewer) jump(page int) {
	if v.count() == 0 {
		return
	}
	target := v.layout.Order.Spread(page, v.count()).Anchor
	if target == v.anchor {
		return
	}
	back := target < v.anchor
	v.anchor = target
	v.render(back, true)
}

func (v *viewer) step(back bool) {
	if v.opening {
		return
	}
	target := v.layout.Order.Step(v.anchor, v.count(), back)
	if target == v.anchor && v.adjacent != nil {
		v.adjacent(back)
		return
	}
	v.jump(target)
}
func (v *viewer) direction(left bool) { v.step(left != v.layout.Order.RTL) }
func (v *viewer) order(change func(*reader.ReadingOrder)) {
	change(&v.layout.Order)
	v.saveSettings()
	v.anchor = v.layout.Order.Spread(v.anchor, v.count()).Anchor
	v.render(false, true)
}
func (v *viewer) setFull(full bool) {
	if v.full == nil || v.full.Peek() == full {
		return
	}
	v.stopCoast()
	v.layout.Fullscreen = full
	v.full.Set(full)
	v.toolbar.Set(false)
	v.mouseMove(v.viewport.w/2, 100)
	v.pan = ui.Point{}
	v.refresh()
}
func (v *viewer) fit(f reader.FitMode) {
	v.layout.Fit = f
	v.saveSettings()
	v.layout.Zoom = 1
	v.render(false, true)
}

func (v *viewer) resetZoom() {
	v.layout.Zoom = 1
	v.render(false, true)
	ui.Current().Toast("缩放已重置为 100%")
}

func (v *viewer) zoomAt(factor float64, x, y float32) {
	old := v.layout.Zoom
	z := min(4, max(.25, old*factor))
	if old == z {
		return
	}
	v.stopCoast()
	v.slide = pageSlide{}
	v.layout.Zoom = z
	k := float32(z / old)
	v.pan = ui.Point{X: x + (v.pan.X-x)*k, Y: y + (v.pan.Y-y)*k}
	v.refreshReading()
	v.scheduleResize()
}

func (v *viewer) globalKeys() {
	ui.Shortcut(ui.Ctrl, ui.KeyO, func() { v.choose(false) })
	ui.Shortcut(ui.Ctrl|ui.Shift, ui.KeyO, func() { v.choose(true) })
	ui.Shortcut(0, ui.KeySlash, func() { v.dialog.Set("使用帮助") })
	ui.Shortcut(0, ui.KeyF1, func() { v.dialog.Set("使用帮助") })
	ui.Shortcut(ui.Shift, ui.KeySlash, func() { v.dialog.Set("使用帮助") })
	ui.Shortcut(ui.Alt, ui.KeyLeft, v.back)
	ui.Shortcut(0, ui.KeyBack, v.back)
	ui.Shortcut(0, ui.KeyEscape, v.back)
	ui.Shortcut(0, ui.KeyF5, v.retry)
}
func (v *viewer) toggleFull() {
	if v.win != nil {
		v.win.ToggleFullScreen()
	}
}
func (v *viewer) retry() {
	if v.onlineRetry() {
		return
	}
	if v.retryPath != "" {
		v.open(v.retryPath)
	} else if v.isReading() {
		v.render(false, false)
	} else if v.screen.Peek() == localScreen {
		v.browse(v.local.folder)
	}
}
func (v *viewer) showCatalog() {
	if v.dialog.Peek() == "目录" {
		v.dialog.Set("")
	} else {
		v.dialog.Set("目录")
	}
}
func (v *viewer) toggleFilter(flag reader.Flags) {
	if v.layout.Filters == flag {
		flag = 0
	}
	v.layout.Filters = flag
	v.saveSettings()
	v.render(false, false)
}
func (v *viewer) panVertical(dy float32) bool {
	v.stopCoast()
	_, h, _ := v.surfaceSize()
	y := clampPan(v.pan.Y-dy, h, v.viewport.h)
	if v.pan.Y == y {
		return false
	}
	v.pan.Y = y
	v.stage.Repaint()
	return true
}
func (v *viewer) keys() {
	ui.Shortcut(0, ui.KeyForward, func() { v.step(false) })
	ui.Shortcut(0, ui.KeyF11, v.toggleFull)
	for _, k := range []ui.Key{ui.KeyRight, ui.KeyD} {
		ui.Shortcut(0, k, func() { v.direction(false) })
	}
	for _, k := range []ui.Key{ui.KeyLeft, ui.KeyA} {
		ui.Shortcut(0, k, func() { v.direction(true) })
	}
	for _, k := range []ui.Key{ui.KeySpace, ui.KeyPageDown} {
		ui.Shortcut(0, k, func() { v.step(false) })
	}
	for _, k := range []ui.Key{ui.KeyPageUp, ui.KeyBackspace} {
		ui.Shortcut(0, k, func() { v.step(true) })
	}
	ui.Shortcut(ui.Shift, ui.KeySpace, func() { v.step(true) })
	for _, k := range []ui.Key{ui.KeyW, ui.KeyS, ui.KeyUp, ui.KeyDown} {
		ui.Shortcut(0, k, func() {
			back := k == ui.KeyW || k == ui.KeyUp
			dy := float32(160)
			if back {
				dy = -100
			}
			if !v.panVertical(dy) {
				v.step(back)
			}
		})
	}
	ui.Shortcut(0, ui.KeyHome, func() { v.jump(0) })
	ui.Shortcut(0, ui.KeyEnd, func() { v.jump(v.count() - 1) })
	ui.Shortcut(0, ui.KeyH, func() { v.toggleFilter(reader.ComicHD) })
	ui.Shortcut(0, ui.KeyE, func() { v.toggleFilter(reader.Monochrome) })
	ui.Shortcut(0, ui.KeyI, func() { v.toggleFilter(reader.AIDenoise) })
	ui.Shortcut(0, ui.KeyT, func() {
		v.theme = (v.theme + 1) % 3
		v.saveSettings()
		ui.Current().Toast([]string{"纸白", "暖纸", "暗夜"}[v.theme])
	})
	ui.Shortcut(0, ui.KeyB, v.showCatalog)
	ui.Shortcut(0, ui.KeyM, func() {
		v.order(func(o *reader.ReadingOrder) { o.Double = !o.Double })
		if v.layout.Order.Double {
			ui.Current().Toast("双页阅读")
		} else {
			ui.Current().Toast("单页阅读")
		}
	})
	ui.Shortcut(0, ui.KeyR, func() {
		v.order(func(o *reader.ReadingOrder) { o.RTL = !o.RTL })
		if v.layout.Order.RTL {
			ui.Current().Toast("日漫模式（从右到左）")
		} else {
			ui.Current().Toast("普通模式（从左到右）")
		}
	})
	ui.Shortcut(0, ui.KeyC, func() {
		v.order(func(o *reader.ReadingOrder) { o.CoverSingle = !o.CoverSingle })
		if v.layout.Order.CoverSingle {
			ui.Current().Toast("封面单独显示：开启")
		} else {
			ui.Current().Toast("封面单独显示：关闭")
		}
	})
	ui.Shortcut(0, ui.KeyF, func() {
		v.fit((v.layout.Fit + 1) % 3)
		ui.Current().Toast("适配方式：" + fitNames[v.layout.Fit])
	})
	for _, k := range []ui.Key{ui.KeyBracketLeft, ui.KeyBracketRight} {
		ui.Shortcut(0, k, func() {
			if v.adjacent != nil && !v.opening {
				v.adjacent(k == ui.KeyBracketLeft)
			}
		})
	}
	ui.Shortcut(ui.Shift, ui.KeyEqual, func() { v.zoomAt(1.15, 0, 0) })
	for _, mods := range []ui.Modifiers{0, ui.Ctrl} {
		ui.Shortcut(mods, ui.KeyG, func() { v.dialog.Set("跳页") })
		ui.Shortcut(mods, ui.KeyEqual, func() { v.zoomAt(1.15, 0, 0) })
		ui.Shortcut(mods, ui.KeyMinus, func() { v.zoomAt(1/1.15, 0, 0) })
		ui.Shortcut(mods, ui.Key0, v.resetZoom)
	}
}

func (v *viewer) setEdge(side int) {
	if side != v.edge {
		v.edge = side
		v.stage.Repaint()
	}
}
func (v *viewer) mouseMove(x, _ float32) {
	side := 0
	if v.viewport.w >= 360 && !v.dragging && !v.toolbar.Peek() && v.dialog.Peek() == "" {
		if x <= v.viewport.w*.11 {
			side = -1
		} else if x >= v.viewport.w*.89 {
			side = 1
		}
	}
	v.setEdge(side)
	if v.cursorTimer != nil {
		v.cursorTimer.Stop()
	}
	if v.hideCursor {
		v.hideCursor = false
		v.refresh()
	}
	if !v.layout.Fullscreen {
		return
	}
	v.cursorTimer = time.AfterFunc(2*time.Second, func() { v.post(func() { v.hideCursor = v.layout.Fullscreen; v.setEdge(0); v.refresh() }) })
}
func (v *viewer) scroll(ev ui.ScrollEvent) bool {
	if ev.DY == 0 || ev.Momentum {
		return true
	}
	if ev.Mods&ui.Ctrl != 0 {
		f := 1.12
		if ev.DY > 0 {
			f = 1 / f
		}
		v.zoomAt(f, ev.X-v.viewport.w/2, ev.Y-v.viewport.h/2)
	} else if ev.Mods&ui.Shift != 0 {
		v.stopCoast()
		v.pan.X -= ev.DY
		v.stage.Repaint()
	} else {
		if v.panVertical(ev.DY) {
			return true
		}
		if ev.Precise {
			if v.wheel*ev.DY < 0 {
				v.wheel = 0
			}
			v.wheel += ev.DY
			if math.Abs(float64(v.wheel)) < 90 {
				return true
			}
			v.wheel = 0
		}
		back := ev.DY < 0
		if v.lastBack != back || time.Since(v.lastWheel) >= 85*time.Millisecond {
			v.lastWheel, v.lastBack = time.Now(), back
			v.step(back)
		}
	}
	return true
}

func (v *viewer) pointer(ev ui.PointerEvent) {
	if ev.Button != 0 {
		return
	}
	switch ev.Kind {
	case ui.PointerPress:
		v.stopCoast()
		v.pointerTime = time.Now()
		v.dragOrigin = ui.Point{X: ev.X, Y: ev.Y}
		v.panOrigin = v.pan
		v.dragging, v.moved = true, false
	case ui.PointerMove:
		if !v.dragging {
			return
		}
		dx, dy := ev.X-v.dragOrigin.X, ev.Y-v.dragOrigin.Y
		if dx*dx+dy*dy < 16 && !v.moved {
			return
		}
		v.moved = true
		x, y := v.panOrigin.X+dx, v.panOrigin.Y+dy
		w, h, _ := v.surfaceSize()
		x, y = clampPan(x, w, v.viewport.w), clampPan(y, h, v.viewport.h)
		now := time.Now()
		k := float32(16*time.Millisecond) / float32(max(4*time.Millisecond, now.Sub(v.pointerTime)))
		v.velocity = ui.Point{X: (x - v.pan.X) * k, Y: (y - v.pan.Y) * k}
		v.pointerTime = now
		v.pan = ui.Point{X: x, Y: y}
		v.stage.Repaint()
	case ui.PointerRelease:
		click := v.dragging && !v.moved
		v.dragging = false
		if !click {
			if v.moved {
				dx, dy := ev.X-v.dragOrigin.X, ev.Y-v.dragOrigin.Y
				w, h, _ := v.surfaceSize()
				if w <= v.viewport.w && h <= v.viewport.h && dx*dx > 3600 && dx*dx > dy*dy*2 {
					v.direction(dx > 0)
				} else if time.Since(v.pointerTime) < 70*time.Millisecond {
					v.coastTime = time.Now()
					v.stage.Repaint()
				}
			}
			return
		}
		if v.full.Peek() && v.toolbar.Peek() {
			v.toolbar.Set(false)
			return
		}
		if v.full.Peek() && ev.X >= v.viewport.w*.35 && ev.X <= v.viewport.w*.65 {
			v.toolbar.Set(true)
		} else {
			v.direction(ev.X < v.viewport.w*.5)
		}
	case ui.PointerCancel:
		v.dragging = false
	}
}

func (v *viewer) stopCoast() {
	v.coastTime = time.Time{}
	v.velocity = ui.Point{}
}

// Integrate the original 12% decay per 16 ms at the actual frame times.
// A 144 Hz display gets smaller steps than a 60 Hz display at the same speed.
func (v *viewer) advanceCoast(now time.Time, w, h float32) bool {
	if v.coastTime.IsZero() {
		return false
	}
	elapsed := now.Sub(v.coastTime)
	if elapsed > 150*time.Millisecond || v.velocity.X*v.velocity.X+v.velocity.Y*v.velocity.Y < 1 {
		v.stopCoast()
		return false
	}
	v.coastTime = now
	decay := float32(math.Pow(.88, float64(max(0, elapsed))/float64(16*time.Millisecond)))
	travel := (1 - decay) / .12
	advance := func(pos, speed *float32, content, viewport float32) {
		target := *pos + *speed*travel
		*pos = clampPan(target, content, viewport)
		if *pos != target {
			*speed = 0
		} else {
			*speed *= decay
		}
	}
	advance(&v.pan.X, &v.velocity.X, w, v.viewport.w)
	advance(&v.pan.Y, &v.velocity.Y, h, v.viewport.h)
	if v.velocity == (ui.Point{}) {
		v.stopCoast()
		return false
	}
	return true
}

func (v *viewer) surfaceSize() (width, height, scale float32) {
	scale = 1
	if v.previewZoom > 0 {
		scale = float32(v.layout.Zoom / v.previewZoom)
	}
	for i, p := range v.surface.Pages {
		if i > 0 {
			width += v.surface.Gap
		}
		width += p.Width * scale
		height = max(height, p.Height*scale)
	}
	return
}
func (v *viewer) topOffset() float32 {
	_, h, _ := v.surfaceSize()
	return max(0, (h-v.viewport.h)/2)
}
func clampPan(offset, content, viewport float32) float32 {
	limit := max(0, (content-viewport)/2)
	return min(limit, max(-limit, offset))
}

const (
	rapidTurnInterval = 150 * time.Millisecond
	slideDuration     = 180 * time.Millisecond
)

type pageSlide struct {
	previous    bridge.Surface
	incoming    bridge.Surface
	start, last time.Time
	elapsed     time.Duration
	toLeft      bool
}

// Start on the first painted frame. Limit the jump after a slow upload,
// but let a consistently slow display finish within 40 ms of the target.
func (s *pageSlide) advance(now time.Time) float32 {
	if s.start.IsZero() {
		s.start, s.last = now, now
	}
	if dt := now.Sub(s.last); dt > 0 {
		s.last = now
		s.elapsed += min(dt, 20*time.Millisecond)
		s.elapsed = max(s.elapsed, now.Sub(s.start)-40*time.Millisecond)
	}
	t := min(1, float32(s.elapsed)/float32(slideDuration))
	return t * t * (3 - 2*t)
}

func (v *viewer) drawSlide(p *ui.Painter, r ui.Rect, w, x, y float32) bool {
	s := &v.slide
	prev := s.previous
	if len(prev.Pages) == 0 {
		return false
	}
	t := s.advance(p.Now())
	if t >= 1 || p.ReduceMotion() || v.layout.Zoom != 1 || v.layout.Fit != reader.FitPage || v.scrubbing {
		v.slide = pageSlide{}
		return false
	}
	// Keep the moving image stable if an enhanced bitmap arrives mid-slide.
	if len(s.incoming.Pages) == 0 {
		s.incoming = v.surface
	}
	prevW := prev.Gap
	for _, page := range prev.Pages {
		prevW += page.Width
	}
	// Slide within the book, keeping the wide margins of portrait pages still.
	strip := r
	strip.W = min(r.W, max(prevW, w)+28)
	strip.X += (r.W - strip.W) / 2
	offset := strip.W
	if !s.toLeft {
		offset = -offset
	}
	p.Clip(strip, 0, func() {
		v.drawSpread(p, prev, r.X+(r.W-prevW)/2-offset*t, r.Y+(r.H-prev.Pages[0].Height)/2, 1)
		v.drawSpread(p, s.incoming, x+offset*(1-t), y, 1)
	})
	p.AnimationFrame()
	return true
}

func (v *viewer) drawSpread(p *ui.Painter, surface bridge.Surface, x, y, k float32) {
	snap := func(f float32) float32 { return float32(math.Round(float64(f*p.Scale()))) / p.Scale() }
	for _, page := range surface.Pages {
		box := ui.Rect{X: snap(x), Y: snap(y), W: snap(page.Width * k), H: snap(page.Height * k)}

		if !v.layout.Fullscreen {
			c := []s.Color{s.Hex("#0000001f"), s.Hex("#4a3e2a26"), s.Hex("#ffffff2a")}[v.theme]
			p.Fill(ui.Rect{X: box.X - 1, Y: box.Y - 1, W: box.W + 2, H: box.H + 2}, c, 3)
		}
		p.Fill(box, paper, 0)
		p.Image(page.Bitmap, box, ui.FillBox)
		x += page.Width*k + surface.Gap
	}
}

func (v *viewer) paint(p *ui.Painter, r ui.Rect) {
	vp := viewport{r.W, r.H, p.Scale(), v.layout.Fullscreen, v.margin}
	if v.viewport != vp {
		v.viewport = vp
		v.slide = pageSlide{}
		if v.session != nil {
			v.scheduleResize()
		}
	}
	if r.Empty() {
		return
	}
	w, h, k := v.surfaceSize()
	if !v.coastTime.IsZero() {
		if p.ReduceMotion() {
			v.stopCoast()
		} else if v.advanceCoast(p.Now(), w, h) {
			p.AnimationFrame()
		}
	}
	v.pan.X = clampPan(v.pan.X, w, r.W)
	v.pan.Y = clampPan(v.pan.Y, h, r.H)
	x, y := r.X+(r.W-w)/2+v.pan.X, r.Y+(r.H-h)/2+v.pan.Y
	p.Clip(r, 0, func() {
		if len(v.surface.Pages) == 0 {
			if v.busy {
				emptyMessage(p, r, "正在加载…")
			} else if !v.opening {
				emptyMessage(p, r, "拖入漫画文件或图片文件夹")
			}
		}
		if !v.drawSlide(p, r, w, x, y) {
			v.drawSpread(p, v.surface, x, y, k)
		}
		if v.edge != 0 && !v.dragging && !v.toolbar.Peek() && v.dialog.Peek() == "" {
			v.edgeCue(p, r)
		}
		if v.problem != "" {
			notice(p, r, v.problem, true)
		} else if v.opening {
			notice(p, r, "正在打开…", false)
		}
	})
}
