package main

import (
	"fmt"
	"path/filepath"
	"time"

	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"

	"paperleap/reader/library"
)

// A reader queue is always in playback order, independent of filters or
// reverse sorting on the chapter screen. target indexes the unfiltered book.
type drawerEntry struct {
	title, badge, path string
	target             int
}

type drawerQueue struct {
	title, unit string
	current     int
	entries     []drawerEntry
}

func chapterQueue(d *onlineDetail, active int) *drawerQueue {
	q := &drawerQueue{title: d.book.Title, unit: "话", current: -1}
	if active < 0 || active >= len(d.chapters) {
		return q
	}
	for i, ch := range d.chapters {
		if ch.Group != d.chapters[active].Group {
			continue
		}
		badge := fmt.Sprintf("#%d", len(q.entries)+1)
		if i == active {
			badge = "当前"
			q.current = len(q.entries)
		}
		q.entries = append(q.entries, drawerEntry{title: ch.Title, badge: badge, target: i})
	}
	return q
}

func volumeQueue(db *library.Store, paths []string, current int) *drawerQueue {
	if current < 0 || current >= len(paths) {
		return &drawerQueue{title: "阅读目录", current: -1}
	}
	folder := filepath.Dir(paths[current])
	q := &drawerQueue{title: filepath.Base(folder), unit: "卷", current: current}
	for i, p := range paths {
		badge := "未读"
		if i == current {
			badge = "当前"
		} else if progress, ok := db.Find(p); ok {
			badge = fmt.Sprintf("%.0f%%", progress.Percent())
		}
		q.entries = append(q.entries, drawerEntry{title: bookTitle(p), badge: badge, path: p, target: i})
	}
	return q
}

func (v *viewer) drawer(back, panel ui.Element) {
	back.Style(s.Align(s.End))
	panel.Style(s.Height(s.Fill), s.Radius(0), s.BorderWidth(0, 0, 0, 1), s.Enter(s.X(340)), s.Exit(s.X(340)),
		ui.Animate(&ui.Transition{Pose: true, Animation: ui.Animation{
			Duration: 200 * time.Millisecond, Ease: func(t float32) float32 { return 1 - (1-t)*(1-t)*(1-t) },
		}, ExitDuration: 160 * time.Millisecond, ExitEase: func(t float32) float32 { return t * t * t }}))
	ui.Shortcut(0, ui.KeyB, func() { v.dialog.Set("") })
	if d := v.readerDetail; d != nil {
		v.drawerContents(chapterQueue(d, v.readerChapter), d)
	} else {
		// Direct opens discover sibling volumes in the background. Rebuild
		// only once the queue changes, even if the drawer was already open.
		ui.DynamicOn(func() int { v.revision.Get(); return len(v.queue) }, func(_ int) {
			v.drawerContents(volumeQueue(v.db, v.queue, v.queueIndex), nil)
		})
	}
}

func (v *viewer) drawerContents(q *drawerQueue, d *onlineDetail) {
	ui.Row().Style(s.Width(s.Fill), s.Padding(18, 14, 14, 20), s.Align(s.Center)).Children(func() {
		ui.Column().Style(s.Width(0), s.Grow(1), s.Gap(3)).Children(func() {
			ui.Text(q.title).Style(s.Width(s.Fill), s.FontSize(16), s.FontWeight(s.Semibold), s.MaxLines(1), s.Ellipsis("…"))
			if q.current >= 0 {
				subtitle := fmt.Sprintf("共 %d %s · 当前第 %d %s", len(q.entries), q.unit, q.current+1, q.unit)
				ui.Text(subtitle).Style(s.FontSize(11.5), s.TextColor(dim))
			}
		})
		v.dialogCloseButton(32)
	})
	open := func(i int) {
		if i < 0 || i >= len(q.entries) || v.opening || v.dialog.Peek() != "目录" {
			return
		}
		v.dialog.Set("")
		if i == q.current {
			return
		}
		if (i == q.current-1 || i == q.current+1) && v.adjacent != nil {
			v.adjacent(i < q.current)
			return
		}
		item := q.entries[i]
		page := 0
		if i < q.current {
			page = -1
		}
		if d != nil {
			v.openOnlineChapter(d, item.target, page)
		} else {
			v.openLocal(item.path, page, "")
		}
	}
	ui.Row().Style(s.Margin(0, 18, 12, 18), s.Padding(0, 0, 12, 0), s.BorderWidth(0, 0, 1, 0), s.BorderColor(line), s.Gap(8)).Children(func() {
		for i, label := range []string{"← 上一卷 / 章", "下一卷 / 章 →"} {
			dest := q.current - 1 + 2*i
			v.outline(label, func() { open(dest) }).Disabled(!v.canSwitch(i == 0)).
				Style(s.Width(0), s.Grow(1), s.FontSize(11.5), s.Height(32), s.Disabled(s.Opacity(.35)))
		}
	})
	if len(q.entries) == 0 {
		ui.Box().Style(s.Width(s.Fill), s.Grow(1), s.Align(s.Center), s.Justify(s.Center)).Children(func() {
			ui.Text("当前漫画没有同目录的其它卷或章节").Style(s.FontSize(12), s.TextColor(dim))
		})
		return
	}
	list := ui.List(q.entries, func(e drawerEntry) int { return e.target }, func(entry drawerEntry, row ui.ListRow) {
		// Each drawer list is an immutable queue snapshot.
		i := ui.Untrack(row.Index)
		btn := ui.Row().Style(s.Width(s.Fill), s.Height(35), s.Align(s.Center), s.Gap(10), s.Padding(0, 12), s.Radius(8), s.Cursor(s.CursorPointer)).
			OnClick(func() { open(i) })
		if i == q.current {
			btn.Style(s.Background(mint), s.TextColor(paper))
		} else {
			btn.Style(s.Hover(s.Background(s.Hex("#f2f2f2"))))
		}
		btn.Children(func() {
			ui.Text(entry.title).Style(s.Width(0), s.Grow(1), s.FontSize(12.5), s.FontWeight(s.Medium), s.MaxLines(1), s.Ellipsis("…"))
			ui.Text(entry.badge).Style(s.FontSize(10.5), s.Opacity(.7))
		})
	}).RowHeight(39).RowLabel(func(e drawerEntry) string { return e.title })
	list.Style(s.Margin(0, 12, 16, 12), s.Height(0), s.Grow(1))
	list.KeepScrollbars(true)
	list.ScrollTo(q.current, 0)
	ui.Shortcut(0, ui.KeyUp, func() { open(q.current - 1) })
	ui.Shortcut(0, ui.KeyDown, func() { open(q.current + 1) })
}
