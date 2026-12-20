package main

import (
	"fmt"
	"math"
	"slices"
	"time"

	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"

	"paperleap/reader"
)

var (
	canvas   = s.Hex("#ffffff")
	chrome   = s.Hex("#ffffff")
	rail     = s.Hex("#f5f5f5")
	line     = s.Hex("#ececec")
	ink      = s.Hex("#111111")
	dim      = s.Hex("#6e6e6e")
	mint     = s.Hex("#161616")
	selected = s.Hex("#f0f0f0")
	shadow   = s.Hex("#00000022")
	paper    = s.Hex("#ffffff")
	themes   = []s.Color{paper, s.Hex("#f4efe6"), s.Hex("#18181a")}
)

func applyTheme() {
	theme := ui.LightTheme().WithAccent(mint)
	theme.Focus, theme.FocusRingWidth, theme.FocusRingOffset = s.Hex("#242424"), 2, 1
	theme.Font, theme.FontSize = "Segoe UI Variable Text", 12.5
	theme.Text, theme.TextMuted, theme.Surface = ink, dim, paper
	theme.Border, theme.SurfaceHover, theme.SurfacePressed = s.Hex("#dcdcdc"), rail, selected
	theme.Inverse, theme.InverseText = mint, paper
	theme.ScrollbarStyle = ui.ScrollbarStyle{ThumbWidth: 13, TrackWidth: 18, Radius: 4, Thumb: s.Hex("#cacaca"), Hover: s.Hex("#a8a8a8")}
	ui.Current().SetTheme(theme)
}

func (v *viewer) view() {
	applyTheme()
	v.globalKeys()
	root := ui.Column().Style(s.Width(s.Fill), s.Height(s.Fill), s.Background(canvas), s.TextColor(ink), s.Dynamic(func() s.Attr {
		if v.full.Get() {
			return s.BorderWidth(0)
		}
		return s.Of(s.BorderWidth(1), s.BorderColor(s.Hex("#d8d8d8")))
	})).OnFileDrop(v.drop)
	root.Children(func() {
		ui.Show(func() bool { return v.screen.Get() == readingScreen }, v.readingView, func() {
			ui.DynamicOn(v.screen.Get, func(screen) { v.libraryBackdrop() })
			v.navbar()
			ui.Show(func() bool { return v.screen.Get() == onlineScreen }, func() { ui.Shortcut(ui.Ctrl, ui.KeyF, v.onlineFocus); v.onlineView() }, v.libraryView)
			ui.Show(func() bool { v.revision.Get(); return v.problem != "" || v.opening }, func() {
				ui.Row().Style(s.Align(s.Center), s.Width(s.Fill), s.Height(42), s.Gap(10), s.Padding(0, 24), s.Background(selected)).Children(func() {
					ui.Text(func() string {
						v.revision.Get()
						if v.opening {
							return "正在打开…"
						}
						return v.problem
					}).Style(s.Grow(1), s.MinWidth(0), s.MaxLines(1), s.Ellipsis("…"))
					ui.Show(func() bool { v.revision.Get(); return v.retryPath != "" }, func() { v.textButton("重试", "F5", 54, nil, v.retry) })
					v.textButton("关闭", "Esc", 54, nil, v.back)
				})
			})
		})
		v.dialogs()
		v.dropOverlay(root)
	})
}

