// PAPERLEAP for Windows uses MyGo Native UI and a single Go reader session.
package main

import (
	"context"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"time"

	"github.com/egoist/mygo"
	"github.com/egoist/mygo/ui"
	"golang.org/x/sys/windows"

	"paperleap/reader"
	"paperleap/reader/gamepad"
	"paperleap/reader/internal/update"
	"paperleap/reader/library"
	bridge "paperleap/reader/mygo"
)

const windowTitle = "PAPERLEAP"

type screen int

const (
	localScreen screen = iota
	onlineScreen
	readingScreen
)

func main() {
	if err := run(); err != nil {
		// MyGo dialogs require a running event loop, including on startup failure.
		msg, _ := windows.UTF16PtrFromString(strings.ReplaceAll(err.Error(), "\x00", ""))
		title, _ := windows.UTF16PtrFromString(windowTitle)
		_, _ = windows.MessageBox(0, msg, title, windows.MB_ICONERROR)
	}
}

func run() error {
	root := library.DataDir()
	exe, err := os.Executable()
	if err != nil {
		return err
	}
	cleanup := update.CleanupOnReady(exe)
	mygo.App.SetName(windowTitle)
	// The two stores persist whole snapshots. Forward subsequent launches to
	// their owner so that closing an older window cannot revert progress.
	if os.Getenv("PAPERLEAP_DATA_DIR") == "" && !mygo.App.RequestSingleInstanceLock() {
		return nil
	}
	dir, err := nativeDirectory(root)
	if err != nil {
		return err
	}
	db, warning := library.Open(root)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	v := newViewer(ctx, db, dir)
	v.updates.exe = exe
	if warning != nil {
		v.problem = warning.Error()
	}
	if v.ai, err = loadAI(dir); err != nil {
		return err
	}
	mygo.App.WhenReady(func() {
		mygo.Theme.SetSource(mygo.ThemeLight)
		v.initOnline()
		// Initial covers may finish while MyGo is still mounting the window.
		ready := make(chan struct{})
		v.dispatch = func(fn func()) {
			select {
			case <-ready:
				v.win.Update(fn)
			case <-ctx.Done():
			}
		}
		v.win = mygo.NewWindow(v.windowOptions())
		close(ready)
		v.win.OnClose(func(*mygo.CloseEvent) { v.saveBounds() })
		v.win.OnClosed(cancel)
		mygo.App.OnSecondInstance(func(args []string, wd string) {
			if v.win.IsMinimized() {
				v.win.Restore()
			}
			v.win.Focus()
			if len(args) > 0 {
				path := args[0]
				if !filepath.IsAbs(path) {
					path = filepath.Join(wd, path)
				}
				v.open(path)
			}
		})
		v.win.OnMaximize(v.refresh)
		v.win.OnUnmaximize(v.refresh)
		v.win.OnEnterFullScreen(func() { v.setFull(true) })
		v.win.OnLeaveFullScreen(func() { v.setFull(false) })
		v.win.OnFileDrop(func(e *mygo.FileDropEvent) { v.drop(e.Paths) })
		v.startGamepad()
		cleanup()
		if appVersion != "" && !db.Preferences().DisableUpdateCheck {
			v.checkUpdate()
		}
		if len(os.Args) > 1 {
			v.open(os.Args[1])
		}
	})
	err = mygo.App.Run()
	cancel()
	err = errors.Join(err, v.shutdown(), db.Flush())
	return v.updates.finish(err)
}

func newViewer(ctx context.Context, db *library.Store, dir string) *viewer {
	p := db.Preferences()
	return &viewer{ctx: ctx, db: db, root: library.DataDir(), dir: dir,
		theme: p.Theme, margin: p.Margin, layout: reader.Layout{Zoom: 1, Order: p.Order, Fit: p.Fit, Filters: p.Filters},
		screen: ui.NewSignal(localScreen), revision: ui.NewSignal(0), readingRevision: ui.NewSignal(0), full: ui.NewSignal(false),
		toolbar: ui.NewSignal(false), dialog: ui.NewSignal(""), covers: make(chan struct{}, 3),
		local: newLibraryState(), updates: newUpdateState(),
	}
}

