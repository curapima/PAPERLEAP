package main

import (
	"context"
	"fmt"
	"image"
	"math"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"time"

	"github.com/egoist/mygo"
	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"

	"paperleap/reader"
	"paperleap/reader/library"
)

type recentBook struct {
	title, subtitle    string
	source             string
	percent            float64
	at                 time.Time
	open, menu, remove func()
	cover              func(context.Context) *image.RGBA
}
type card struct {
	recentBook
	item        library.Item
	last, shelf bool
	reading     string
	hover       *ui.Signal[bool]
	focused     func() bool
}
type libraryState struct {
	folder      string
	folders     []library.Item
	trail       []string
	sequence    uint64
	loading     bool
	query, sort *ui.Signal[string]
	version     *ui.Signal[int]
	selection   *ui.Signal[int]
	shelfNotice string
	shelfUndo   func() bool
	scroll      *ui.ScrollState
	targets     []ui.Element
	scrollCard  func(int)
	cols        int
	shown       []card
	backdrop    *ui.Signal[*ui.Bitmap]
	hover       *time.Timer
	requested   *image.RGBA
	printSize   vinylSize
	cancelPrint context.CancelFunc
	pinned      bool
}

func newLibraryState() libraryState {
	return libraryState{query: ui.NewSignal(""), sort: ui.NewSignal("自然排序"), version: ui.NewSignal(0), selection: ui.NewSignal(-1), backdrop: ui.NewSignal[*ui.Bitmap](nil), scroll: ui.NewScrollState()}
}
func (l *libraryState) update() { l.version.Set(l.version.Peek() + 1) }
func (v *viewer) addRoot(path string) {
	v.work.Go(func() {
		err := v.db.AddRoot(path)
		v.post(func() {
			if err != nil {
				v.problem = err.Error()
				v.refresh()
				return
			}
			v.home()
			v.browse(path)
			if v.win != nil {
				ui.Current().Toast("已添加书库“" + filepath.Base(path) + "”")
			}
		})
	})
}

func (v *viewer) browse(path string) {
	v.cancelShelfOpen()
	l := &v.local
	l.sequence++
	seq := l.sequence
	if v.opening {
		v.opening = false
		v.bookID++
	}
	v.problem, v.retryPath = "", ""
	l.folder = path
	l.query.Set("")
	l.sort.Set("自然排序")
	l.scroll = ui.NewScrollState()
	l.folders = nil
	l.shown, l.targets, l.scrollCard = nil, nil, nil
	l.loading = path != ""
	l.selection.Set(-1)
	if path == "" {
		l.trail = nil
	} else if i := slices.Index(l.trail, path); i >= 0 {
		l.trail = l.trail[:i+1]
	} else {
		l.trail = append(l.trail, path)
	}
	l.update()
	v.refresh()
	if path == "" {
		return
	}
	v.work.Go(func() {
		items, err := library.List(path)
		v.post(func() {
			if seq != l.sequence {
				return
			}
			l.loading = false
			if err != nil && v.screen.Peek() == localScreen {
				v.problem = "读取目录失败 · " + err.Error()
				v.refresh()
			}
			l.folders = items
			l.update()
		})
	})
}