func (v *viewer) navbar() {
	bg, stroke := paper, line
	if !v.isReading() {
		bg, stroke = s.Hex("#fafafaa8"), s.Hex("#00000018")
	}
	ui.Row().DragWindow().Style(s.Width(s.Fill), s.Height(52), s.NoShrink(true), s.Padding(0, 10, 0, 14), s.Background(bg), s.Align(s.Center), s.BorderWidth(0, 0, 1, 0), s.BorderColor(stroke)).Children(func() {
		ui.Box().Style(s.Width(25), s.Height(25), s.Radius(6), s.Background(mint), s.Justify(s.Center), s.Align(s.Center)).Children(func() {
			ui.Text("PL").Style(s.FontSize(11.5), s.FontWeight(s.Bold), s.TextColor(paper))
		})
		ui.Text(windowTitle).Style(s.Margin(0, 12, 0, 10), s.FontSize(13.5), s.FontWeight(s.Bold), s.LetterSpacing(.5))
		divider()
		space(10)
		if v.isReading() {
			v.button("返回书库", "返回书库   Esc", 92, nil, v.stopReading).Children(func() { glyph("ArrowLeft", 12, ink); ui.Text("返回书库") })
			ui.Show(func() bool { v.revision.Get(); return v.readerDetail != nil && v.catalog != nil }, func() {
				v.textButton("章节目录", "返回章节目录", 76, nil, func() { v.catalog() })
			})
		} else {
			v.navItem("书库首页", localScreen, v.home)
		}
		v.navItem("在线书库", onlineScreen, v.enterOnline)
		if !v.isReading() {
			ui.Show(func() bool { v.revision.Get(); return v.session != nil }, func() {
				space(6)
				v.button("回到阅读", "回到正在阅读的漫画", 90, nil, v.resumeReading).Style(s.Background(paper), s.BorderColor(s.Hex("#dcdcdc")), s.BorderWidth(1)).Children(func() {
					glyph("Play", 10, ink)
					ui.Text("回到阅读").Style(s.FontSize(11.5), s.FontWeight(s.Semibold))
				})
			})
		}
		ui.Row().Style(s.Grow(1), s.MinWidth(0), s.Justify(s.Center), s.Align(s.Center), s.Padding(0, 16), s.Gap(10)).Children(func() {
			ui.Text(func() string {
				v.revision.Get()
				if v.title == "" {
					return ""
				}
				return v.title + " — " + windowTitle
			}).Style(s.MinWidth(0), s.MaxWidth(460), s.MaxLines(1), s.Ellipsis("…"), s.FontSize(11.5), s.TextColor(dim))
			ui.Show(func() bool { v.revision.Get(); return v.padConnected }, func() {
				ui.Text("●  Xbox 已连接").Style(s.Padding(3, 8), s.FontSize(10), s.Radius(10), s.Background(rail), s.BorderColor(s.Hex("#dadada")), s.BorderWidth(1)).Tooltip("LB / RB 翻页   A 确认   B 返回   Menu 全屏")
			})
		})
		v.updateButton()
		v.button("添加书库", "添加书库文件夹", 94, nil, func() { v.pick(true, true) }).Children(func() { glyph("Plus", 11, ink); ui.Text("添加书库") })
		space(6)
		v.primary("打开漫画", "", func() { v.choose(false) }).Tooltip("打开本地漫画（Ctrl + O）")
		space(12)
		divider()
		space(8)
		v.button("最小化", "最小化", 40, nil, func() { v.win.Minimize() }).Children(func() { glyph("WinMin", 12, ink) })
		v.button("最大化", "最大化 / 还原", 40, nil, func() { v.win.ToggleMaximize() }).MaximizeButton().Children(func() {
			ui.Show(func() bool { v.revision.Get(); return v.win != nil && v.win.IsMaximized() }, func() { glyph("WinRestore", 13, ink) }, func() { glyph("WinMax", 13, ink) })
		})
		v.button("关闭窗口", "关闭", 40, nil, func() { v.win.Close() }).Style(s.Hover(s.Background(s.Hex("#e81123")), s.TextColor(paper))).Children(func() {
			ui.Icon(glyphs["WinClose"]).Style(s.Width(13), s.Height(13))
		})
	})
}

func (v *viewer) navItem(label string, target screen, click func()) {
	v.button(label, label, 76, nil, click).Style(s.Dynamic(func() s.Attr {
		if v.screen.Get() == target {
			return s.Of(s.Background(s.Hex("#ffffffc0")), s.BorderColor(s.Hex("#d6d6d6")), s.BorderWidth(1), s.FontWeight(s.Semibold))
		}
		return s.Of()
	})).Children(func() { ui.Text(label) })
}

func (v *viewer) primary(label, name string, fn func()) ui.Element {
	return ui.Row().Style(s.Gap(7), s.Padding(0, 14), s.Height(32), s.Radius(8), s.NoShrink(true), s.Background(mint), s.TextColor(paper), s.Align(s.Center), s.Justify(s.Center), s.Cursor(s.CursorPointer), s.Hover(s.Background(s.Hex("#333333")))).Focusable().Role(ui.RoleButton).Label(label).OnClick(fn).Children(func() {
		if name != "" {
			icon(name, paper)
		}
		ui.Text(label).Style(s.FontWeight(s.Semibold))
	})
}