func (v *viewer) windowOptions() mygo.WindowOptions {
	prefs := v.db.Preferences()
	opts := mygo.WindowOptions{Title: windowTitle, Frameless: true, Width: 1360, Height: 880, MinWidth: 960, MinHeight: 600,
		Maximized: prefs.IsMaximized, BackgroundColor: "#ffffff", Content: ui.View(v.view)}
	if prefs.WindowWidth > 0 && prefs.WindowHeight > 0 {
		opts.Width, opts.Height = int(prefs.WindowWidth), int(prefs.WindowHeight)
	}
	if prefs.WindowLeft != nil && prefs.WindowTop != nil {
		x, y := int(*prefs.WindowLeft), int(*prefs.WindowTop)
		for _, d := range mygo.Screen.Displays() {
			b := d.WorkArea
			if x+opts.Width > b.X+100 && x < b.X+b.Width-100 && y >= b.Y-8 && y < b.Y+b.Height-48 {
				opts.Position = &mygo.Point{X: x, Y: y}
				break
			}
		}
	}
	return opts
}

func (v *viewer) saveBounds() {
	if v.layout.Fullscreen || v.win.IsMinimized() {
		return
	}
	p := v.db.Preferences()
	p.IsMaximized = v.win.IsMaximized()
	if !p.IsMaximized {
		b := v.win.Bounds()
		x, y := float64(b.X), float64(b.Y)
		p.WindowLeft, p.WindowTop = &x, &y
		p.WindowWidth, p.WindowHeight = float64(b.Width), float64(b.Height)
	}
	v.db.SetPreferences(p)
}

func (v *viewer) saveSettings() {
	p := v.db.Preferences()
	p.Order, p.Fit, p.Filters = v.layout.Order, v.layout.Fit, v.layout.Filters
	p.Theme, p.Margin = v.theme, v.margin
	v.db.SetPreferences(p)
	v.refresh()
}

func loadAI(dir string) (*reader.AI, error) {
	hd, _ := os.ReadFile(filepath.Join(dir, "comic-hd.onnx"))
	denoise, _ := os.ReadFile(filepath.Join(dir, "spanv2-denoise.onnx"))
	return reader.NewAI(filepath.Join(dir, "onnxruntime.dll"), hd, denoise)
}

type viewer struct {
	root          string
	db            *library.Store
	screen        *ui.Signal[screen]
	returnTo      screen
	dialog        *ui.Signal[string]
	toolbar       *ui.Signal[bool]
	local         libraryState
	online        onlineState
	updates       updateState
	covers        chan struct{}
	title, path   string
	theme         int
	margin        float64
	progress      func(int, int)
	adjacent      func(bool)
	catalog       func()
	queue         []string
	queueIndex    int
	readerDetail  *onlineDetail
	readerChapter int
	settingsPad   func(gamepad.Command)
	padConnected  bool
	pad           gamepad.Poller
	lastWheel     time.Time
	lastTurn      time.Time
	lastBack      bool
	scrubbing     bool
	pointerTime   time.Time
	velocity      ui.Point
	edge          int
	coastTime     time.Time
	scrubTimer    *time.Timer
	cursorTimer   *time.Timer
	hideCursor    bool
	win           *mygo.Window
	dispatch      func(func())
	dir           string
	ctx           context.Context
	ai            *reader.AI
	// Background opens hand ownership to the main thread. If the window closes
	// before a post runs, shutdown drains any results still held here.
	work                       sync.WaitGroup
	waiting                    sync.Map // *reader.Session -> struct{}
	session                    *reader.Session
	bookID, turnID             uint64
	opening, choosing, busy    bool
	retryPath, problem         string
	anchor                     int
	layout                     reader.Layout
	presenter                  bridge.Presenter
	surface                    bridge.Surface
	slide                      pageSlide
	stats                      reader.Statistics
	elapsed                    time.Duration
	previewZoom                float64
	fallback                   string
	revision, readingRevision  *ui.Signal[int]
	full                       *ui.Signal[bool]
	stage, track               ui.Element
	viewport                   viewport
	pan, dragOrigin, panOrigin ui.Point
	moved, dragging            bool
	wheel                      float32
	nextResize, statsTimer     *time.Timer
}

