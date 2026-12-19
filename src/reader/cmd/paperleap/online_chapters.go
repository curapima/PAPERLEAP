package main

import (
	"context"
	"fmt"
	"slices"

	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"

	"paperleap/reader/online"
)

func groupName(group string) string {
	switch group {
	case "chapter":
		return "连载章节"
	case "book":
		return "单行本"
	case "":
		return "全部章节"
	}
	return group
}

func (v *viewer) onlineContents(d *onlineDetail) {
	o := &v.online
	progress := o.shelf.Find(d.src.ID, d.book.ID).Progress
	resuming := func(i int) bool {
		return progress != nil && i >= 0 && i < len(d.chapters) && d.chapters[i].ID == progress.ChapterID && d.chapters[i].Group == progress.Group
	}
	start := func(i int) {
		first := 0
		if resuming(i) {
			first = progress.PageIndex
		}
		v.openOnlineChapter(d, i, first)
	}
	ui.Row().Style(s.Width(s.Fill), s.Height(0), s.Grow(1), s.Gap(32)).Children(func() {
		ui.ScrollView().Style(s.Width(220), s.Height(s.Fill), s.NoShrink(true), s.Align(s.Start)).Children(func() {
			v.onlineCover(d.src, d.book, true, nil, nil)
			ui.Text(d.book.Title).Style(s.Width(s.Fill), s.Margin(18, 0, 16), s.FontSize(20), s.FontWeight(s.Semibold))
			disabled := func() bool { return o.busy.Get() || d.current.Get() < 0 }
			ui.Row().Style(s.Width(s.Fill), s.Height(32), s.Align(s.Center), s.Justify(s.Center), s.Radius(8), s.Background(mint), s.TextColor(paper), s.Cursor(s.CursorPointer),
				s.Hover(s.Background(s.Hex("#373737"))), s.Disabled(s.Opacity(.35))).Role(ui.RoleButton).Focusable().
				Disabled(disabled).OnClick(func() { start(d.current.Peek()) }).Children(func() {
				ui.Text(func() string {
					if resuming(d.current.Get()) {
						return "继续阅读"
					}
					return "开始阅读"
				}).Style(s.FontWeight(s.Semibold))
			})
			ui.Show(d.added, func() {
				v.outline("已收藏（点击移出）", func() { v.setOnlineShelf(d, false) }).Style(s.Margin(8, 0, 16), s.Width(s.Fill)).Disabled(o.busy)
			}, func() {
				v.outline("收藏到书架", func() { v.setOnlineShelf(d, true) }).Style(s.Margin(8, 0, 16), s.Width(s.Fill)).Disabled(o.busy)
			})
			v.onlineDownloads(d)
		})
		ui.Column().Style(s.Width(0), s.Grow(1), s.Height(s.Fill)).Children(func() {
			v.onlineChapterList(d, start)
		})
	})
}