func (v *viewer) readingView() {
	v.keys()
	normal := func() bool { return !v.full.Get() }
	ui.Show(normal, func() { v.navbar(); v.header() })
	v.stage = ui.Box().Style(s.Width(s.Fill), s.Height(0), s.Grow(1), s.Dynamic(func() s.Attr {
		v.revision.Get()
		cursor := s.CursorGrab
		if v.hideCursor && v.full.Get() && !v.toolbar.Get() {
			cursor = s.CursorNone
		}
		return s.Of(s.Cursor(cursor), s.Background(themes[v.theme]))
	})).
		Label("漫画页面").Focusable().FocusRing(false).OnScroll(v.scroll).OnPointer(v.pointer).OnPointerMove(v.mouseMove).OnHover(func(in bool) {
		if !in {
			v.setEdge(0)
		}
	}).
		OnPinch(func(ev ui.Pinch) { v.zoomAt(float64(ev.Scale), ev.X-v.viewport.w/2, ev.Y-v.viewport.h/2) }).Draw(v.paint)
	ui.Show(normal, v.footer)
	ui.Show(func() bool { return v.full.Get() && v.toolbar.Get() }, v.fullscreenControls)
}

func (v *viewer) fullscreenControls() {
	const bottomInset = 24
	motion := ui.Animate(&ui.Transition{
		Pose: true, Opacity: true,
		Animation:    ui.Animation{Duration: 200 * time.Millisecond, Ease: ui.EaseOut},
		ExitDuration: 150 * time.Millisecond, ExitEase: ui.EaseIn,
	})
	animate := func(hidden ...s.Attr) s.Attr {
		hidden = append(hidden, s.Opacity(0))
		return s.Of(motion, s.Enter(hidden...), s.Exit(hidden...))
	}
	ui.Overlay(func() {
		ui.Box().Style(s.Position(s.Absolute), s.Top(0), s.Bottom(0), s.Left(0), s.Right(0),
			s.Background(s.Hex("#00000026")), animate()).OnClick(func() { v.toolbar.Set(false) })
		ui.Column().Style(s.Position(s.Absolute), s.Left(0), s.Right(0), s.Top(0),
			animate(s.TranslatePercent(0, -100))).Children(v.header)
		ui.Column().Style(s.Position(s.Absolute), s.Left(28), s.Right(28), s.Bottom(bottomInset),
			animate(s.TranslatePercent(0, 100), s.Y(bottomInset))).Children(v.footer)
	})
}

func space(w int) { ui.Box().Style(s.Width(w), s.NoShrink(true)) }
func fill()       { ui.Box().Style(s.Grow(1)) }
func divider()    { ui.Box().Style(s.Width(1), s.Height(18), s.Background(line)) }

func (v *viewer) button(label, tip string, width int, active func() bool, click func()) ui.Element {
	b := ui.Row().Style(s.Width(width), s.Height(32), s.Align(s.Center), s.Justify(s.Center), s.Gap(6), s.Radius(8), s.NoShrink(true),
		s.Cursor(s.CursorPointer), s.NoWrap(true), s.FocusVisible(s.BorderColor(mint), s.BorderWidth(1)),
		s.Dynamic(func() s.Attr {
			if active != nil {
				v.revision.Get()
			}
			if active != nil && active() {
				return s.Of(s.Background(selected), s.TextColor(mint))
			}
			return s.Of(s.TextColor(ink), s.Hover(s.Background(line)), s.Pressed(s.Background(rail)))
		})).Role(ui.RoleButton).Label(label).Focusable().OnClick(click)
	if tip != "" && tip != label {
		b.Tooltip(tip)
	}
	return b
}
func (v *viewer) textButton(label, tip string, width int, active func() bool, click func()) {
	v.button(label, tip, width, active, click).Children(func() { ui.Text(label) })
}
func (v *viewer) iconButton(label, tip, glyph string, fn func()) {
	v.button(label, tip, 32, nil, fn).Children(func() { icon(glyph, ink) })
}

