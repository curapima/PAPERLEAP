package main

import (
	"context"
	"fmt"
	"image"
	"net/url"
	"os"
	"path/filepath"
	"slices"

	"github.com/egoist/mygo"
	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"

	"paperleap/reader/online"
)

var (
	onlineSubtext   = s.Hex("#393939")
	onlineMuted     = s.Hex("#a8a8a8")
	onlineStrong    = s.Hex("#dcdcdc")
	onlineSecondary = s.Hex("#777777")
	onlineDanger    = s.Hex("#b42318")
)

func (v *viewer) onlineView() {
	o := &v.online
	ui.Column().Style(s.Width(s.Fill), s.MaxWidth(1360), s.AlignSelf(s.Center), s.Height(0), s.Grow(1), s.Padding(26, 40, 24)).Children(func() {
		ui.DynamicOn(o.version.Get, func(int) {
			v.beginCoverView()
			o.input, o.pad = nil, nil
			if d := o.detail; d != nil {
				v.onlineHeader(d.src)
				v.onlineContents(d)
			} else {
				v.onlineHeader(o.source)
				v.onlineBrowse()
			}
		})
		ui.Row().Style(s.Width(s.Fill), s.MarginTop(14), s.Align(s.Center), s.Gap(12), s.NoShrink(true)).Children(func() {
			ui.Column().Style(s.Width(0), s.Grow(1), s.Gap(8)).Children(func() {
				ui.Show(o.busy, func() { ui.ProgressBar(-1.0).Style(s.Width(s.Fill), s.Height(2), s.TextColor(mint)) })
				ui.Text(func() string {
					o.version.Get()
					if msg := o.status.Get(); msg != "" {
						return msg
					}
					if warning := o.shelf.Warning(); warning != "" {
						return warning
					}
					if d := o.detail; d != nil {
						return fmt.Sprintf("共 %d 个章节 · 双击章节或按回车开始阅读", len(d.chapters))
					}
					return fmt.Sprintf("已显示 %d 本 · 选择漫画查看章节", len(o.results.Get()))
				}).Style(s.Width(s.Fill), s.TextColor(onlineSecondary), s.MaxLines(3), s.Ellipsis("…"))
			})
			ui.Show(o.downloading, func() {
				v.outline("暂停下载", func() { o.stop(); o.status.Set("下载已暂停，点击下载会跳过已保存的页继续。") })
			}, func() {
				ui.Show(o.busy, func() {
					v.outline("取消", func() { o.stop(); o.status.Set("已取消，可以重新搜索或选择章节。") })
				})
			})
		})
	})
}

func (v *viewer) onlineHeader(src *online.Source) {
	o := &v.online
	ui.Row().Style(s.Width(s.Fill), s.Height(64), s.MarginBottom(20), s.Align(s.Center), s.NoShrink(true)).Children(func() {
		v.button("返回", "返回上一级（Esc / 鼠标侧键）", 36, nil, v.back).Style(s.Height(36), s.Margin(2, 14, 0, 2)).Children(func() { glyph("ArrowLeft", 15, ink) })
		ui.Column().Style(s.Grow(1), s.Gap(6), s.MarginTop(2)).Children(func() {
			ui.Text("在线书库").Style(s.FontSize(28), s.FontWeight(s.Semibold))
			ui.Text("发现喜欢的漫画，打开就能读").Style(s.TextColor(onlineSubtext))
		})
		if src.Scheme != "" {
			v.button("源设置", "源设置", 61, nil, func() { o.stop(); o.status.Set(""); v.sourceSettings(src) }).
				Disabled(func() bool { return o.downloading.Get() || (o.detail != nil && o.busy.Get()) }).
				Children(func() { ui.Text("源设置") })
		}
		v.textButton("插件目录", "安装可信的 .Source.exe 漫画源插件后重启程序", 74, nil, func() {
			dir := filepath.Join(v.root, "plugins")
			if err := os.MkdirAll(dir, 0700); err != nil {
				o.status.Set(err.Error())
				return
			}
			if err := mygo.Shell.OpenPath(dir); err != nil {
				o.status.Set(err.Error())
				return
			}
			o.status.Set("请只安装可信的漫画源插件。安装后重启程序即可使用。")
		})
		v.textButton("访问原站", src.Website, 74, nil, func() { v.sourceSite(src) })
	})
}

