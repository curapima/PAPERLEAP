package main

import (
	"context"
	"fmt"
	"image"
	"slices"
	"strings"
	"time"

	"github.com/egoist/mygo/ui"

	"paperleap/reader"
	"paperleap/reader/library"
	"paperleap/reader/online"
)

type onlineState struct {
	shelf   *online.Shelf
	store   *online.Store
	sources []*online.Source
	// Search results survive opening a chapter or a shelf item.
	source            *online.Source
	query, status     *ui.Signal[string]
	submitted         string
	results           *ui.Signal[[]online.Comic]
	selected          *ui.Signal[string]
	scroll            *ui.ScrollState
	more              *ui.Signal[bool]
	offset            int
	detail            *onlineDetail
	focusQuery        bool
	shelfOpening      bool
	retryMore         *ui.Signal[bool]
	version           *ui.Signal[int]
	input             *ui.TextInputElement
	pad               func(int, int, bool)
	busy, downloading *ui.Signal[bool]
	cancel, prefetch  context.CancelFunc
	retry             func()
}

type onlineDetail struct {
	src               *online.Source
	book              online.Comic
	fromHome          bool
	chapters          []online.Chapter
	current           *ui.Signal[int]
	group, filter     *ui.Signal[string]
	descending, added *ui.Signal[bool]
	expanded          *ui.Signal[bool]
	scroll            *ui.ScrollState
}

func (v *viewer) initOnline() {
	sources := online.Sources(v.root)
	v.online = onlineState{
		shelf: online.OpenShelf(v.root), store: online.NewStore(v.root), sources: sources, source: sources[0],
		query: ui.NewSignal(""), status: ui.NewSignal(""), selected: ui.NewSignal(""),
		results: ui.NewSignalFunc([]online.Comic(nil), nil), more: ui.NewSignal(false), scroll: ui.NewScrollState(),
		version: ui.NewSignal(0), busy: ui.NewSignal(false), downloading: ui.NewSignal(false),
		retryMore: ui.NewSignal(false),
	}
}

func (v *viewer) onlineShutdown() error {
	if v.online.shelf != nil {
		return v.online.shelf.Close()
	}
	return nil
}

func (o *onlineState) redraw() { o.version.Update(func(n int) int { return n + 1 }) }
func (o *onlineState) stop() {
	o.retry = nil
	if o.cancel != nil {
		o.cancel()
		o.cancel = nil
	}
	o.busy.Set(false)
	o.downloading.Set(false)
}
func (v *viewer) cancelOnlineReading() {
	v.cancelShelfOpen()
	v.online.retry = nil
	if v.online.prefetch != nil {
		v.online.prefetch()
		v.online.prefetch = nil
	}
	if v.online.busy != nil && v.online.busy.Peek() {
		v.online.stop()
		v.online.status.Set("")
	}
}

func (v *viewer) shelfMessage(message string) {
	v.local.shelfNotice = message
	v.local.update()
}

func (v *viewer) cancelShelfOpen() bool {
	if !v.online.shelfOpening {
		return false
	}
	v.online.stop()
	v.online.shelfOpening = false
	v.shelfMessage("已取消打开。")
	return true
}

// Only the main thread mutates the active view. A late completion from a
// previous source, search, or chapter is dropped even if it ignored cancel.
func (v *viewer) onlineTask(message string, job func(context.Context) (func(), error), retry ...func()) {
	o := &v.online
	o.stop()
	ctx, cancel := context.WithCancel(v.ctx)
	o.cancel = cancel
	o.busy.Set(true)
	o.status.Set(message)
	v.work.Go(func() {
		done, err := job(ctx)
		v.post(func() {
			if ctx.Err() != nil {
				return
			}
			o.stop()
			if err != nil {
				if o.shelfOpening {
					o.shelfOpening = false
					v.shelfMessage(err.Error())
					return
				}
				message := err.Error()
				if len(retry) > 0 {
					o.retry = retry[0]
					message += "　按 F5 重试"
				}
				o.status.Set(message)
				if v.isReading() {
					v.problem = message
					v.refresh()
				}
			} else if done != nil {
				done()
			}
		})
	})
}

func (v *viewer) onlineRetry() bool {
	o := &v.online
	if o.retry == nil || v.screen.Peek() == localScreen || v.opening {
		return false
	}
	retry := o.retry
	o.retry = nil
	v.problem = ""
	retry()
	v.refresh()
	return true
}