// Keep keyboard changes and the native dropdowns in sync without replaying
// a change when the toolbar is rebuilt on entering full screen.
func (v *viewer) choice(name string, width int, values []string, current func() int, apply func(int)) {
	choice := ui.NewSignal(values[current()])
	ui.Watch(func() int { v.revision.Get(); return current() }, func(i, _ int) { choice.Set(values[i]) })
	ui.Watch(choice.Get, func(value, _ string) {
		if i := slices.Index(values, value); i >= 0 && i != current() {
			apply(i)
		}
	})
	ui.Select(choice, values).Label(name).Style(s.MinWidth(width), s.Width(width), s.Height(32), s.Padding(0, 10), s.FontSize(12), s.FontWeight(400), s.Radius(8), s.Background(paper), s.BorderWidth(1), s.BorderColor(s.Hex("#dcdcdc")))
}

var fitNames = []string{"适合页面", "适合宽度", "实际大小"}
var filterNames = []string{"原图", "黑白增强", "AI 降噪 2×", "漫画高清"}
var filterModes = []reader.Flags{0, reader.Monochrome, reader.AIDenoise, reader.ComicHD}

func (v *viewer) header() {
	full := v.full.Peek()
	ui.Row().Style(s.Width(s.Fill), s.Height(46), s.Padding(0, 14), s.Align(s.Center), s.Background(s.Hex("#fbfbfb")), s.BorderWidth(0, 0, 1, 0), s.BorderColor(line)).Children(func() {
		if full {
			v.iconButton("返回书库", "返回书库", "ArrowLeft", v.stopReading)
			ui.Text(func() string { v.revision.Get(); return v.title }).Style(s.Grow(0), s.MinWidth(0), s.MaxWidth(200), s.Margin(0, 12, 0, 6), s.MaxLines(1), s.Ellipsis("…"))
			divider()
			space(10)
		}
		ui.Row().Style(s.Background(s.Hex("#efefef")), s.Padding(2), s.Radius(9), s.Align(s.Center)).Children(func() {
			for i, label := range []string{"单页", "双页"} {
				double := i == 1
				v.button(label, label+"阅读（M）", 54, nil, func() {
					if v.layout.Order.Double != double {
						v.order(func(o *reader.ReadingOrder) { o.Double = double })
					}
				}).Style(s.Height(30), s.Radius(7), s.Dynamic(func() s.Attr {
					v.revision.Get()
					if v.layout.Order.Double == double {
						return s.Of(s.Background(paper), s.FontWeight(s.Semibold), s.TextColor(ink), s.Shadow(s.BoxShadow{Y: 1, Blur: 3, Color: shadow}))
					}
					return s.Of(s.TextColor(dim))
				})).Children(func() { ui.Text(label) })
			}
		})
		space(8)
		v.choice("画质增强", 108, filterNames, func() int { return max(0, slices.Index(filterModes, v.layout.Filters)) }, func(i int) { v.toggleFilter(filterModes[i]) })
		fill()
		v.button("目录", "阅读目录（B）", 68, nil, v.showCatalog).Children(func() { glyph("List", 14, ink); ui.Text("目录").Style(s.FontSize(11.5)) })
		toolbarDivider()
		v.choice("适配方式", 106, fitNames, func() int { return int(v.layout.Fit) }, func(i int) { v.fit(reader.FitMode(i)) })
		toolbarDivider()
		v.iconButton("缩小", "缩小（−）", "minus", func() { v.zoomAt(1/1.15, 0, 0) })
		v.button("重置缩放", "重置缩放至 100%（0）", 54, nil, v.resetZoom).Children(func() {
			ui.Text(func() string { v.readingRevision.Get(); return fmt.Sprintf("%.0f%%", 100*v.layout.Zoom) }).Style(s.FontSize(11.5), s.FontWeight(s.Semibold), s.TextColor(dim))
		})
		v.iconButton("放大", "放大（+）", "plus", func() { v.zoomAt(1.15, 0, 0) })
		toolbarDivider()
		v.button("阅读设置", "", 92, nil, func() { v.dialog.Set("阅读设置") }).Children(func() { glyph("Settings", 14, ink); ui.Text("阅读设置").Style(s.FontSize(11.5)) })
		if full {
			v.iconButton("退出全屏", "退出全屏（F11 / Esc）", "ExitFullscreen", v.toggleFull)
		} else {
			v.iconButton("全屏", "全屏（F11）", "full", v.toggleFull)
		}
	})
}
func toolbarDivider() { space(10); divider(); space(10) }

