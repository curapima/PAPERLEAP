package main

import (
	"fmt"
	"math"
	"strconv"
	"strings"
	"time"

	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"

	"paperleap/reader"
	"paperleap/reader/gamepad"
)

// DialogBase retains MyGo's modal focus, Esc and backdrop handling. The
// settings flyout, reader drawer and centered panels use separate layouts.
func (v *viewer) dialogs() {
	v.toastViewport()
	ui.DynamicOn(v.dialog.Get, func(kind string) {
		if kind == "" {
			return
		}
		open := ui.NewSignal(true)
		ui.Watch(open.Get, func(on, _ bool) {
			if !on && v.dialog.Peek() == kind {
				v.dialog.Set("")
			}
		})
		ui.DialogBase(open, func(back, panel ui.Element) {
			// The drawer and jump prompt are children of the reader surface
			// in the original layout. Keep the toolbar and status bar clear.
			if (kind == "目录" || kind == "跳页") && !v.full.Peek() {
				back.Style(s.Padding(98, 0, 42, 0)).Draw(func(p *ui.Painter, r ui.Rect) {
					r.Y += 98
					r.H -= 140
					p.Fill(r, s.Hex("#00000038"), 0)
				})
			} else {
				back.Style(s.Background(s.Hex("#00000038")))
			}
			panel.FocusRing(false).Style(s.Width(340), s.MaxWidth(s.Percent(96)), s.Background(paper), s.BorderColor(line), s.BorderWidth(1),
				s.Radius(16), s.TextColor(ink), s.Font("Segoe UI Variable Text"), s.FontSize(12.5), s.Shadow(s.BoxShadow{Y: 9, Blur: 30, Color: s.RGBA(0, 0, 0, .14)}))
			switch kind {
			case "软件更新":
				panel.Style(s.Width(420), s.Padding(22, 24), s.Gap(16))
				v.updateDialog()
			case "阅读设置":
				back.Style(s.Align(s.End), s.Justify(s.Start), s.PaddingRight(14), s.Background(s.RGBA(0, 0, 0, 0)),
					s.PaddingTop(func() float32 {
						if !v.full.Get() {
							return 104
						}
						if v.toolbar.Get() {
							return 52
						}
						return 6
					}))
				panel.Style(s.Width(300), s.Radius(12), s.Padding(18), s.Shadow(s.BoxShadow{Y: 4, Blur: 18, Color: s.RGBA(0, 0, 0, .14)}))
				v.settings()
			case "目录":
				v.drawer(back, panel)
			case "跳页", "PDF 密码":
				panel.Style(s.Padding(22, 24))
				v.readerInput(kind == "PDF 密码")
			case "使用帮助":
				back.Style(s.Background(s.Hex("#00000040")))
				panel.Style(s.Width(660), s.Height(620), s.MaxHeight(s.Percent(96)), s.Padding(24, 28), s.Radius(18))
				v.shortcuts()
			case "清除本地记录":
				panel.Style(s.Padding(22, 24), s.Gap(14))
				ui.Row().Style(s.Width(s.Fill), s.Align(s.Center)).Children(func() {
					ui.Text(kind).Style(s.FontSize(16), s.FontWeight(s.Semibold))
					fill()
					v.dialogCloseButton(28)
				})
				ui.Text("将移除本地漫画的阅读进度。原文件、书库和在线记录会保留。").Style(s.Width(s.Fill), s.TextColor(dim))
				ui.Row().Style(s.Width(s.Fill)).Children(func() {
					fill()
					v.primary("确认清除", "", func() { v.db.ClearHistory(); v.dialog.Set(""); v.local.update() })
				})
			}
		})
	})
}

func (v *viewer) dialogCloseButton(size int) {
	ui.ButtonBase().FocusRingColor(s.Hex("#242424")).FocusRingOffset(1).Style(s.Width(size), s.Height(size), s.Radius(8), s.Cursor(s.CursorPointer), s.Hover(s.Background(selected))).
		Label("关闭").OnClick(func() { v.dialog.Set("") }).Children(func() {
		glyph("WinClose", 11, s.Hex("#3d3d3d"))
	})
}