func (v *viewer) onlineChapterList(d *onlineDetail, start func(int)) {
	o := &v.online
	var groups []string
	counts := map[string]int{}
	for _, ch := range d.chapters {
		if counts[ch.Group] == 0 {
			groups = append(groups, ch.Group)
		}
		counts[ch.Group]++
	}
	visible := ui.NewMemoFunc(d.visible, slices.Equal[[]int])
	ui.Row().Style(s.Width(s.Fill), s.Height(30), s.MarginBottom(12), s.Align(s.Center), s.Gap(10)).Children(func() {
		ui.Text("章节目录").Style(s.FontSize(18), s.FontWeight(s.Semibold))
		if len(groups) > 0 {
			ui.Text(func() string {
				n, total := len(visible.Get()), counts[d.group.Get()]
				if n != total {
					return fmt.Sprintf("匹配 %d / %d 话", n, total)
				}
				return fmt.Sprintf("共 %d 话", n)
			}).Style(s.MarginTop(2), s.Padding(3, 8), s.FontSize(10.5), s.TextColor(dim), s.FontWeight(s.Medium), s.Background(chrome), s.BorderWidth(1), s.BorderColor(s.Hex("#e5e5e5")), s.Radius(7))
		}
		fill()
		v.button("章节排序", "切换章节正序 / 倒序排列", 134, nil, func() {
			p := v.db.Preferences()
			p.ChapterDescending = !d.descending.Peek()
			d.descending.Set(p.ChapterDescending)
			v.db.SetPreferences(p)
		}).Style(s.Height(30), s.Background(chrome), s.BorderWidth(1), s.BorderColor(onlineStrong), s.Gap(6)).Disabled(o.busy).Children(func() {
			glyph("Sort", 12, ink)
			ui.Text(func() string {
				if d.descending.Get() {
					return "倒序（最新优先）"
				}
				return "正序（从首话起）"
			}).Style(s.FontSize(11.5))
		})
	})
	ui.Row().Style(s.Width(s.Fill), s.Gap(10), s.Height(34), s.MarginBottom(12)).Disabled(o.busy).Children(func() {
		if len(groups) > 1 {
			ui.SelectNamed(d.group, groups, groupName).Label("章节分组").Style(onlineFieldStyle(), s.Height(34), s.Width(156))
		}
		ui.Row().Style(s.MaxWidth(320), s.Width(0), s.Grow(1)).Children(func() {
			v.onlineSearchField(d.filter, func() { start(d.current.Peek()) }, func() { d.filter.Set("") }, true)
		})
	})
	list := ui.List(visible, func(i int) int { return i }, func(i int, r ui.ListRow) {
		ch := d.chapters[i]
		hover := ui.NewSignal(false)
		r.Element().OnHover(hover.Set)
		ui.Row().Style(s.Width(s.Fill), s.Height(38), s.Padding(0, 12), s.Align(s.Center), s.Gap(12), s.Radius(8), s.BorderWidth(1), s.Cursor(s.CursorPointer),
			s.Dynamic(func() s.Attr {
				if r.Selected() {
					return s.Of(s.Background(chrome), s.BorderColor(onlineStrong), s.FontWeight(s.Semibold))
				}
				return s.Of(s.BorderColor(s.Transparent), s.Hover(s.Background(s.Hex("#efefef"))))
			})).Children(func() {
			ui.Text(ch.Title).Style(s.MinWidth(0), s.Grow(1), s.MaxLines(1), s.Ellipsis("…"))
			ui.Show(hover, func() { ui.Text("双击阅读 →").Style(s.FontSize(11), s.TextColor(onlineMuted)) })
		})
	}).RowHeight(42).RowStyle(s.Of(s.Padding(0), s.Justify(s.Start))).Select(d.current).SelectionColor(s.Transparent).SelectionTextColor(ink).
		OnActivate(start).RowLabel(func(i int) string { return d.chapters[i].Title }).Style(s.Height(0), s.Grow(1), s.Width(s.Fill), s.Padding(0), s.BorderWidth(0))
	list.Disabled(o.busy)
	list.TrackScroll(d.scroll).KeepScrollbars(true)
	ui.WatchFunc(visible.Get, func(rows, _ []int) {
		if len(rows) == 0 {
			d.current.Set(-1)
			return
		}
		i := 0
		p := o.shelf.Find(d.src.ID, d.book.ID).Progress
		if p != nil {
			for j, index := range rows {
				ch := d.chapters[index]
				if ch.ID == p.ChapterID && ch.Group == p.Group {
					i = j
					break
				}
			}
		}
		d.current.Set(rows[i])
		list.ScrollTo(i, s.Center)
	}, slices.Equal[[]int])
	ui.Show(func() bool { return len(visible.Get()) == 0 && len(d.chapters) > 0 }, func() {
		ui.Column().Style(s.Position(s.Absolute), s.Top(s.Percent(50)), s.AlignSelf(s.Center), s.Gap(12), s.Align(s.Center)).Children(func() {
			ui.Text("没有匹配的章节").Style(s.FontSize(14), s.FontWeight(s.Semibold))
			v.outline("清除筛选", func() { d.filter.Set(""); v.onlineFocus() })
		})
	})
	o.pad = func(dx, dy int, activate bool) {
		rows := visible.Peek()
		if len(rows) == 0 || o.busy.Peek() {
			return
		}
		i := min(len(rows)-1, max(0, slices.Index(rows, d.current.Peek())+dy+dx))
		d.current.Set(rows[i])
		list.ScrollTo(i, s.Center)
		if activate {
			start(rows[i])
		}
	}
}