func (v *viewer) pageLabel() string {
	v.readingRevision.Get()
	count := v.count()
	if count == 0 {
		return "— / —"
	}
	spread := v.layout.Order.Spread(v.anchor, count)
	if len(spread.Pages) == 2 {
		return fmt.Sprintf("%d–%d / %d", v.anchor+1, v.anchor+2, count)
	}
	return fmt.Sprintf("%d / %d", v.anchor+1, count)
}
func (v *viewer) metrics() string {
	v.readingRevision.Get()
	if v.fallback != "" {
		return v.fallback
	}
	if len(v.surface.Pages) == 0 {
		return "正在打开漫画…"
	}
	msg := fmt.Sprintf("%d 页 · %.0f ms · 缓存 %.0f MB", len(v.surface.Pages), float64(v.elapsed)/float64(time.Millisecond), float64(v.stats.Bytes)/(1<<20))
	if v.surface.CacheHits > 0 {
		msg += fmt.Sprintf(" · 命中 %d", v.surface.CacheHits)
	}
	if total := v.stats.Hits + v.stats.Misses; total > 0 {
		msg += fmt.Sprintf(" · %.0f%%", 100*float64(v.stats.Hits)/float64(total))
	}
	return msg
}

func (v *viewer) queueButton(back bool) {
	ui.Show(func() bool {
		v.revision.Get()
		return len(v.queue) > 1 || v.readerDetail != nil && len(v.readerDetail.chapters) > 1
	}, func() {
		label, name := "下一卷 / 下一章", "ChevronRight"
		if back {
			space(8)
			label, name = "上一卷 / 上一章", "ChevronLeft"
		}
		v.button(label, label, 28, nil, func() {
			if !v.opening && v.adjacent != nil {
				v.adjacent(back)
			}
		}).Disabled(func() bool { v.revision.Get(); return !v.canSwitch(back) }).Style(s.Height(28)).Children(func() { glyph(name, 12, ink) })
		if !back {
			space(8)
		}
	})
}

func (v *viewer) footer() {
	full := v.full.Peek()
	row := ui.Row().Style(s.Width(s.Fill), s.Align(s.Center), s.BorderColor(line), s.NoShrink(true))
	if full {
		row.Style(s.Height(58), s.Padding(0, 14), s.Background(s.Hex("#fffffff5")), s.BorderWidth(1), s.Radius(14), s.Shadow(s.BoxShadow{Y: 4, Blur: 18, Color: shadow}))
	} else {
		row.Style(s.Height(42), s.Padding(0, 16), s.Background(s.Hex("#fafafa")), s.BorderWidth(1, 0, 0, 0))
	}
	row.Children(func() {
		if full {
			ui.Box().Style(s.Width(7), s.Height(7), s.Margin(0, 9, 0, 4), s.Background(mint), s.Radius(4))
			ui.Text("阅读进度").Style(s.FontSize(11), s.TextColor(dim))
		} else {
			ui.Row().Style(s.Width(220), s.Align(s.Center), s.Gap(8)).Tooltip(v.metrics).Children(func() {
				ui.Box().Style(s.Width(16), s.Height(16), s.NoShrink(true), s.Background(s.Hex("#efefef")), s.Radius(8), s.Align(s.Center), s.Justify(s.Center)).Children(func() {
					ui.Box().Style(s.Width(5), s.Height(5), s.Radius(3), s.Background(s.Hex("#8f8f8f")))
				})
				ui.Text(v.metrics).Style(s.FontSize(11), s.TextColor(dim), s.MinWidth(0), s.MaxLines(1), s.Ellipsis("…"))
			})
		}
		v.queueButton(true)
		space(8)
		v.progressSlider(full)
		space(8)
		v.queueButton(false)
		width := 128
		if full {
			width = 80
		}
		ui.Row().Style(s.Width(width), s.Justify(s.End)).Children(func() {
			ui.Row().Style(s.Padding(0, 10), s.Height(25), s.Align(s.Center), s.BorderColor(s.Hex("#dedede")), s.BorderWidth(1), s.Background(paper), s.Radius(9), s.Cursor(s.CursorPointer), s.Hover(s.Background(selected))).Role(ui.RoleButton).Label("跳页").Focusable().Tooltip("点击快速跳页（G / Ctrl + G）").OnClick(func() { v.dialog.Set("跳页") }).Children(func() {
				ui.Text(v.pageLabel).Style(s.FontWeight(s.Semibold), s.FontSize(11.5), s.NoWrap(true))
			})
		})
		if full {
			space(8)
			v.iconButton("退出全屏", "退出全屏（F11 / Esc）", "ExitFullscreen", v.toggleFull)
		}
	})
}