func (v *viewer) shutdown() error {
	v.cancelScrub()
	if v.cursorTimer != nil {
		v.cursorTimer.Stop()
	}
	if v.nextResize != nil {
		v.nextResize.Stop()
	}
	if v.statsTimer != nil {
		v.statsTimer.Stop()
	}
	v.work.Wait()
	v.waiting.Range(func(key, value any) bool { key.(*reader.Session).Close(); return true })
	if v.session != nil {
		v.session.Close()
	}
	err := v.onlineShutdown()
	if v.ai != nil {
		err = errors.Join(err, v.ai.Close())
	}
	return err
}

func (v *viewer) post(fn func()) {
	if v.ctx.Err() != nil {
		return
	}
	v.dispatch(func() {
		if v.ctx.Err() == nil {
			fn()
		}
	})
}

func (v *viewer) refresh() {
	if v.revision == nil {
		return
	}
	v.revision.Set(v.revision.Peek() + 1)
	v.refreshReading()
}

// A new spread only changes the canvas, zoom, page number and statistics.
// Avoid recomputing styles and bindings for every toolbar button.
func (v *viewer) refreshReading() {
	v.readingRevision.Set(v.readingRevision.Peek() + 1)
	if v.stage.Valid() {
		v.stage.Repaint()
	}
	if v.track.Valid() {
		v.track.Repaint()
	}
}

func (v *viewer) choose(directory bool) { v.pick(directory, false) }
func (v *viewer) pick(directory, addRoot bool) {
	if v.choosing {
		return
	}
	v.choosing = true
	opts := mygo.OpenDialogOptions{Parent: v.win, Directory: directory, Title: "选择图片文件夹"}
	if addRoot {
		opts.Title = "添加书库"
	} else if !directory {
		opts.Title = "打开漫画"
		opts.Filters = []mygo.FileFilter{{Name: "漫画与图片", Extensions: []string{"cbz", "zip", "7z", "pdf", "jpg", "jpeg", "png", "webp", "bmp", "tif", "tiff", "gif"}}}
	}
	go func() {
		paths, err := mygo.Dialog.Open(opts)
		v.post(func() {
			v.choosing = false
			if err != nil {
				v.problem = "选择失败 · " + err.Error()
				v.refresh()
				return
			}
			if len(paths) == 0 {
				return
			}
			if addRoot {
				v.addRoot(paths[0])
			} else {
				v.drop(paths)
			}
		})
	}()
}

func (v *viewer) open(path string) {
	v.openLocal(path, -2, "")
}

func bookTitle(path string) string {
	title := filepath.Base(path)
	if ext := filepath.Ext(title); ext != "" {
		switch strings.ToLower(ext) {
		case ".cbz", ".zip", ".pdf", ".7z", ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff", ".gif":
			title = strings.TrimSuffix(title, ext)
		}
	}
	return title
}

// The toolbar and chapter drawer share a snapshot of the original, unfiltered
// folder. Opening a file directly builds that snapshot off the UI thread.
func (v *viewer) prepareQueue(path string) {
	v.queueIndex = 0
	if path == "" {
		v.queue = nil
		return
	}
	find := func(books []string) int {
		return slices.IndexFunc(books, func(b string) bool { return strings.EqualFold(b, path) })
	}
	var books []string
	for _, item := range v.local.folders {
		if !item.Folder {
			books = append(books, item.Path)
		}
	}
	if i := find(books); i >= 0 {
		v.queue, v.queueIndex = books, i
		return
	}
	if i := find(v.queue); i >= 0 && len(v.queue) > 1 {
		v.queueIndex = i
		return
	}
	v.queue = []string{path}
	current := v.session
	v.work.Go(func() {
		paths, err := library.Books(filepath.Dir(path))
		if err != nil {
			return
		}
		i := find(paths)
		if i < 0 {
			return
		}
		v.post(func() {
			if current == v.session {
				v.queue, v.queueIndex = paths, i
				v.refresh()
			}
		})
	})
}
func (v *viewer) canSwitch(back bool) bool {
	if v.adjacent == nil {
		return false
	}
	if d := v.readerDetail; d != nil {
		return v.readerChapter >= 0 && v.readerChapter < len(d.chapters) && d.adjacent(v.readerChapter, back) >= 0
	}
	if back {
		return v.queueIndex > 0
	}
	return v.queueIndex+1 < len(v.queue)
}