func (v *viewer) localBack() {
	l := &v.local
	if l.query.Peek() != "" {
		l.query.Set("")
		return
	}
	if len(l.trail) > 1 {
		v.browse(l.trail[len(l.trail)-2])
	} else if l.folder != "" {
		v.browse("")
	}
}
func (v *viewer) bookCard(item library.Item) card {
	c := card{item: item}
	c.title, c.subtitle = item.Name, item.Label
	if item.Folder {
		c.open = func() { v.browse(item.Path) }
	} else {
		c.open = func() { v.open(item.Path) }
		if p, ok := v.db.Find(item.Path); ok {
			c.at = p.UpdatedAt
			c.percent = p.Percent()
			c.reading = fmt.Sprintf("已读 %d / %d 页", p.PageIndex+1, p.PageCount)
		}
		switch item.Label {
		case "PDF", "7Z":
			c.subtitle += " 漫画"
		case "ZIP", "CBZ":
			c.subtitle = "ZIP/CBZ 漫画"
		}
	}
	c.cover = func(ctx context.Context) *image.RGBA {
		img, _ := v.db.Cover(ctx, item, filepath.Join(v.dir, "pdfium.dll"))
		return img
	}
	return c
}
func (v *viewer) history(local []library.Progress) []card {
	var cards []card
	for _, b := range v.onlineRecent() {
		cards = append(cards, card{recentBook: b})
	}
	for _, p := range local {
		c := v.bookCard(library.Item{Path: p.Path, Name: strings.TrimSuffix(filepath.Base(p.Path), filepath.Ext(p.Path))})
		c.subtitle = fmt.Sprintf("第 %d / %d 页", p.PageIndex+1, p.PageCount)
		c.source = "本地漫画"
		cards = append(cards, c)
	}
	slices.SortStableFunc(cards, func(a, b card) int { return b.at.Compare(a.at) })
	return cards[:min(len(cards), 12)]
}

// Checking a disconnected share may take seconds. Keep it off the UI
// thread and stop as soon as the first twelve existing books are known.
func existingRecent(ctx context.Context, all []library.Progress) []library.Progress {
	available := make([]library.Progress, 0, min(len(all), 12))
	for _, p := range all {
		if ctx.Err() != nil || len(available) == 12 {
			break
		}
		if _, err := os.Stat(p.Path); err == nil {
			available = append(available, p)
		}
	}
	return available
}
func filtered(cards []card, q, order string) []card {
	q = strings.ToLower(strings.TrimSpace(q))
	matches := make([]card, 0, len(cards))
	for _, c := range cards {
		if order == "仅看未读" && (c.item.Folder || !c.at.IsZero()) {
			continue
		}
		if strings.Contains(strings.ToLower(c.title), q) || strings.Contains(strings.ToLower(c.subtitle), q) {
			matches = append(matches, c)
		}
	}
	if order == "名称倒序" || order == "最近阅读优先" {
		slices.SortStableFunc(matches, func(a, b card) int {
			if order == "最近阅读优先" && !a.at.Equal(b.at) {
				return b.at.Compare(a.at)
			}
			if a.item.Folder != b.item.Folder {
				if a.item.Folder {
					return -1
				}
				return 1
			}
			if order == "名称倒序" {
				return reader.NaturalCompare(b.title, a.title)
			}
			return reader.NaturalCompare(a.title, b.title)
		})
	}
	return matches
}
func (v *viewer) libraryView() {
	l := &v.local
	ui.OnCleanup(func() { l.targets = nil; l.shown = nil; l.scrollCard = nil })
	ui.Shortcut(0, ui.KeyBackspace, v.localBack)
	for _, k := range []ui.Key{ui.KeyLeft, ui.KeyRight, ui.KeyUp, ui.KeyDown, ui.KeyEnter} {
		ui.Shortcut(0, k, func() { v.libraryKey(k) })
	}
	ui.Column().Style(s.Width(s.Fill), s.Height(0), s.Grow(1), s.Align(s.Center)).Children(func() {
		ui.DynamicOn(l.version.Get, func(int) {
			v.beginCoverView()
			if l.folder == "" {
				v.libraryHome()
			} else {
				v.folderView()
			}
		})
	})
}

var librarySubtext = s.Hex("#393939")

func countLabel(cards []card) string {
	n := 0
	for _, c := range cards {
		if c.item.Folder {
			n++
		}
	}
	var parts []string
	if n > 0 {
		parts = append(parts, fmt.Sprintf("%d 个文件夹", n))
	}
	if len(cards) > n {
		parts = append(parts, fmt.Sprintf("%d 本书", len(cards)-n))
	}
	return strings.Join(parts, " · ")
}