func (v *viewer) leaveOnline() {
	v.cancelOnlineReading()
	o := &v.online
	o.stop()
	o.detail = nil
	o.status.Set("")
}
func (v *viewer) enterOnline() {
	v.cancelShelfOpen()
	o := &v.online
	o.focusQuery = true
	v.showOnline()
	if o.detail != nil {
		o.stop()
		o.detail = nil
		o.redraw()
	} else if o.input != nil && o.input.Valid() {
		v.onlineFocus()
		o.focusQuery = false
	}
	if len(o.results.Peek()) == 0 && !o.busy.Peek() {
		v.searchOnline(false)
	} else if !o.busy.Peek() {
		o.status.Set("")
	}
}
func (v *viewer) onlineBack() bool {
	o := &v.online
	if o.detail == nil {
		return false
	}
	o.stop()
	if o.detail.fromHome {
		return false
	}
	o.detail = nil
	o.status.Set(fmt.Sprintf("已显示 %d 本 · 点击封面阅读，或查看章节", len(o.results.Peek())))
	o.redraw()
	return true
}
func (v *viewer) onlineFocus() {
	if field := v.online.input; field != nil && field.Valid() {
		field.Focus()
		text := v.online.query.Peek()
		if d := v.online.detail; d != nil {
			text = d.filter.Peek()
		}
		field.SetTextSelection(0, len([]rune(text)))
	}
}
func (v *viewer) onlinePad(dx, dy int, activate bool) {
	if move := v.online.pad; move != nil {
		move(dx, dy, activate)
	}
}

func (v *viewer) searchOnline(appendResults bool) {
	o := &v.online
	if appendResults && (o.busy.Peek() || !o.more.Peek()) {
		return
	}
	o.retryMore.Set(false)
	if !appendResults {
		v.beginCoverView()
		o.submitted = strings.TrimSpace(o.query.Peek())
		o.offset = 0
		o.more.Set(false)
		o.selected.Set("")
		o.scroll.ScrollTo(0, 0)
		o.results.Set(nil)
	}
	src, term, offset := o.source, o.submitted, o.offset
	if !src.ConfirmPlugin() {
		o.stop()
		o.status.Set("插件未启用，请选择可信的漫画源。")
		return
	}
	v.onlineTask("正在获取漫画列表…", func(ctx context.Context) (func(), error) {
		comics, more, err := src.Search(ctx, term, offset, 24)
		if err != nil {
			if appendResults {
				v.post(func() {
					if ctx.Err() == nil {
						o.retryMore.Set(true)
					}
				})
			}
			return nil, err
		}
		return func() {
			items := slices.Clone(o.results.Peek())
			ids := make(map[string]bool, len(items))
			for _, c := range items {
				ids[c.ID] = true
			}
			for _, c := range comics {
				if c.ID != "" && !ids[c.ID] {
					items = append(items, c)
					ids[c.ID] = true
				}
			}
			o.offset += len(comics)
			o.results.Set(items)
			o.more.Set(more && len(comics) > 0)
			msg := fmt.Sprintf("已显示 %d 本 · 选择漫画查看章节", len(items))
			if len(items) == 0 {
				msg = "没有找到漫画，试试其他名称或繁体字。"
			}
			if src.LoadError != nil {
				msg = "未能读取该源的登录配置，请检查源设置。"
			}
			o.status.Set(msg)
		}, nil
	}, func() { v.searchOnline(appendResults) })
}

func (v *viewer) onlineRecent() []recentBook {
	if v.online.shelf == nil {
		return nil
	}
	return v.onlineEntries(v.online.shelf.Recent())
}
func (v *viewer) onlineShelf() []recentBook {
	if v.online.shelf == nil {
		return nil
	}
	return v.onlineEntries(v.online.shelf.Books())
}
func (v *viewer) onlineEntries(entries []online.Entry) []recentBook {
	o := &v.online
	list := make([]recentBook, 0, len(entries))
	for _, entry := range entries {
		var src *online.Source
		for _, s := range o.sources {
			if s.ID == entry.SourceID {
				src = s
				break
			}
		}
		subtitle := "尚未开始阅读"
		var percent float64
		var at time.Time
		if p := entry.Progress; p != nil {
			at = p.ReadAt
			subtitle = fmt.Sprintf("%s · 第 %d / %d 页", p.ChapterTitle, p.PageIndex+1, p.PageCount)
			percent = (library.Progress{PageIndex: p.PageIndex, PageCount: p.PageCount}).Percent()
		}
		open := func(resume bool) {
			if src == nil {
				v.shelfMessage("漫画源“" + entry.SourceName + "”当前不可用，请恢复相应插件后重试。书架和进度已保留。")
				return
			}
			v.onlineBook(src, entry.Comic, true, resume)
		}
		var remove func()
		if entry.IsOnShelf {
			remove = func() { v.removeFromShelf(entry) }
		}
		list = append(list, recentBook{title: entry.Comic.Title, subtitle: subtitle, source: entry.SourceName, percent: percent, at: at,
			open: func() { open(true) }, menu: func() { open(false) }, remove: remove,
			cover: func(ctx context.Context) *image.RGBA {
				if src == nil || src.External {
					return o.shelf.SavedCover(ctx, entry.SourceID, entry.Comic.ID)
				}
				return o.store.Cover(ctx, o.shelf, src, entry.Comic)
			},
		})
	}
	return list
}