func (v *viewer) settings() {
	ui.Text("阅读设置").Style(s.FontSize(15), s.FontWeight(s.Semibold))
	margin := ui.NewSignal(v.margin)
	ui.Row().Style(s.Width(s.Fill), s.Margin(16, 0, 6, 0)).Children(func() {
		ui.Text("全屏留白").Style(s.TextColor(dim))
		fill()
		ui.Text(func() string { return strconv.FormatFloat(margin.Get(), 'f', -1, 64) + "%" }).Style(s.FontWeight(s.Semibold))
	})
	saveMargin := func() { v.margin = margin.Peek(); v.saveSettings() }
	slider := ui.SliderBase(margin, 0, 15, ui.SliderOptions{Step: .5, LargeStep: 2}).
		Label("全屏留白百分比").FocusRing(false).
		Style(s.Width(s.Fill), s.Height(22), s.Padding(0, 7.5), s.Cursor(s.CursorPointer)).
		OnChange(saveMargin)
	slider.Draw(func(p *ui.Painter, r ui.Rect) {
		if slider.FocusVisible() {
			p.StrokeDashed(r, dim, 0, 1)
		}
		mid := r.Y + r.H/2
		x := r.X + 7.5 + (r.W-15)*float32(margin.Peek()/15)
		p.Fill(ui.Rect{X: r.X, Y: mid - 2, W: r.W, H: 4}, s.Hex("#e7e7e7"), 2)
		p.Fill(ui.Rect{X: r.X, Y: mid - 2, W: x - r.X, H: 4}, mint, 2)
		p.Fill(ui.Rect{X: x - 8.5, Y: mid - 7.5, W: 17, H: 17}, s.RGBA(0, 0, 0, .09), 8.5)
		p.Fill(ui.Rect{X: x - 7.5, Y: mid - 7.5, W: 15, H: 15}, mint, 7.5)
		p.Fill(ui.Rect{X: x - 5.5, Y: mid - 5.5, W: 11, H: 11}, paper, 5.5)
	})
	ui.Watch(margin.Get, func(_, _ float64) { slider.Repaint() })
	ui.Text("阅读背景").Style(s.Margin(16, 0, 7, 0), s.TextColor(dim))
	setTheme := func(i int) { v.theme = i; v.saveSettings() }
	var themes []settingTarget
	ui.Row().Style(s.Width(s.Fill), s.Padding(2), s.Background(s.Hex("#efefef")), s.Radius(9)).Children(func() {
		for i, name := range []string{"纸白", "暖纸", "暗夜"} {
			choose := func() { setTheme(i) }
			button := ui.ButtonBase().Label(name).OnClick(choose).
				Style(s.Width(0), s.Grow(1), s.Height(30), s.Radius(7), s.Cursor(s.CursorPointer), s.Dynamic(func() s.Attr {
					v.revision.Get()
					if v.theme == i {
						return s.Of(s.Background(paper), s.BorderWidth(1), s.BorderColor(s.Hex("#dcdcdc")), s.TextColor(ink), s.FontWeight(s.Semibold))
					}
					return s.Of(s.TextColor(dim), s.Hover(s.Background(s.Hex("#e7e7e7")), s.TextColor(ink)))
				})).Children(func() { ui.Text(name) })
			themes = append(themes, settingTarget{button, choose})
		}
	})
	ui.Box().Style(s.Width(s.Fill), s.Height(1), s.Background(line), s.Margin(16, 0, 10, 0))
	check := func(label, tip string, key ui.Key, initial bool, apply func(*reader.ReadingOrder, bool)) settingTarget {
		value := ui.NewSignal(initial)
		update := func() { v.order(func(order *reader.ReadingOrder) { apply(order, value.Peek()) }) }
		toggle := func() { value.Set(!value.Peek()); update() }
		ui.Shortcut(0, key, toggle)
		box := ui.CheckboxBase(value).Label(label).OnChange(update).
			Style(s.Margin(6, 0), s.Gap(5), s.Cursor(s.CursorPointer)).Children(func() {
			ui.Box().Style(s.Width(13), s.Height(13), s.BorderWidth(1), s.BorderColor(s.Hex("#737373")), s.Align(s.Center), s.Justify(s.Center)).
				Children(func() { ui.Show(value, func() { glyph("Check", 10, ink) }) })
			ui.Text(label).Tooltip(tip)
		})
		return settingTarget{box, toggle}
	}
	rtl := check("从右向左翻页（日漫）", "切换阅读方向（R）", ui.KeyR, v.layout.Order.RTL, func(order *reader.ReadingOrder, on bool) { order.RTL = on })
	cover := check("双页时单独显示封面", "封面单独显示（C）", ui.KeyC, v.layout.Order.CoverSingle, func(order *reader.ReadingOrder, on bool) { order.CoverSingle = on })
	showHelp := func() { v.dialog.Set("使用帮助") }
	help := v.outline("快捷键与手势指南    F1", showHelp).Style(s.Margin(12, 0, 0, 0), s.Width(s.Fill), s.Height(32))
	ui.Shortcut(0, ui.KeyF1, showHelp)
	ui.Shortcut(0, ui.KeySlash, showHelp)
	ui.Shortcut(ui.Shift, ui.KeySlash, showHelp)
	ui.Shortcut(ui.Alt, ui.KeyLeft, v.back)
	ui.Shortcut(0, ui.KeyT, func() { setTheme((v.theme + 1) % 3) })
	ui.Shortcut(0, ui.KeyF11, func() { v.dialog.Set(""); v.toggleFull() })
	ui.Shortcut(ui.Ctrl, ui.KeyO, func() { v.dialog.Set(""); v.choose(false) })
	ui.Shortcut(0, ui.KeyH, func() { v.toggleFilter(reader.ComicHD) })
	ui.Shortcut(0, ui.KeyE, func() { v.toggleFilter(reader.Monochrome) })
	ui.Shortcut(0, ui.KeyI, func() { v.toggleFilter(reader.AIDenoise) })
	v.bindSettingsPad([][]settingTarget{{{slider, nil}}, themes, {rtl}, {cover}, {{help, showHelp}}}, margin, saveMargin)
	slider.Focus()
}