func (v *viewer) libraryHeader(all []card, resume *card, matches *ui.Memo[[]card]) {
	l := &v.local
	home := l.folder == ""
	title := "书库"
	if !home {
		title = filepath.Base(l.folder)
	}
	ui.Column().Style(s.Width(s.Fill), s.MaxWidth(1360), s.Padding(26, 40, 0), s.NoShrink(true)).Children(func() {
		ui.Row().Style(s.Width(s.Fill), s.Align(s.Center)).Children(func() {
			if !home {
				v.button("返回", "返回上一级（Esc / Backspace / 鼠标侧键）", 36, nil, v.localBack).Style(s.Height(36), s.MarginRight(14)).Children(func() { glyph("ArrowLeft", 15, librarySubtext) })
			}
			ui.Column().Style(s.Width(0), s.Grow(1), s.Gap(6)).Children(func() {
				ui.Row().Style(s.Width(s.Fill), s.Height(36), s.Align(s.Center), s.Gap(12)).Children(func() {
					ui.Text(title).Style(s.FontSize(28), s.FontWeight(s.Semibold), s.MaxLines(1), s.Ellipsis("…"), s.MinWidth(0))
					if len(all) > 0 {
						summary := countLabel(all)
						ui.Box().Style(s.MarginTop(4), s.Background(chrome), s.BorderWidth(1), s.BorderColor(s.Hex("#e5e5e5")), s.Radius(7), s.Padding(4, 9), s.NoShrink(true)).Children(func() {
							ui.Text(func() string {
								if matches != nil {
									if n := len(matches.Get()); n != len(all) {
										return fmt.Sprintf("已筛选 %d / %d", n, len(all))
									}
								}
								return summary
							}).Style(s.FontSize(10.5), s.TextColor(dim), s.FontWeight(s.Medium))
						})
					}
				})
				if home {
					ui.Text("支持 PDF、图片文件夹与 ZIP/CBZ/7Z 漫画包").Style(s.FontSize(12), s.Height(16), s.TextColor(librarySubtext), s.MarginLeft(1))
				} else {
					ui.Row().Style(s.Width(s.Fill), s.Wrap(true), s.Align(s.Center)).Children(func() {
						link := func(text string, fn func()) {
							ui.Text(text).Style(s.FontSize(12), s.TextColor(librarySubtext), s.MaxWidth(250), s.MaxLines(1), s.Ellipsis("…"), s.Padding(2, 5), s.Cursor(s.CursorPointer), s.Hover(s.Background(selected)), s.Radius(4)).OnClick(fn)
						}
						link("书库首页", v.home)
						for i, path := range l.trail {
							ui.Text("›").Style(s.MarginX(4), s.TextColor(s.Hex("#bdbdbd")), s.FontSize(12))
							if i == len(l.trail)-1 {
								ui.Text(filepath.Base(path)).Style(s.Padding(2, 5), s.FontWeight(s.Semibold), s.MaxLines(1), s.MaxWidth(260), s.Ellipsis("…"), s.FontSize(12)).Tooltip(path)
							} else {
								link(filepath.Base(path), func() { v.browse(path) })
							}
						}
					})
				}
			})
			if !home {
				for _, root := range v.db.Roots() {
					if strings.EqualFold(root.Path, l.folder) {
						v.textButton("移除此书库", "从书库列表移除", 91, nil, func() { v.removeLibrary(root.Path) })
						space(8)
						break
					}
				}
			}
			v.libraryAddButton(false)
		})
		if !home && len(all) > 0 {
			v.folderTools(resume)
		}
		ui.Box().Style(s.Width(s.Fill), s.MarginTop(18), s.Height(1), s.Background(s.Hex("#00000019")))
	})
}

func (v *viewer) removeLibrary(path string) {
	window := ui.Current()
	v.choosing = true
	go func() {
		answer, err := mygo.Dialog.Message(mygo.MessageOptions{Parent: v.win, Type: mygo.MessageQuestion, Title: "移除书库", Message: "从书库列表移除“" + filepath.Base(path) + "”？", Detail: "不会删除磁盘上的任何文件。", Buttons: []string{"是", "否"}, DefaultButton: 1, CancelButton: 1})
		v.post(func() {
			v.choosing = false
			if err == nil && answer.Button == 0 {
				v.db.RemoveRoot(path)
				v.home()
				window.Toast("已移除书库“" + filepath.Base(path) + "”")
			}
		})
	}()
}