// Membership and its undo never depend on a source still being installed.
func (v *viewer) removeFromShelf(entry online.Entry) {
	window := ui.Current()
	change := func(on bool) bool {
		current := v.online.shelf.Find(entry.SourceID, entry.Comic.ID)
		src := &online.Source{ID: current.SourceID, Name: current.SourceName, Website: current.Website}
		if err := v.online.shelf.Set(src, current.Comic, on); err != nil {
			window.Toast(err.Error())
			return false
		}
		if d := v.online.detail; d != nil && d.src.ID == src.ID && d.book.ID == entry.Comic.ID {
			d.added.Set(on)
		}
		v.local.selection.Set(-1)
		v.local.update()
		return true
	}
	if change(false) {
		v.shelfRemoved(entry.Comic.Title, func() bool { return change(true) })
	}
}

func (v *viewer) onlineBook(src *online.Source, book online.Comic, fromHome, resume bool) {
	if v.online.shelfOpening || v.opening || !src.ConfirmPlugin() {
		return
	}
	o := &v.online
	o.stop()
	d := v.newOnlineDetail(src, book, fromHome)
	// Opening from a home card keeps the shelf visible until the first
	// page succeeds. Choosing chapters explicitly brings up the catalogue.
	if fromHome && resume {
		o.shelfOpening = true
		v.shelfMessage("正在打开《" + book.Title + "》…")
		v.onlineChapters(d, false, true)
		return
	}
	o.detail = d
	o.redraw()
	v.showOnline()
	v.onlineChapters(d, false, resume)
}

func (v *viewer) newOnlineDetail(src *online.Source, book online.Comic, fromHome bool) *onlineDetail {
	return &onlineDetail{
		src: src, book: book, fromHome: fromHome, current: ui.NewSignal(-1),
		group: ui.NewSignal(""), filter: ui.NewSignal(""), scroll: ui.NewScrollState(),
		descending: ui.NewSignal(v.db.Preferences().ChapterDescending),
		expanded:   ui.NewSignal(false),
		added:      ui.NewSignal(v.online.shelf.Find(src.ID, book.ID).IsOnShelf),
	}
}

func (v *viewer) onlineChapters(d *onlineDetail, refresh, resume bool) {
	o := &v.online
	message := "正在获取章节…"
	if resume && o.shelf.Find(d.src.ID, d.book.ID).Progress != nil {
		message = "正在续读《" + d.book.Title + "》…"
	}
	v.onlineTask(message, func(ctx context.Context) (func(), error) {
		chapters, err := o.store.Chapters(ctx, d.src, d.book.ID, refresh)
		if err != nil {
			return nil, err
		}
		return func() {
			progress := o.shelf.Find(d.src.ID, d.book.ID).Progress
			i, page, err := online.Resume(chapters, progress)
			// A suspended reader still uses the previous chapter sequence.
			// Refreshing this page must not renumber that live session.
			if d == v.readerDetail {
				next := v.newOnlineDetail(d.src, d.book, d.fromHome)
				next.expanded.Set(d.expanded.Peek())
				d = next
				o.detail = d
			}
			d.chapters = chapters
			if o.shelfOpening {
				if err != nil {
					o.shelfOpening = false
					v.shelfMessage(err.Error())
					return
				}
				v.openOnlineChapter(d, i, page)
				return
			}
			if len(chapters) == 0 {
				o.status.Set("这个漫画暂时没有章节。")
				d.current.Set(-1)
				o.redraw()
				return
			}
			if err != nil {
				o.status.Set(err.Error())
				i = 0
			} else {
				o.status.Set(fmt.Sprintf("共 %d 个章节 · 双击章节或按回车开始阅读", len(chapters)))
			}
			d.filter.Set("")
			d.group.Set(chapters[i].Group)
			d.current.Set(i)
			o.redraw()
			if err == nil && resume && progress != nil {
				v.openOnlineChapter(d, i, page)
			}
		}, nil
	}, func() { v.onlineChapters(d, refresh, resume) })
}