func (v *viewer) progressSlider(full bool) {
	preview := ui.NewSignal("")
	left := ui.NewSignal(float32(0))
	v.track = ui.Box().Style(s.Height(30), s.Grow(1), s.MinWidth(58), s.Cursor(s.CursorPointer)).Label("阅读进度").
		OnHover(func(inside bool) {
			if !inside {
				preview.Set("")
			}
		}).
		OnPointerMove(func(x, y float32) {
			n := v.count()
			if n <= 1 {
				preview.Set("")
				return
			}
			page := v.pageAt(x) + 1
			r := v.track.Bounds()
			left.Set(max(12, min(r.X+x-52, v.viewport.w-116)))
			preview.Set(fmt.Sprintf("第 %d 页 · %.0f%%", page, 100*float64(page)/float64(n)))
		}).Draw(v.drawTrack).OnPointer(v.scrub)
	ui.Show(func() bool { return preview.Get() != "" && v.dialog.Get() == "" }, func() {
		ui.Overlay(func() {
			bottom := 54
			if full {
				bottom = 90
			}
			ui.Text(preview).PassThrough(true).Style(s.Position(s.Absolute), s.Left(left.Get), s.Bottom(bottom), s.Padding(5, 10),
				s.FontSize(11), s.FontWeight(s.Semibold), s.Background(s.Hex("#161616e6")), s.TextColor(paper), s.Radius(8),
				s.Shadow(s.BoxShadow{Y: 2, Blur: 8, Color: shadow}))
		})
	})
}

func (v *viewer) drawTrack(p *ui.Painter, r ui.Rect) {
	bar := ui.Rect{X: r.X + 8, Y: r.Y + r.H/2 - 2, W: max(1, r.W-16), H: 4}
	p.Fill(bar, s.Hex("#e5e5e5"), 2)
	if v.count() < 1 {
		return
	}
	filled := bar
	filled.W *= float32(v.anchor) / float32(max(1, v.count()-1))
	x := bar.X + filled.W
	if v.layout.Order.RTL {
		filled.X += bar.W - filled.W
		x = filled.X
	}
	p.Fill(filled, mint, 2)
	p.Fill(ui.Rect{X: x - 7, Y: bar.Y - 5, W: 14, H: 14}, mint, 7)
	p.Fill(ui.Rect{X: x - 5, Y: bar.Y - 3, W: 10, H: 10}, paper, 5)
}

func (v *viewer) pageAt(x float32) int {
	width := max(1, v.track.Bounds().W-16)
	ratio := (x - 8) / width
	if v.layout.Order.RTL {
		ratio = 1 - ratio
	}
	return min(v.count()-1, max(0, int(math.RoundToEven(1+float64(ratio)*float64(v.count()-1)))-1))
}
func (v *viewer) cancelScrub() {
	if v.scrubTimer != nil {
		v.scrubTimer.Stop()
		v.scrubTimer = nil
	}
}