func (v *viewer) onlineDownloads(d *onlineDetail) {
	o := &v.online
	ui.Row().Style(s.Height(22), s.PaddingLeft(3), s.Gap(5), s.Cursor(s.CursorPointer), s.Align(s.Center)).Label("下载与管理").Role(ui.RoleButton).Focusable().
		OnClick(func() { d.expanded.Set(!d.expanded.Peek()) }).Children(func() {
		ui.Box().Style(s.Width(18), s.Height(18), s.BorderWidth(1), s.BorderColor(onlineSubtext), s.Radius(9), s.Align(s.Center), s.Justify(s.Center),
			s.Rotate(func() float32 {
				if d.expanded.Get() {
					return 180
				}
				return 0
			})).Children(func() { glyph("ChevronDown", 9, onlineSubtext) })
		ui.Text("下载与管理")
	})
	ui.Show(d.expanded, func() {
		const initial = "离线章节不会被临时缓存清理"
		hint := ui.NewSignal(initial)
		ui.Text(hint).Style(s.Width(s.Fill), s.Margin(10, 0), s.TextColor(onlineSecondary), s.FontSize(11.5))
		ui.Watch(d.current.Get, func(i, _ int) {
			hint.Set(initial)
			if i < 0 || i >= len(d.chapters) {
				return
			}
			id := d.chapters[i].ID
			ctx, cancel := context.WithCancel(v.ctx)
			ui.OnCleanup(cancel)
			v.work.Go(func() {
				pages := o.store.CachedPages(d.src, d.book.ID, id)
				if len(pages) == 0 || ctx.Err() != nil {
					return
				}
				n := o.store.Downloaded(pages)
				v.post(func() {
					if ctx.Err() == nil && !o.busy.Peek() && hint.Peek() == initial {
						hint.Set(fmt.Sprintf("已离线保存 %d/%d 页", n, len(pages)))
					}
				})
			})
		})
		button := func(label string, fn func(online.Chapter)) {
			v.outline(label, func() {
				if ch, ok := d.selection(); ok && !o.busy.Peek() {
					fn(ch)
				}
			}).Style(s.Height(30), s.FontSize(11.5), s.Padding(0, 10), s.Disabled(s.Opacity(.35))).Disabled(func() bool { return o.busy.Get() || d.current.Get() < 0 })
		}
		row := func(mount func()) { ui.Row().Style(s.MarginBottom(8), s.Gap(6)).Children(mount) }
		row(func() {
			button("下载本章", func(ch online.Chapter) { v.downloadOnline(d, []online.Chapter{ch}, hint) })
			button("下载本组", func(ch online.Chapter) {
				var queue []online.Chapter
				for _, c := range d.chapters {
					if c.Group == ch.Group {
						queue = append(queue, c)
					}
				}
				v.downloadOnline(d, queue, hint)
			})
		})
		row(func() {
			v.outline("更新目录", func() { v.onlineChapters(d, true, false) }).Style(s.Height(30), s.FontSize(11.5), s.Padding(0, 10), s.Disabled(s.Opacity(.35))).Disabled(o.busy)
			button("刷新地址", func(ch online.Chapter) {
				v.onlineTask("正在刷新图片地址…", func(ctx context.Context) (func(), error) {
					pages, err := o.store.Pages(ctx, d.src, d.book.ID, ch.ID, true)
					saved := o.store.Downloaded(pages)
					return func() {
						hint.Set(fmt.Sprintf("已离线保存 %d/%d 页", saved, len(pages)))
						o.status.Set("本章图片地址已更新，可以重新阅读或继续下载。")
					}, err
				})
			})
		})
		v.button("删除本章下载", "只删除离线文件，保留缓存与进度", 90, nil, func() {
			ch, ok := d.selection()
			if !ok || o.busy.Peek() {
				return
			}
			v.onlineTask("正在删除离线文件…", func(ctx context.Context) (func(), error) {
				pages := o.store.CachedPages(d.src, d.book.ID, ch.ID)
				if err := ctx.Err(); err != nil {
					return nil, err
				}
				err := o.store.Remove(pages)
				return func() {
					hint.Set("本章离线下载已删除")
					o.status.Set("目录与阅读进度已保留；普通浏览缓存仍按 1 GB 上限自动清理。")
				}, err
			})
		}).Style(s.Height(30), s.Disabled(s.Opacity(.35))).Disabled(func() bool { return o.busy.Get() || d.current.Get() < 0 }).Children(func() {
			ui.Text("删除本章下载").Style(s.TextColor(onlineDanger), s.FontSize(11.5))
		})
	})
}

func (v *viewer) downloadOnline(d *onlineDetail, queue []online.Chapter, hint *ui.Signal[string]) {
	o := &v.online
	if !v.setOnlineShelf(d, true) {
		return
	}
	v.onlineTask("正在准备下载…", func(ctx context.Context) (func(), error) {
		for i, ch := range queue {
			err := o.store.Download(ctx, d.src, d.book.ID, ch.ID, func(done, total int) {
				text := fmt.Sprintf("正在保存离线章节 %d/%d · %s · %d/%d 页", i+1, len(queue), ch.Title, done, total)
				v.post(func() {
					if ctx.Err() == nil {
						o.status.Set(text)
						hint.Set(fmt.Sprintf("%s：%d/%d 页", ch.Title, done, total))
					}
				})
			})
			if err != nil {
				return nil, fmt.Errorf("%w 已下载页保留，可稍后继续。", err)
			}
		}
		return func() {
			o.status.Set(fmt.Sprintf("已保存 %d 个章节。可从书架离线阅读，下载不会被临时缓存清理。", len(queue)))
			hint.Set("下载完成 · 已保存在本机")
		}, nil
	})
	o.downloading.Set(true)
}