func (v *viewer) sourceSite(src *online.Source) {
	site, err := url.Parse(src.Website)
	if err != nil || site.Hostname() == "" || (site.Scheme != "https" && site.Scheme != "http") {
		ui.Current().Toast("这个漫画源没有提供可用的原站地址。")
		return
	}
	if err := mygo.Shell.OpenExternal(site.String()); err != nil {
		ui.Current().Toast(err.Error())
	}
}

func onlineFieldStyle() s.Attr {
	return s.Of(s.Background(chrome), s.BorderWidth(1), s.BorderColor(onlineStrong), s.Radius(8), s.FontSize(12.5), s.TextColor(ink),
		s.Hover(s.BorderColor(s.Hex("#bdbdbd"))), s.Focused(s.BorderColor(mint)),
		s.PlaceholderColor(onlineMuted), s.Disabled(s.Opacity(.45)))
}

// Reuse the original search box spacing for both the catalogue and the chapter filter.
func (v *viewer) onlineSearchField(value *ui.Signal[string], submit, clear func(), filter bool) {
	label, clearLabel, hint, height := "搜索漫画", "清除搜索内容", "输入漫画名称搜索，留空按回车浏览热门… (Ctrl + F)", 36
	if filter {
		label, clearLabel, hint, height = "筛选章节", "清除筛选", "筛选章节… (Ctrl + F)", 34
	}
	ui.Box().Style(s.Grow(1), s.MinWidth(80), s.Width(0), s.Height(height)).Children(func() {
		field := ui.TextInput(value).Search().Placeholder(hint).OnSubmit(submit)
		if filter {
			field.OnTextKey(func(k ui.TextKey) bool {
				if k.Key != ui.KeyEscape || value.Peek() == "" {
					return false
				}
				clear()
				return true
			})
		}
		field.Label(label).Style(onlineFieldStyle(), s.Width(s.Fill), s.Height(s.Fill), s.Padding(0, float32(height-4), 0, float32(height-2)))
		v.online.input = field
		ui.Box().Style(s.Position(s.Absolute), s.Left(height/2-6), s.Top(height/2-7), s.Height(14)).OnClick(func() { field.Focus() }).Children(func() { glyph("Search", 14, onlineMuted) })
		ui.Show(func() bool { return value.Get() != "" }, func() {
			v.button(clearLabel, clearLabel, 24, nil, func() { clear(); field.Focus() }).Style(s.Height(24), s.Position(s.Absolute), s.Right(6), s.Top(height/2-12)).Children(func() { glyph("WinClose", 9, dim) })
		})
	})
}

func (v *viewer) onlineBrowse() {
	o := &v.online
	picker := ui.NewSignal(o.source.ID)
	names := make([]string, len(o.sources))
	display := make(map[string]string, len(names))
	for i, src := range o.sources {
		names[i] = src.ID
		display[src.ID] = src.Name
	}
	ui.Row().Style(s.Width(s.Fill), s.Height(36), s.MarginBottom(20), s.Gap(12), s.Align(s.Center), s.NoShrink(true)).Children(func() {
		ui.SelectNamed(picker, names, func(id string) string { return display[id] }).Label("漫画源").Style(onlineFieldStyle(), s.Width(178), s.Height(36))
		ui.Watch(picker.Get, func(id, _ string) {
			if id == o.source.ID {
				return
			}
			for _, src := range o.sources {
				if src.ID == id {
					o.source = src
					v.searchOnline(false)
					o.redraw()
					break
				}
			}
		})
		v.onlineSearchField(o.query, func() { v.searchOnline(false) }, func() {
			o.query.Set("")
			if o.submitted != "" {
				v.searchOnline(false)
			}
		}, false)
		ui.Row().Style(s.Gap(8), s.Align(s.Center)).Children(func() {
			v.primary("搜索", "", func() { v.searchOnline(false) }).Style(s.Height(36), s.Padding(0, 16))
			v.outline("热门", func() { o.query.Set(""); v.searchOnline(false) }).Style(s.Height(36))
		})
	})
	if o.focusQuery {
		o.focusQuery = false
		v.onlineFocus()
	}
	ui.Text(func() string {
		o.results.Get()
		if o.submitted != "" {
			return "搜索：" + o.submitted
		}
		return "热门漫画"
	}).Style(s.FontSize(14), s.FontWeight(s.Semibold), s.MaxLines(1), s.Ellipsis("…"), s.MarginBottom(14))
	v.onlineGrid()
	ui.Show(func() bool { return !o.busy.Get() && o.more.Get() }, func() {
		ui.Row().Style(s.AlignSelf(s.Center), s.MarginTop(10)).Children(func() {
			ui.Show(o.retryMore, func() { v.outline("重试加载", func() { v.searchOnline(true) }) },
				func() { v.outline("加载更多", func() { v.searchOnline(true) }) })
		})
	})
}