type settingTarget struct {
	element ui.Element
	confirm func()
}

// Follow actual focus so the D-pad works after a mouse click or Tab too.
func (v *viewer) bindSettingsPad(rows [][]settingTarget, margin *ui.Signal[float64], save func()) {
	v.settingsPad = func(cmd gamepad.Command) {
		if v.dialog.Peek() != "阅读设置" {
			return
		}
		for y, row := range rows {
			for x, target := range row {
				if !target.element.Focused() {
					continue
				}
				dx, dy := 0, 0
				switch cmd {
				case gamepad.Confirm:
					if target.confirm != nil {
						target.confirm()
					}
					return
				case gamepad.Left:
					dx = -1
				case gamepad.Right:
					dx = 1
				case gamepad.Up:
					dy = -1
				case gamepad.Down:
					dy = 1
				default:
					return
				}
				if y == 0 && dx != 0 {
					margin.Set(min(15, max(0, margin.Peek()+float64(dx)*.5)))
					save()
					return
				}
				next := rows[min(len(rows)-1, max(0, y+dy))]
				if dy != 0 && len(next) > 1 {
					x = v.theme
				}
				next[min(len(next)-1, max(0, x+dx))].element.Focus(ui.FocusOptions{FocusVisible: true})
				return
			}
		}
	}
	ui.OnCleanup(func() { v.settingsPad = nil })
}

// WPF Math.Round uses midpoint-to-even rounding on the zero-based index.
func jumpPreset(n, percent int) int {
	return int(math.RoundToEven(float64(max(n-1, 0)) * float64(min(100, max(0, percent))) / 100))
}

func (v *viewer) readerInput(pdf bool) {
	current := strconv.Itoa(v.anchor + 1)
	title, placeholder, action := "跳转到指定页", "输入页码后按回车…", "跳转"
	hint := fmt.Sprintf("当前第 %s 页，请输入 1 – %d 之间的页码", current, v.count())
	if pdf {
		title, placeholder, action, current, hint = "PDF 密码", "输入密码后按回车…", "确定", "", "输入此 PDF 的打开密码"
	}
	ui.Row().Style(s.Width(s.Fill), s.Align(s.Center), s.Margin(0, 0, 14, 0)).Children(func() {
		ui.Text(title).Style(s.FontSize(16), s.FontWeight(s.Semibold))
		fill()
		v.dialogCloseButton(28)
	})
	ui.Text(hint).Style(s.FontSize(11.5), s.TextColor(dim), s.Margin(0, 0, 10, 0))
	jump := func(index int) {
		v.jump(index)
		v.dialog.Set("")
		ui.Current().AddToast(ui.Toast{ID: "jump", Title: fmt.Sprintf("已跳转至第 %d 页", v.anchor+1), Timeout: 1100 * time.Millisecond})
	}
	value := ui.NewSignal(current)
	ui.Row().Style(s.Width(s.Fill), s.Gap(8), s.Align(s.Center)).Children(func() {
		field := ui.TextInput(value).Password(pdf).Placeholder(placeholder)
		field.Style(s.Height(36), s.Width(0), s.Grow(1), s.Radius(8), s.Padding(7, 10), s.BorderWidth(1), s.Background(paper), s.TextColor(ink), s.BorderColor(s.Hex("#dcdcdc")), s.Focused(s.BorderColor(mint)))
		submit := func() {
			if pdf {
				pw := value.Peek()
				if pw == "" {
					return
				}
				value.Set("")
				v.dialog.Set("")
				v.openLocal(v.retryPath, -2, pw)
				return
			}
			n, err := strconv.ParseInt(strings.TrimSpace(value.Peek()), 10, 32)
			if err != nil {
				field.Focus()
				field.SetTextSelection(0, len(value.Peek()))
				ui.Current().AddToast(ui.Toast{ID: "jump", Title: "请输入有效数字页码", Timeout: 1200 * time.Millisecond})
				return
			}
			jump(min(v.count()-1, max(0, int(n)-1)))
		}
		field.OnSubmit(submit)
		field.Focus()
		field.SetTextSelection(0, len(current))
		v.primary(action, "", submit).Style(s.Height(36), s.Padding(0, 16))
	})
	if pdf {
		return
	}
	ui.Row().Style(s.Width(s.Fill), s.Margin(14, 0, 0, 0)).Children(func() {
		for i, title := range []string{"首页", "25%", "50%", "75%", "末页"} {
			ui.ButtonBase().Style(s.Width(0), s.Grow(1), s.Height(28), s.Radius(8), s.FontSize(11), s.FontWeight(s.Medium), s.Cursor(s.CursorPointer), s.Hover(s.Background(selected))).
				OnClick(func() { jump(jumpPreset(v.count(), i*25)) }).Children(func() { ui.Text(title) })
		}
	})
}