func (d *onlineDetail) adjacent(index int, back bool) int {
	step := 1
	if back {
		step = -1
	}
	for i := index + step; i >= 0 && i < len(d.chapters); i += step {
		if d.chapters[i].Group == d.chapters[index].Group {
			return i
		}
	}
	return -1
}
func (d *onlineDetail) visible() []int {
	group := d.group.Get()
	q := strings.ToLower(strings.TrimSpace(d.filter.Get()))
	var indices []int
	for i, c := range d.chapters {
		if c.Group == group && strings.Contains(strings.ToLower(c.Title), q) {
			indices = append(indices, i)
		}
	}
	if d.descending.Get() {
		slices.Reverse(indices)
	}
	return indices
}
func (d *onlineDetail) selection() (online.Chapter, bool) {
	i := d.current.Peek()
	if i < 0 || i >= len(d.chapters) {
		return online.Chapter{}, false
	}
	return d.chapters[i], true
}

func (v *viewer) setOnlineShelf(d *onlineDetail, add bool) bool {
	o := &v.online
	if err := o.shelf.Set(d.src, d.book, add); err != nil {
		o.status.Set(err.Error())
		return false
	}
	d.added.Set(add)
	if add {
		o.status.Set("已加入书架，回到书库首页即可找到。")
		v.work.Go(func() { o.store.Cover(v.ctx, o.shelf, d.src, d.book) })
	} else {
		o.status.Set("已移出在线书架，阅读进度已保留。")
	}
	return true
}

func (v *viewer) openOnlineChapter(d *onlineDetail, index, page int) {
	o := &v.online
	if index < 0 || index >= len(d.chapters) || o.busy.Peek() || v.opening {
		return
	}
	ch := d.chapters[index]
	v.onlineTask("正在打开《"+ch.Title+"》…", func(ctx context.Context) (func(), error) {
		pages, err := o.store.Pages(ctx, d.src, d.book.ID, ch.ID, false)
		if err != nil {
			return nil, err
		}
		doc, err := o.store.NewDocument(d.src, pages)
		if err != nil {
			return nil, err
		}
		// Keep access and format errors on the chapter page. The same document
		// retains the encoded image for the reader's full-resolution render.
		first := min(page, len(pages)-1)
		if first < 0 {
			first = len(pages) - 1
		}
		if _, err := doc.Render(ctx, reader.FullPage(first, 256)); err != nil {
			doc.Close()
			return nil, err
		}
		return func() {
			if o.shelfOpening {
				o.shelfOpening = false
				v.shelfMessage("")
			}
			o.status.Set("")
			d.current.Set(index)
			d.group.Set(ch.Group)
			previous := -1
			primed := -1
			progress := func(i, n int) {
				o.retry = nil
				firstRead := previous < 0 && o.shelf.Find(d.src.ID, d.book.ID).SourceID == ""
				if err := o.shelf.Record(d.src, d.book, online.Progress{
					ChapterID: ch.ID, ChapterTitle: ch.Title, Group: ch.Group, PageIndex: i, PageCount: n, ReadAt: time.Now().UTC(),
				}); err != nil {
					o.status.Set(err.Error())
				} else if firstRead {
					v.work.Go(func() { o.store.Cover(v.ctx, o.shelf, d.src, d.book) })
				}
				back := previous >= 0 && i < previous || previous < 0 && page == -1
				previous = i
				near := 3
				if d.src.Metered {
					near = 1
				}
				target := -1
				if back && i < near || !back && n-i <= near+1 {
					target = d.adjacent(index, back)
				}
				if target == primed {
					return
				}
				primed = target
				if o.prefetch != nil {
					o.prefetch()
					o.prefetch = nil
				}
				if target < 0 {
					return
				}
				prefetch, cancel := context.WithCancel(v.ctx)
				o.prefetch = cancel
				id := d.chapters[target].ID
				v.work.Go(func() { o.store.Prefetch(prefetch, d.src, d.book.ID, id, back) })
			}
			adjacent := func(back bool) {
				first := 0
				if back {
					first = -1
				}
				v.openOnlineChapter(d, d.adjacent(index, back), first)
			}
			catalog := func() {
				d.filter.Set("")
				d.current.Set(index)
				d.group.Set(ch.Group)
				d.added.Set(o.shelf.Find(d.src.ID, d.book.ID).IsOnShelf)
				o.detail = d
				o.status.Set(fmt.Sprintf("共 %d 个章节 · 双击章节或按回车开始阅读", len(d.chapters)))
				o.redraw()
			}
			v.readOnline(d.book.Title+"  ·  "+ch.Title, doc, page, progress, adjacent, catalog, d, index)
		}, nil
	}, func() { v.openOnlineChapter(d, index, page) })
}