func (v *viewer) libraryAddButton(large bool) {
	w, h := 98, 32
	if large {
		w, h = 104, 36
	}
	v.libraryAction("添加书库", w, h, 12.5, func() { v.pick(true, true) })
}

func (v *viewer) libraryAction(label string, w, h int, font float32, fn func()) {
	v.button(label, label, w, nil, fn).Style(s.Height(h), s.Background(mint), s.TextColor(paper), s.Radius(8), s.Hover(s.Background(s.Hex("#000000"))), s.Gap(7)).Children(func() {
		if label == "添加书库" {
			glyph("Plus", 10, paper)
		}
		ui.Text(label).Style(s.FontSize(font), s.FontWeight(s.Semibold), s.TextColor(paper))
	})
}

func (v *viewer) folderTools(resume *card) {
	l := &v.local
	clearFilter := func() { l.query.Set(""); l.sort.Set("自然排序") }
	ui.Row().Style(s.Width(s.Fill), s.MarginTop(16), s.Height(36), s.Align(s.Center)).Children(func() {
		box := ui.Box().Style(s.Width(0), s.Grow(1), s.MaxWidth(360), s.Height(34))
		box.Children(func() {
			field := ui.TextInput(l.query).Placeholder("筛选当前目录… (Ctrl + F)")
			field.Label("筛选当前目录").Style(s.Width(s.Fill), s.Height(34), s.Padding(0, 30, 0, 32), s.FontSize(12), s.Background(chrome),
				s.BorderWidth(1), s.BorderColor(s.Hex("#dddddd")), s.Radius(9), s.Focused(s.BorderColor(mint)), s.PlaceholderColor(s.Hex("#a8a8a8")))
			field.OnTextKey(func(k ui.TextKey) bool {
				if k.Key != ui.KeyEscape {
					return false
				}
				if l.query.Peek() != "" {
					l.query.Set("")
				} else {
					box.Focus(ui.FocusOptions{NoRing: true})
				}
				return true
			})
			ui.Shortcut(ui.Ctrl, ui.KeyF, func() { field.Focus(); field.SetTextSelection(0, math.MaxInt) })
			ui.Box().Style(s.Position(s.Absolute), s.Top(10), s.Left(11)).OnClick(func() { field.Focus() }).Children(func() { glyph("Search", 13, s.Hex("#a8a8a8")) })
			ui.Show(func() bool { return l.query.Get() != "" }, func() {
				v.button("清除筛选", "清除筛选", 24, nil, clearFilter).Style(s.Position(s.Absolute), s.Top(5), s.Right(5), s.Height(24)).Children(func() { glyph("WinClose", 9, dim) })
			})
		})
		ui.Select(l.sort, []string{"自然排序", "最近阅读优先", "名称倒序", "仅看未读"}).Style(s.MarginLeft(10), s.MinWidth(132), s.Width(132), s.Height(34), s.Background(chrome), s.Radius(9), s.FontSize(12), s.BorderWidth(1), s.BorderColor(s.Hex("#dddddd")))
		ui.Box().Style(s.Width(0), s.Grow(1), s.MinWidth(10))
		if resume != nil {
			ui.Row().Style(s.Height(36), s.Gap(8), s.Align(s.Center), s.Padding(5, 6, 5, 12), s.Radius(10), s.Background(s.Hex("#ffffffde")), s.BorderWidth(1), s.BorderColor(s.Hex("#00000030"))).Children(func() {
				ui.Box().Style(s.Width(7), s.Height(7), s.Radius(4), s.Background(mint))
				ui.Text("上次读到：《"+resume.title+"》 · "+resume.reading).Style(s.MaxWidth(260), s.FontSize(11.5), s.MaxLines(1), s.Ellipsis("…"))
				v.libraryAction("继续阅读 →", 80, 24, 11, resume.open)
			})
		}
	})
}