// -2 resumes the last visit. -1 starts on the final spread when going back.
func (v *viewer) openLocal(path string, page int, password string) {
	if path == "" {
		return
	}
	abs, err := filepath.Abs(path)
	if err != nil {
		v.problem = err.Error()
		v.refresh()
		return
	}
	path = abs
	if page == -2 {
		p, _ := v.db.Find(path)
		page = p.PageIndex
	}
	book := readingBook{title: bookTitle(path), path: path, page: page, adjacent: v.nextBook,
		progress: func(i, n int) { v.db.Record(path, i, n) },
	}
	v.startBook(book, func() (reader.Document, error) {
		dll := filepath.Join(v.dir, "pdfium.dll")
		if password != "" {
			return reader.OpenPDFWithPassword(path, dll, password)
		}
		return reader.Open(path, dll)
	})
}

type readingBook struct {
	title, path string
	page        int
	progress    func(int, int)
	adjacent    func(bool)
	catalog     func()
	online      bool
	detail      *onlineDetail
	chapter     int
}

func (v *viewer) readOnline(title string, doc reader.Document, page int, progress func(int, int), adjacent func(bool), catalog func(), d *onlineDetail, index int) {
	book := readingBook{title: title, page: page, online: true, detail: d, chapter: index, progress: progress, adjacent: adjacent,
		catalog: func() { v.stopReading(); v.showOnline(); catalog() }}
	v.startBook(book, func() (reader.Document, error) { return doc, nil })
}

func (v *viewer) startBook(book readingBook, open func() (reader.Document, error)) {
	if !book.online {
		v.cancelOnlineReading()
	}
	v.bookID++
	id := v.bookID
	v.opening = true
	v.retryPath, v.problem = "", ""
	v.refresh()
	v.work.Go(func() {
		doc, err := open()
		var next *reader.Session
		if err == nil {
			next, err = reader.NewSession(doc, reader.Options{AI: v.ai})
			if err != nil {
				doc.Close()
			} else {
				v.waiting.Store(next, struct{}{})
			}
		}
		v.post(func() {
			if next != nil {
				v.waiting.Delete(next)
			}
			if v.bookID != id {
				if next != nil {
					v.work.Go(func() { next.Close() })
				}
				return
			}
			v.opening = false
			if err != nil {
				v.retryPath = book.path
				v.problem = fmt.Sprintf("无法打开 %s · %v", book.title, err)
				if errors.Is(err, reader.ErrPDFPassword) {
					v.problem = "PDF 需要有效密码，按 F5 重新输入"
					v.dialog.Set("PDF 密码")
				}
				v.refresh()
				return
			}
			if !v.isReading() {
				v.returnTo = v.screen.Peek()
			}
			v.release()
			v.readerDetail, v.readerChapter = book.detail, book.chapter
			v.title, v.path = book.title, book.path
			v.progress, v.adjacent, v.catalog = book.progress, book.adjacent, book.catalog
			v.session = next
			v.prepareQueue(book.path)
			page := book.page
			if page == -1 {
				page = v.count() - 1
			}
			v.anchor = v.layout.Order.Spread(page, v.count()).Anchor
			v.stats = next.Engine().Stats()
			v.lastWheel, v.lastTurn = time.Time{}, time.Time{}
			v.slide = pageSlide{}
			v.elapsed = 0
			v.layout.Zoom = 1
			v.dialog.Set("")
			v.switchTo(readingScreen)
			if v.win != nil {
				v.win.SetTitle(book.title + " — " + windowTitle)
			}
			v.render(false, true)
		})
	})
}