func (v *viewer) scrub(ev ui.PointerEvent) {
	if ev.Button != 0 || v.count() == 0 {
		return
	}
	if ev.Kind == ui.PointerPress {
		v.scrubbing = true
		v.stopCoast()
		v.slide = pageSlide{}
	}
	if !v.scrubbing {
		return
	}
	// Update the thumb immediately but wait for a brief pause before doing
	// any I/O. A click or release always commits the last position now.
	if ev.Kind != ui.PointerCancel {
		target := v.layout.Order.Spread(v.pageAt(ev.X), v.count()).Anchor
		if target != v.anchor {
			if v.scrubTimer == nil {
				v.session.Suspend()
			}
			v.cancelScrub()
			v.anchor = target
			v.turnID++
			id := v.turnID
			v.scrubTimer = time.AfterFunc(55*time.Millisecond, func() {
				v.post(func() {
					if v.turnID == id && v.scrubbing && v.scrubTimer != nil {
						v.render(v.anchor < v.surface.Anchor, true)
					}
				})
			})
			v.track.Repaint()
			v.readingRevision.Set(v.readingRevision.Peek() + 1)
		}
	}
	if ev.Kind == ui.PointerRelease || ev.Kind == ui.PointerCancel {
		if v.scrubTimer != nil {
			v.render(v.anchor < v.surface.Anchor, true)
		}
		v.scrubbing = false
	}
}

func emptyMessage(p *ui.Painter, r ui.Rect, text string) {
	layout := p.ShapeText(text, s.FontSize(16), r.W-40)
	p.Text(layout, r.X+(r.W-layout.Width)/2, r.Y+(r.H-layout.Height)/2, dim)
}
func notice(p *ui.Painter, r ui.Rect, text string, failed bool) {
	l := p.ShapeText(text, s.Of(s.FontSize(14), s.MaxLines(3)), max(1, r.W-90))
	box := ui.Rect{X: r.X + (r.W-l.Width)/2 - 16, Y: r.Y + r.H - l.Height - 38, W: l.Width + 32, H: l.Height + 18}
	color := s.Hex("#161616eb")
	if failed {
		color = s.Hex("#662323fa")
	}
	p.Fill(box, color, 8)
	p.Text(l, box.X+16, box.Y+9, paper)
}

func (v *viewer) edgeCue(p *ui.Painter, r ui.Rect) {
	left := v.edge < 0
	back := left != v.layout.Order.RTL
	text := "下一页"
	if back {
		text = "上一页"
	}
	if v.layout.Order.Step(v.anchor, v.count(), back) == v.anchor {
		switch {
		case v.canSwitch(back):
			text = "下一"
			if back {
				text = "上一"
			}
			if v.readerDetail == nil {
				text += "卷"
			} else {
				text += "章"
			}
		case back:
			text = "已是首页"
		default:
			text = "已到末页"
		}
	}
	l := p.ShapeText(text, s.FontSize(11.5), 80)
	x, y := r.X+20, r.Y+r.H/2
	w := l.Width + 45
	if !left {
		x = r.X + r.W - w - 20
	}
	p.Fill(ui.Rect{X: x, Y: y - 18, W: w, H: 36}, s.Hex("#161616cc"), 18)
	tx, cx, dx := x+14, x+w-15, float32(-5)
	if left {
		tx, cx, dx = x+31, x+15, 5
	}
	p.Text(l, tx, y-l.Height/2, paper)
	var arrow ui.Path
	arrow.MoveTo(cx+dx, y-5)
	arrow.LineTo(cx, y)
	arrow.LineTo(cx+dx, y+5)
	p.StrokePath(&arrow, 1.6, paper)
}

func browseScroll(view ui.Element, scroll *ui.ScrollState, online bool) {
	view.TrackScroll(scroll).KeepScrollbars(true)
	// A Windows notch is 99 DIPs in MyGo. Preserve the original library
	// (216 DIP) and online (198 DIP) distances and ease repeated notches.
	step, rate, limit := float32(216), .18, 260.0
	if online {
		step, rate, limit = 198, .16, 250
	}
	var target float32
	view.OnScroll(func(e ui.ScrollEvent) bool {
		if e.Precise || e.Mods&ui.Ctrl != 0 || e.DY == 0 || scroll.MaxY() <= 0 {
			return false
		}
		from := scroll.Y()
		if !scroll.Scrolling() {
			target = from
		}
		target = min(scroll.MaxY(), max(0, target+e.DY*step/99))
		delta := math.Abs(float64(target - from))
		if delta < .5 {
			return false
		}
		ms := min(limit, max(150, 135+rate*delta))
		scroll.ScrollTo(0, target, ui.Animation{Duration: time.Duration(ms) * time.Millisecond, Ease: ui.EaseOut})
		return true
	})

}