func (v *viewer) shelfRemoved(title string, undo func() bool) {
	l := &v.local
	l.shelfNotice, l.shelfUndo = "已移出《"+title+"》，阅读进度仍保留。", undo
	l.update()
}

func (v *viewer) libraryHome() {
	var shelf, roots []card
	for _, book := range v.onlineShelf() {
		shelf = append(shelf, card{recentBook: book, shelf: true})
	}
	for _, root := range v.db.Roots() {
		roots = append(roots, v.bookCard(root))
	}
	v.libraryHeader(roots, nil, nil)
	all := v.db.Recent()
	recent := ui.NewSignalFunc(all[:min(len(all), 12)], slices.Equal[[]library.Progress])
	ui.Dynamic(func() { v.homeGroups(v.history(recent.Get()), shelf, roots) })
	if len(all) == 0 {
		return
	}
	ctx, cancel := context.WithCancel(v.ctx)
	ui.OnCleanup(cancel)
	v.work.Go(func() {
		checked := existingRecent(ctx, all)
		v.post(func() {
			if ctx.Err() == nil && !slices.Equal(checked, recent.Peek()) {
				v.beginCoverView()
				v.local.selection.Set(-1)
				recent.Set(checked)
			}
		})
	})
}

func (v *viewer) homeGroups(recent, shelf, roots []card) {
	l := &v.local
	l.shown = append(append(recent, shelf...), roots...)
	l.targets = make([]ui.Element, len(l.shown))
	l.scrollCard = func(i int) {
		if i >= 0 && i < len(l.targets) && l.targets[i].Valid() {
			l.targets[i].ScrollIntoView(ui.ScrollIntoViewOptions{})
		}
	}
	view := ui.ScrollView()
	browseScroll(view, l.scroll, false)
	view.Style(s.Width(s.Fill), s.Height(0), s.Grow(1), s.Align(s.Center)).Children(func() {
		ui.Column().Style(s.Width(s.Fill), s.MaxWidth(1360), s.Padding(26, 40, 32), s.PaddingRight(func() float32 {
			if l.scroll.MaxY() > 0 {
				return 57
			}
			return 40
		}), s.NoShrink(true)).Children(func() {
			group := func(cards []card, offset int) {
				ui.Row().Style(s.Width(s.Fill), s.Align(s.Start), s.Wrap(true)).Children(func() {
					for i, c := range cards {
						h := 356
						if c.shelf {
							h = 388
						}
						ui.Box().Style(s.Width(220), s.Height(h), s.NoShrink(true)).Children(func() {
							v.libraryCard(c, i+offset, offset+i == 0)
						})
					}
				})
			}
			header := func(label string) { ui.Text(label).Style(s.Height(24), s.FontWeight(s.Semibold), s.FontSize(18)) }
			if len(recent) > 0 {
				header("继续阅读")
				ui.Box().Style(s.Height(18))
				group(recent, 0)
				ui.Box().Style(s.Height(28))
			}
			ui.Row().Style(s.Width(s.Fill), s.Height(30), s.MarginBottom(16), s.Align(s.Center)).Children(func() {
				header("在线书架")
				ui.Text(fmt.Sprintf("%d 本", len(shelf))).Style(s.MarginLeft(12), s.MarginTop(5), s.TextColor(librarySubtext), s.FontSize(12))
				fill()
				v.textButton("找漫画 →", "进入在线书库", 78, nil, v.enterOnline)
			})
			notice := l.shelfNotice
			if v.online.shelf != nil && notice == "" {
				notice = v.online.shelf.Warning()
			}
			if notice != "" {
				ui.Row().Style(s.Width(s.Fill), s.Padding(10, 14), s.MarginBottom(14), s.Background(chrome), s.BorderColor(line), s.BorderWidth(1), s.Radius(10), s.Align(s.Center)).Children(func() {
					ui.Text(notice).Style(s.TextColor(dim), s.FontSize(12), s.Grow(1), s.MinWidth(0))
					if undo := l.shelfUndo; undo != nil {
						v.outline("撤销移出", func() {
							if undo() {
								l.shelfNotice, l.shelfUndo = "已恢复到书架。", nil
								l.update()
							}
						}).Style(s.Height(28), s.FontSize(11.5))
					}
				})
			}
			if len(shelf) == 0 {
				ui.Row().Style(s.Width(s.Fill), s.Height(92), s.Align(s.Center), s.Padding(24), s.Radius(10), s.Background(s.Hex("#ffffff65")), s.BorderWidth(1), s.BorderColor(s.Hex("#00000017"))).Children(func() {
					ui.Column().Style(s.Gap(8)).Children(func() {
						ui.Text("发现下一本想读的漫画").Style(s.FontSize(15), s.FontWeight(s.Semibold))
						ui.Text("进入在线书库浏览封面，直接开始阅读；喜欢的漫画可以收藏。").Style(s.FontSize(12), s.TextColor(librarySubtext))
					})
					fill()
					v.libraryAction("浏览在线漫画", 106, 32, 12, v.enterOnline)
				})
			} else {
				group(shelf, len(recent))
			}
			ui.Box().Style(s.Height(30))
			header("本地书库")
			ui.Box().Style(s.Height(20))
			if len(roots) == 0 {
				v.emptyRoot(true)
			} else {
				group(roots, len(recent)+len(shelf))
			}
		})
	})
}