func (v *viewer) release() {
	v.turnID++
	v.stopCoast()
	v.cancelScrub()
	if old := v.session; old != nil {
		v.cancelOnlineReading()
		old.Suspend()
		v.work.Go(func() { old.Close() })
	}
	v.session = nil
	v.surface = bridge.Surface{}
	v.slide = pageSlide{}
	v.progress, v.adjacent, v.catalog = nil, nil, nil
	v.dragging, v.scrubbing, v.busy = false, false, false
}

func (v *viewer) switchTo(to screen) {
	v.pad.Reset()
	v.screen.Set(to)
	v.refresh()
}
func (v *viewer) isReading() bool { return v.screen.Peek() == readingScreen }
func (v *viewer) stopReading() {
	v.bookID++
	v.opening = false
	v.problem, v.retryPath = "", ""
	// Keep the active document available to the title bar while browsing.
	v.turnID++
	v.stopCoast()
	v.cancelScrub()
	v.cancelOnlineReading()
	if v.session != nil {
		v.session.Suspend()
	}
	for _, t := range []*time.Timer{v.nextResize, v.statsTimer, v.cursorTimer} {
		if t != nil {
			t.Stop()
		}
	}
	v.dragging, v.scrubbing, v.busy = false, false, false
	v.edge = 0
	v.slide = pageSlide{}
	v.viewport = viewport{}
	if v.layout.Fullscreen && v.win != nil {
		v.win.SetFullScreen(false)
	}
	if v.win != nil {
		v.win.SetTitle(windowTitle)
	}
	v.dialog.Set("")
	v.switchTo(v.returnTo)
}
func (v *viewer) resumeReading() {
	if v.session == nil || v.isReading() {
		return
	}
	v.bookID++
	v.opening = false
	v.problem, v.retryPath = "", ""
	v.cancelOnlineReading()
	v.returnTo = v.screen.Peek()
	v.dialog.Set("")
	v.switchTo(readingScreen)
	if v.win != nil {
		v.win.SetTitle(v.title + " — " + windowTitle)
	}
	v.render(false, false)
}
func (v *viewer) home() {
	if v.isReading() {
		v.stopReading()
	}
	if v.screen.Peek() == onlineScreen {
		v.leaveOnline()
	}
	v.switchTo(localScreen)
	v.browse("")
}
func (v *viewer) showOnline() {
	if v.isReading() {
		v.stopReading()
	}
	if v.opening {
		v.opening = false
		v.bookID++
	}
	v.problem, v.retryPath = "", ""
	v.switchTo(onlineScreen)
}
func (v *viewer) back() {
	if v.dialog.Peek() != "" {
		v.dialog.Set("")
		return
	}
	if v.cancelShelfOpen() {
		return
	}
	if v.layout.Fullscreen && v.win != nil {
		v.win.SetFullScreen(false)
		return
	}
	if v.problem != "" || v.opening {
		v.bookID++
		v.opening = false
		v.problem, v.retryPath = "", ""
		v.refresh()
		return
	}
	switch v.screen.Peek() {
	case readingScreen:
		v.stopReading()
	case onlineScreen:
		if !v.onlineBack() {
			v.home()
		}
	default:
		v.localBack()
	}
}

func (v *viewer) count() int {
	if v.session == nil {
		return 0
	}
	return v.session.Engine().Count()
}