func (v *viewer) onlineGrid() {
	o := &v.online
	size := ui.Current().Size()
	open := func(book online.Comic) { v.onlineBook(o.source, book, false, true) }
	// The WPF wrap panel reserves 24 DIP beside each 196 DIP cover. Keep
	// the unused strip at the right edge, rather than stretching columns.
	const stride = 220
	spare := func() float32 {
		// Deduct the window's two 1 DIP borders, the view's 40 DIP
		// side margins and a 3 DIP shadow allowance on each side.
		available := max(stride, min(1280, size.Get().Width-82)-6)
		return available - float32(int(available/stride)*stride) + 3
	}
	grid := ui.GridView(o.results, func(c online.Comic) string { return c.ID }, func(c online.Comic, r ui.ListRow) {
		r.Element().Style(s.Padding(0), s.Align(s.Start), s.Justify(s.Start), s.Radius(0), s.Overflow(s.Visible))
		src := o.source
		hover := ui.NewSignal(false)
		ui.Column().Style(s.Width(196), s.Align(s.Start)).OnHover(hover.Set).Children(func() {
			ui.Column().Style(s.Width(s.Fill), s.Cursor(s.CursorPointer)).Label(c.Title).Role(ui.RoleButton).Tooltip(c.Title).OnClick(func() { o.selected.Set(c.ID); open(c) }).Children(func() {
				items := o.results.Peek()
				v.onlineCover(src, c, len(items) > 0 && c == items[0], hover, r.Selected)
				ui.Text(c.Title).Style(s.Margin(12, 0, 0, 1), s.Width(195), s.MaxLines(1), s.Ellipsis("…"), s.FontSize(13), s.FontWeight(s.Semibold))
			})
			ui.Text("查看章节 →").Style(s.MarginTop(3), s.Padding(5, 2), s.FontSize(11.5), s.TextColor(onlineSubtext), s.Cursor(s.CursorPointer), s.Hover(s.Background(selected)), s.Radius(6)).
				Label("查看章节 →").Role(ui.RoleButton).OnClick(func() { v.onlineBook(src, c, false, false) })
		})
	}).CellSize(stride-0.5, 356).Select(o.selected).OnActivate(open).ItemLabel(func(c online.Comic) string { return c.Title }).
		Style(s.Height(0), s.Grow(1), s.Width(s.Fill), s.Gap(0), s.Padding(11, 0, 0, 3), s.PaddingRight(spare), s.Radius(0))
	browseScroll(grid.Element, o.scroll, true)
	ui.Show(func() bool { return !o.busy.Get() && len(o.results.Get()) == 0 && o.retry == nil }, func() {
		ui.Text("没有找到漫画，试试其他名称或漫画源。").Style(s.Position(s.Absolute), s.Top(s.Percent(56)), s.AlignSelf(s.Center), s.TextColor(onlineSecondary))
	})
	ui.Watch(o.scroll.Y, func(y, prev float32) {
		if y > prev && y > o.scroll.MaxY()-400 && !o.busy.Peek() && o.more.Peek() {
			v.searchOnline(true)
		}
	})
	o.pad = func(dx, dy int, activate bool) {
		list := o.results.Peek()
		if len(list) == 0 {
			return
		}
		i := slices.IndexFunc(list, func(c online.Comic) bool { return c.ID == o.selected.Peek() })
		if i < 0 {
			i = 0
		} else {
			i = max(0, min(len(list)-1, i+dx+dy*max(1, int(grid.Bounds().W-6)/stride)))
		}
		o.selected.Set(list[i].ID)
		grid.ScrollTo(i, s.Center)
		if activate {
			open(list[i])
		}
	}
}

func (v *viewer) onlineCover(src *online.Source, book online.Comic, initial bool, hover *ui.Signal[bool], focused func() bool) {
	o := &v.online
	c := card{recentBook: recentBook{cover: func(ctx context.Context) *image.RGBA {
		return o.store.Cover(ctx, o.shelf, src, book)
	}}, hover: hover, focused: focused}
	v.coverBox(c, 196, 272, initial)
}