func (v *viewer) emptyRoot(home bool) {
	title, detail := "这个文件夹是空的", "这里没有子文件夹或受支持的漫画。"
	if home {
		title, detail = "还没有书库", "添加一个本地书库后，就可以像文件管理器一样逐层进入。"
	}
	ui.Column().Style(s.Width(s.Fill), s.Align(s.Center), s.MarginTop(90)).Children(func() {
		ui.Box().Style(s.Width(64), s.Height(64), s.Align(s.Center), s.Justify(s.Center), s.Radius(18), s.Background(s.Hex("#f3f3f3"))).Children(func() { glyph("Book", 26, s.Hex("#8a8a8a")) })
		ui.Text(title).Style(s.FontWeight(s.Semibold), s.FontSize(18), s.MarginTop(18))
		ui.Text(detail).Style(s.FontSize(12), s.TextColor(dim), s.MarginTop(8), s.MarginBottom(22))
		v.libraryAddButton(true)
	})
}

func (v *viewer) folderView() {
	l := &v.local
	items := make([]card, len(l.folders))
	var resume *card
	for i, item := range l.folders {
		items[i] = v.bookCard(item)
		if !item.Folder && !items[i].at.IsZero() && (resume == nil || items[i].at.After(resume.at)) {
			resume = &items[i]
		}
	}
	if resume != nil {
		resume.last = true
	}
	matches := ui.NewMemoFunc(func() []card { return filtered(items, l.query.Get(), l.sort.Get()) }, nil)
	v.libraryHeader(items, resume, matches)
	if l.loading {
		ui.Text("正在读取书库…").Style(s.MarginTop(100), s.TextColor(dim))
		return
	}
	if len(items) == 0 {
		v.emptyRoot(false)
		return
	}
	size := ui.Current().Size()
	ui.Watch(func() [2]string { return [2]string{l.query.Get(), l.sort.Get()} }, func(a, b [2]string) {
		if b != [2]string{} && a != b {
			l.selection.Set(-1)
			l.scroll.ScrollTo(0, 0)
		}
	})
	reveal := resume != nil && l.query.Peek() == "" && l.sort.Peek() == "自然排序"
	ui.Dynamic(func() {
		cards := matches.Get()
		l.shown = cards
		l.targets = nil
		l.scrollCard = nil
		if len(cards) == 0 {
			ui.Column().Style(s.Width(s.Fill), s.Grow(1), s.Align(s.Center), s.Justify(s.Center)).Children(func() {
				ui.Text("没有匹配的漫画或文件夹").Style(s.FontSize(16), s.FontWeight(s.Semibold))
				ui.Text("试试更换关键词或切换筛选条件").Style(s.MarginTop(8), s.MarginBottom(18), s.FontSize(12), s.TextColor(dim))
				v.outline("重置筛选", func() { l.query.Set(""); l.sort.Set("自然排序") })
			})
			return
		}
		ui.DynamicOn(func() int { return max(1, int(min(1280, size.Get().Width-97)/220)) }, func(cols int) {
			l.cols = cols
			rows := make([]int, (len(cards)+cols-1)/cols)
			for i := range rows {
				rows[i] = i
			}
			list := ui.List(rows, func(i int) int { return i }, func(i int, row ui.ListRow) {
				ui.Row().Style(s.Width(s.Fill), s.Height(362), s.Gap(24), s.Align(s.Start)).Children(func() {
					for j := i * cols; j < min(len(cards), (i+1)*cols); j++ {
						v.libraryCard(cards[j], j, cards[j].last || (resume == nil && j == 0))
					}
				})
			}).RowHeight(362).Style(s.Width(s.Fill), s.MaxWidth(1360), s.Height(0), s.Grow(1), s.Padding(26, 40, 32), s.BorderWidth(0), s.Background(s.Hex("#00000000")))
			browseScroll(list.Element, l.scroll, false)
			l.scrollCard = func(i int) { list.ScrollTo(i/cols, 0) }
			if reveal {
				reveal = false
				if i := slices.IndexFunc(cards, func(c card) bool { return c.last }); i >= 0 {
					l.scrollCard(i)
				}
			}
		})
	})
}

