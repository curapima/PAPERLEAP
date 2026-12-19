package main

import (
	"context"
	"fmt"
	"image/png"
	"os"
	"path/filepath"
	"testing"
	"time"

	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/transfer"
	"github.com/egoist/mygo/ui"

	"paperleap/reader"
	"paperleap/reader/gamepad"
	"paperleap/reader/library"
	"paperleap/reader/online"
)

func TestReaderDialogsAtMinimumWindow(t *testing.T) {
	root := t.TempDir()
	db, err := library.Open(root)
	if err != nil {
		t.Fatal(err)
	}
	v := newViewer(t.Context(), db, root)
	doc, err := openDemo()
	if err != nil {
		t.Fatal(err)
	}
	v.session, err = reader.NewSession(doc, reader.Options{})
	if err != nil {
		doc.Close()
		t.Fatal(err)
	}
	defer func() { v.shutdown(); db.Flush() }()
	v.layout.Order = reader.ReadingOrder{RTL: true, CoverSingle: true}
	v.screen.Set(readingScreen)
	var dropped string
	var clicked bool
	tt := ui.NewTester(func() {
		root := ui.Column().Style(s.Width(s.Fill), s.Height(s.Fill), s.Background(paper)).
			OnClick(func() { clicked = true }).OnFileDrop(func(paths []string) { dropped = paths[0] })
		root.Children(func() {
			v.dialogs()
			v.dropOverlay(root)
		})
	}, 960, 600)
	defer tt.Close()
	capture := func(label string) {
		tt.Advance(750 * time.Millisecond)
		if path := os.Getenv("PAPERLEAP_DIALOG_TEST_DIR"); path != "" {
			f, err := os.Create(filepath.Join(path, label+".png"))
			if err != nil {
				t.Fatal(err)
			}
			defer f.Close()
			if err := png.Encode(f, tt.Image()); err != nil {
				t.Fatal(err)
			}
		}
	}
	show := func(kind string) { v.dialog.Set(kind); tt.Frame() }
	assertClosed := func() {
		t.Helper()
		if v.dialog.Peek() != "" {
			t.Fatalf("dialog still open: %q, %q", v.dialog.Peek(), tt.Texts())
		}
	}
	center := ui.Point{X: 480, Y: 300}
	if !tt.DragFiles(center) {
		t.Fatal("file drag refused")
	}
	capture("drop")
	if !tt.HasExactText("松开即可打开漫画") {
		t.Fatal(tt.Texts())
	}
	if !tt.DropFiles(center, "漫画.cbz") || dropped != "漫画.cbz" || tt.HasExactText("松开即可打开漫画") {
		t.Fatalf("overlay captured file drop or failed to hide: %q %q", dropped, tt.Texts())
	}
	show("阅读设置")
	tt.Key(0, ui.KeyRight)
	if v.margin != .5 {
		t.Fatal(v.margin)
	}
	capture("settings")
	v.settingsPad(gamepad.Right)
	if v.margin != 1 || db.Preferences().Margin != 1 {
		t.Fatal("gamepad slider", v.margin)
	}
	v.settingsPad(gamepad.Down)
	v.settingsPad(gamepad.Right)
	v.settingsPad(gamepad.Confirm)
	if v.theme != 1 {
		t.Fatal("gamepad theme selection", v.theme)
	}
	v.settingsPad(gamepad.Down)
	v.settingsPad(gamepad.Confirm)
	if v.layout.Order.RTL {
		t.Fatal("gamepad checkbox")
	}
	v.settingsPad(gamepad.Confirm)
	tt.Key(0, ui.KeyC)
	if v.layout.Order.CoverSingle {
		t.Fatal("checkbox hotkey")
	}
	if err := tt.Click("从右向左翻页（日漫）"); err != nil || v.layout.Order.RTL {
		t.Fatal("checkbox click", err)
	}
	tt.Key(0, ui.KeyF1)
	capture("help")
	if !tt.HasExactText("快捷键与手势") {
		t.Fatal(tt.Texts())
	}
	if v.settingsPad != nil {
		t.Fatal("settings gamepad handler retained after closing panel")
	}
	tt.Key(0, ui.KeyF1)
	assertClosed()
	show("使用帮助")
	tt.Advance(time.Second)
	tt.Key(0, ui.KeyEscape)
	assertClosed()
	show("跳页")
	capture("jump")
	tt.Type("4")
	tt.Key(0, ui.KeyEnter)
	if v.anchor != 3 {
		t.Fatal("page replacement", v.anchor)
	}
	assertClosed()
	tt.Advance(220 * time.Millisecond)
	clicked = false
	tt.ClickAt(ui.Point{X: 480, Y: 132})
	if !tt.HasExactText("已跳转至第 4 页") || !clicked {
		t.Fatal("toast intercepted clicks", tt.Texts())
	}
	show("跳页")
	if err := tt.Click("75%"); err != nil || v.anchor != 6 {
		t.Fatal("preset", v.anchor, err)
	}
	assertClosed()
	show("跳页")
	tt.Type("-1")
	tt.Key(0, ui.KeyEnter)
	if v.anchor != 0 {
		t.Fatal("jump below range", v.anchor)
	}
	assertClosed()
	v.readerDetail = &onlineDetail{book: online.Comic{Title: "在线测试书"}, chapters: []online.Chapter{
		{Group: "chapter", Title: "第 1 话"}, {Group: "book", Title: "第 1 卷"}, {Group: "chapter", Title: "第 2 话"}, {Group: "chapter", Title: "第 3 话"},
	}}
	v.readerChapter = 2
	var previous bool
	v.adjacent = func(back bool) { previous = back }
	show("目录")
	capture("drawer")
	if !tt.HasExactText("共 3 话 · 当前第 2 话") || tt.HasExactText("第 1 卷") || !tt.HasExactText("第 3 话") {
		t.Fatal(tt.Texts())
	}
	tt.Key(0, ui.KeyB)
	assertClosed()
	show("目录")
	tt.Advance(220 * time.Millisecond)
	if err := tt.Click("← 上一卷 / 章"); err != nil || !previous {
		t.Fatal("drawer navigation", err)
	}
	assertClosed()
	for i := 4; i <= 100; i++ {
		v.readerDetail.chapters = append(v.readerDetail.chapters, online.Chapter{Group: "chapter", Title: fmt.Sprintf("第 %d 话", i)})
	}
	v.readerChapter = 90
	show("目录")
	capture("long-drawer")
	if !tt.HasExactText("第 90 话") {
		t.Fatal("drawer did not scroll to active entry", tt.Texts())
	}
	tt.Key(0, ui.KeyEscape)
	assertClosed()
	show("PDF 密码")
	capture("pdf")
	tt.Key(0, ui.KeyEscape)
	assertClosed()
}