func (v *viewer) render(backward, reset bool) {
	v.cancelScrub()
	if v.surface.Anchor == v.anchor {
		// Layout and filter changes invalidate the moving spread.
		v.slide = pageSlide{}
	}
	if reset {
		v.stopCoast()
		v.pan = ui.Point{}
	}
	if v.session == nil || v.viewport.w <= 0 || v.viewport.h <= 0 {
		v.busy = v.session != nil
		v.refreshReading()
		return
	}
	v.turnID++
	id := v.turnID
	v.retryPath = ""
	v.problem = ""
	v.fallback = ""
	v.busy = true
	v.layout.Width, v.layout.Height, v.layout.DPI = v.viewport.available()
	l := v.layout
	// Zoom and filter changes can keep the on-screen pixels until the
	// final image arrives. Replacing them with an unfiltered preview
	// would flash and submit an extra decode per page.
	if !reset && l.Filters&(reader.ComicHD|reader.AIDenoise) != 0 && v.surface.Anchor == v.anchor {
		spread := l.Order.Spread(v.anchor, v.count())
		l.SkipPreview = slices.EqualFunc(spread.Pages, v.surface.Pages, func(i int, page bridge.Page) bool {
			return i == page.Number
		})
	}
	s := v.session
	start := time.Now()
	scrub := v.scrubbing
	err := v.presenter.Navigate(v.ctx, s, v.anchor, l, backward, v.post, func(sf bridge.Surface, err error) {
		if v.turnID != id {
			return
		}
		v.busy = sf.Preview
		if err != nil {
			if !errors.Is(err, context.Canceled) {
				v.problem = "页面加载失败，按 F5 重试 · " + err.Error()
			}
			v.slide = pageSlide{}
			v.surface = bridge.Surface{}
		} else {
			if v.progress != nil && (v.surface.Anchor != sf.Anchor || len(v.surface.Pages) == 0) {
				v.progress(v.anchor, v.count())
			}
			if v.surface.Anchor != sf.Anchor {
				// Do not restart an interrupted slide from an intermediate
				// page or slide through an arbitrary jump in the book.
				adjacent := l.Order.Step(v.surface.Anchor, v.count(), backward) == sf.Anchor
				animate := len(v.surface.Pages) > 0 && adjacent && !scrub && !v.scrubbing &&
					l.Zoom == 1 && l.Fit == reader.FitPage && time.Since(v.lastTurn) >= rapidTurnInterval
				v.lastTurn = time.Now()
				v.slide = pageSlide{}
				if animate {
					v.slide = pageSlide{previous: v.surface, toLeft: (sf.Anchor > v.surface.Anchor) != l.Order.RTL}
				}
			}
			// The windowed layout reserves four 6-DIP margins across a pair.
			// Only the inner two margins and borders separate the bitmaps.
			if !l.Fullscreen && len(sf.Pages) == 2 {
				sf.Gap = 14
			}
			v.surface = sf
			v.previewZoom = l.Zoom
			v.elapsed = time.Since(start)
			if reset {
				v.pan.Y = v.topOffset()
			}
			if v.ai != nil && !sf.Preview && l.Filters&(reader.ComicHD|reader.AIDenoise) != 0 {
				v.work.Go(func() {
					status := v.ai.Status(l.Filters == reader.ComicHD)
					v.post(func() {
						if id != v.turnID {
							return
						}
						if status != nil {
							v.fallback = "AI 不可用 · 已降级"
							v.readingRevision.Set(v.readingRevision.Peek() + 1)
						}
					})
				})
			} else {
				v.fallback = ""
			}
		}
		v.stats = s.Engine().Stats()
		v.refreshReading()
		if !sf.Preview {
			v.sampleStats(id, 0)
		}
	})
	if err != nil {
		v.busy = false
		v.problem = err.Error()
		v.refreshReading()
	} else if v.busy {
		// A synchronous cache hit has already refreshed the complete view.
		v.refreshReading()
	}
}

// The decoded neighbors can settle after the foreground frame. Sample only
// while the queue is active, avoiding a permanent frame or polling timer.
func (v *viewer) sampleStats(id uint64, n int) {
	if v.statsTimer != nil {
		v.statsTimer.Stop()
	}
	v.statsTimer = time.AfterFunc(300*time.Millisecond, func() {
		v.post(func() {
			if id != v.turnID || v.session == nil {
				return
			}
			if stats := v.session.Engine().Stats(); stats != v.stats {
				v.stats = stats
				v.readingRevision.Set(v.readingRevision.Peek() + 1)
			}
			if v.stats.Pending > 0 && n < 20 {
				v.sampleStats(id, n+1)
			}
		})
	})
}