func (v *viewer) libraryCard(c card, i int, initial bool) {
	l := &v.local
	c.hover = ui.NewSignal(false)
	c.focused = func() bool { return l.selection.Get() == i }
	open := func() { l.selection.Set(-1); c.open() }
	tip := c.item.Path
	if c.source != "" {
		tip = c.subtitle
	}
	el := ui.Column().Style(s.Width(196), s.NoShrink(true), s.Cursor(s.CursorPointer), s.Radius(6), s.Pressed(s.Opacity(.72)),
		ui.Animate(&ui.Transition{Pose: true, Animation: ui.Animation{Duration: 180 * time.Millisecond}}),
		s.Hover(s.Translate(0, -4)), s.Dynamic(func() s.Attr {
			if c.focused() {
				return s.Of(s.Shadow(s.BoxShadow{Spread: 2, Color: s.Hex("#242424")}), s.Background(s.Hex("#ffffffbf")))
			}
			return s.Shadow(s.BoxShadow{})
		})).Label(c.title).Role(ui.RoleButton).Focusable().Tooltip(tip).OnClick(open).OnHover(c.hover.Set).
		OnFocus(func(on bool) {
			if on {
				l.selection.Set(i)
			}
		}).ContextMenu(func(m *ui.Menu) { v.cardMenu(m, c) })
	if i < len(l.targets) {
		l.targets[i] = el
	}
	el.Children(func() {
		v.coverBox(c, 196, 272, initial)
		ui.Text(c.title).Style(s.Margin(12, 1, 0), s.Height(17), s.Width(194), s.FontSize(13), s.FontWeight(s.Semibold), s.TextColor(mint), s.MaxLines(1), s.Ellipsis("…"))
		ui.Text(c.subtitle).Style(s.Margin(4, 1, 0), s.Height(16), s.Width(194), s.FontSize(11.5), s.TextColor(librarySubtext), s.MaxLines(1), s.Ellipsis("…"))
		if c.shelf {
			if c.remove != nil {
				ui.Show(c.hover.Get, func() {
					v.button("移出书架", "移出书架，保留阅读进度", 26, nil, c.remove).Style(s.Position(s.Absolute), s.Top(8), s.Right(8), s.Height(26), s.Background(s.Hex("#ffffffe6"))).Children(func() { glyph("WinClose", 9, dim) })
				})
			}
			ui.Row().Style(s.Width(196), s.MarginTop(10), s.Gap(6)).Children(func() {
				label := "开始阅读"
				if !c.at.IsZero() {
					label = "继续阅读"
				}
				v.libraryAction(label, 134, 28, 11, open)
				v.outline("选章节", c.menu).Style(s.Width(56), s.Height(28), s.Padding(0), s.FontSize(11))
			})
		}
	})
}