func TestVolumeQueueNaturalOrderAndProgress(t *testing.T) {
	db, err := library.Open(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	dir := t.TempDir()
	for _, name := range []string{"卷 10.pdf", "卷 2.cbz", "卷 1.zip"} {
		if err := os.WriteFile(filepath.Join(dir, name), nil, 0600); err != nil {
			t.Fatal(err)
		}
	}
	db.Record(filepath.Join(dir, "卷 1.zip"), 1, 8)
	books, err := library.Books(dir)
	if err != nil {
		t.Fatal(err)
	}
	q := volumeQueue(db, books, 1)
	if len(q.entries) != 3 || q.current != 1 || q.entries[0].badge != "25%" || q.entries[1].badge != "当前" || q.entries[2].badge != "未读" || q.entries[2].title != "卷 10" {
		t.Fatalf("unexpected queue %#v", q)
	}
	if err := db.Flush(); err != nil {
		t.Fatal(err)
	}
}

func TestExplorerDropClassifiesFolderAndOpensLibrary(t *testing.T) {
	root, folder := t.TempDir(), t.TempDir()
	db, err := library.Open(root)
	if err != nil {
		t.Fatal(err)
	}
	images := filepath.Join(folder, "第一卷")
	if err := os.Mkdir(images, 0700); err != nil {
		t.Fatal(err)
	}
	page := filepath.Join(images, "001.jpg")
	if err := os.WriteFile(page, nil, 0600); err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(t.Context())
	if !droppedLibrary(ctx, folder) || droppedLibrary(ctx, images) || droppedLibrary(ctx, page) {
		t.Fatal("image books should open directly and parent folders should become libraries")
	}
	v := newViewer(ctx, db, root)
	queue := make(chan func(), 16)
	v.dispatch = func(fn func()) { queue <- fn }
	tt := ui.NewTester(func() {
		root := ui.Column().Style(s.Width(s.Fill), s.Height(s.Fill)).OnFileDrop(v.drop)
		root.Children(func() { v.dropOverlay(root) })
	}, 960, 600)
	defer func() { cancel(); tt.Close(); v.shutdown(); db.Flush() }()
	data, err := transfer.FileData(folder, page)
	if err != nil {
		t.Fatal(err)
	}
	center := ui.Point{X: 480, Y: 300}
	if !tt.DragData(center, data, transfer.Copy) || !tt.HasExactText("松开即可打开漫画") {
		t.Fatal("native offer ignored")
	}
	if op := tt.DropData(center, data, transfer.Copy); op != transfer.Copy || tt.HasExactText("松开即可打开漫画") {
		t.Fatal("native file drop refused", op)
	}
	timeout := time.After(3 * time.Second)
	for v.local.folder != folder || v.local.loading {
		select {
		case fn := <-queue:
			fn()
		case <-timeout:
			t.Fatal("dropped folder not added", v.problem)
		}
	}
	if len(db.Roots()) != 1 || db.Roots()[0].Path != folder {
		t.Fatal("drop should import only first path", db.Roots())
	}
}

func TestPresetUsesOriginalRounding(t *testing.T) {
	for _, tc := range [][3]int{{1, 75, 0}, {3, 25, 0}, {3, 75, 2}, {2, 50, 0}, {11, 50, 5}, {11, 100, 10}} {
		if got := jumpPreset(tc[0], tc[1]); got != tc[2] {
			t.Fatal(tc, got)
		}
	}
}