func (v *viewer) cardMenu(m *ui.Menu, c card) {
	path := c.item.Path
	if c.item.Folder {
		m.Item("打开文件夹").OnClick(c.open)
		m.Item("在文件资源管理器中打开").OnClick(func() { _ = mygo.Shell.OpenPath(path) })
		if c.item.Root {
			m.Separator()
			m.Item("从书库列表移除").OnClick(func() { v.removeLibrary(path) })
		}
		return
	}
	label := "继续阅读"
	if c.at.IsZero() {
		label = "打开阅读"
		if c.shelf {
			label = "开始阅读"
		}
	}
	m.Item(label).OnClick(c.open)
	if c.menu != nil {
		m.Item("选择章节").OnClick(c.menu)
	}
	if c.shelf && c.remove != nil {
		m.Separator()
		m.Item("移出在线书架").OnClick(c.remove)
	}
	if path == "" {
		return
	}
	if !c.at.IsZero() {
		m.Item("从第 1 页重新阅读").OnClick(func() { v.openLocal(path, 0, "") })
		remove := func() {
			v.db.Forget(path)
			v.local.selection.Set(-1)
			v.local.update()
			if c.source != "" {
				ui.Current().Toast("已从继续阅读移除《" + c.title + "》")
			} else {
				ui.Current().Toast("已清除《" + c.title + "》的阅读进度")
			}
		}
		if c.source != "" {
			m.Item("在文件资源管理器中显示").OnClick(func() { mygo.Shell.ShowItemInFolder(path) })
			m.Separator()
			m.Item("从继续阅读中移除").OnClick(remove)
			return
		}
		m.Item("清除阅读进度").OnClick(remove)
	}
	m.Separator()
	m.Item("在文件资源管理器中显示").OnClick(func() { mygo.Shell.ShowItemInFolder(path) })
}

func (v *viewer) libraryKey(k ui.Key) {
	l := &v.local
	if len(l.shown) == 0 || l.scrollCard == nil {
		return
	}
	i := l.selection.Peek()
	if k == ui.KeyEnter {
		if i >= 0 && i < len(l.shown) {
			l.shown[i].open()
		}
		return
	}
	if i < 0 || i >= len(l.shown) {
		i = 0
	} else {
		step := 1
		if k == ui.KeyLeft || k == ui.KeyUp {
			step = -1
		}
		if k == ui.KeyLeft || k == ui.KeyRight {
			i += step
		} else if l.folder != "" {
			i += step * l.cols
		} else if i < len(l.targets) {
			origin := l.targets[i].Bounds()
			best := float32(1e8)
			for j, target := range l.targets {
				r := target.Bounds()
				dy := (r.Y - origin.Y) * float32(step)
				if dy < 20 {
					continue
				}
				score := dy*100 + float32(math.Abs(float64(r.X-origin.X)))
				if score < best {
					best = score
					i = j
				}
			}
		}
	}
	i = min(len(l.shown)-1, max(0, i))
	l.selection.Set(i)
	l.scrollCard(i)
}

func emptyLibrary(message string) {
	ui.Column().Style(s.Grow(1), s.Width(s.Fill), s.Align(s.Center), s.Justify(s.Center), s.Gap(12)).Children(func() {
		glyph("Book", 26, dim)
		ui.Text(message).Style(s.TextColor(dim))
	})
}

func (v *viewer) nextBook(back bool) {
	if !v.canSwitch(back) {
		return
	}
	if back {
		v.openLocal(v.queue[v.queueIndex-1], -1, "")
	} else {
		v.openLocal(v.queue[v.queueIndex+1], 0, "")
	}
}
