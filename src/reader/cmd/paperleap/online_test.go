package main

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"image/png"
	"os"
	"path/filepath"
	"testing"
	"time"

	"github.com/egoist/mygo/ui"

	"paperleap/reader"
	"paperleap/reader/library"
	"paperleap/reader/online"
)

// Seed the on-disk .NET-compatible wire format, so no external service or
// existing account is needed to exercise the full native UI and reader.
func seedOnlineBook(t *testing.T, v *viewer, book online.Comic) {
	t.Helper()
	src := v.online.source
	hash := func(value string) string { return fmt.Sprintf("%X", sha256.Sum256([]byte(value))) }
	scope := hash(fmt.Sprintf("{\"Id\":%q,\"comicId\":%q,\"connection\":{\"ApiBaseUrl\":%q,\"Authorization\":\"\"}}", src.ID, book.ID, src.Website))
	write := func(path string, data []byte) {
		if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(path, data, 0600); err != nil {
			t.Fatal(err)
		}
	}
	index := func(key string, value any) {
		body, err := json.Marshal(value)
		if err != nil {
			t.Fatal(err)
		}
		encrypted, err := online.Protect(body, []byte(key))
		if err != nil {
			t.Fatal(err)
		}
		write(filepath.Join(v.root, "online-cache", "indexes", key), encrypted)
	}
	var chapters []online.Chapter
	for i, name := range []string{"风从海上来", "隧道里的回声", "候车室", "夏夜的信", "潮汐表", "第一班车", "站台尽头", "远山", "归途"} {
		chapter := online.Chapter{ID: fmt.Sprint(i + 1), Title: fmt.Sprintf("第 %d 话  ·  %s", i+1, name), Group: "chapter"}
		chapters = append(chapters, chapter)
		data, err := demoPages.ReadFile(fmt.Sprintf("demo/%02d.jpg", i+1))
		if err != nil {
			t.Fatal(err)
		}
		key := hash(scope+"\n"+chapter.ID) + ".pages"
		page := online.Page{ID: chapter.ID, URL: "https://127.0.0.1:1/" + chapter.ID, OfflineKey: hash(key + "\n" + chapter.ID + "\n0")}
		index(key, []online.Page{page})
		write(filepath.Join(v.root, "online-cache", "offline", page.OfflineKey+".image"), data)
		if len(v.online.store.CachedPages(src, book.ID, chapter.ID)) != 1 {
			t.Fatal("offline index scope changed")
		}
		write(v.online.shelf.CoverPath(src.ID, chapter.ID), data)
		if i == 0 && book.ID == "42" || i == 1 && book.ID == "43" {
			write(v.online.shelf.CoverPath(src.ID, book.ID), data)
		}
	}
	index(scope+".chapters", chapters)
}

func TestOnlineViewShelfAndChapterReader(t *testing.T) {
	dir := t.TempDir()
	db, err := library.Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(t.Context())
	defer cancel()
	v := newViewer(ctx, db, dir)
	v.root = dir
	v.ai = &reader.AI{}
	v.layout.Filters = 0
	v.initOnline()
	posted := make(chan func(), 128)
	v.dispatch = func(f func()) {
		select {
		case posted <- f:
		case <-ctx.Done():
		}
	}
	defer func() {
		cancel()
		v.shutdown()
		if err := db.Flush(); err != nil {
			t.Error(err)
		}
	}()
	book := online.Comic{ID: "42", Title: "山海线"}
	other := online.Comic{ID: "43", Title: "江城纪事"}
	seedOnlineBook(t, v, book)
	seedOnlineBook(t, v, other)
	v.screen.Set(onlineScreen)
	list := []online.Comic{book, other}
	for i, name := range []string{"白昼列车", "回声", "晴雨之间", "风起时", "潮汐", "云的远方", "来信"} {
		list = append(list, online.Comic{ID: fmt.Sprint(i + 3), Title: name})
	}
	v.online.results.Set(list)
	v.online.more.Set(true)
	tt := ui.NewTester(v.view, 1240, 860)
	defer tt.Close()
	wait := func(done func() bool) {
		t.Helper()
		until := time.After(5 * time.Second)
		for !done() {
			select {
			case f := <-posted:
				f()
			case <-time.After(5 * time.Millisecond):
			case <-until:
				t.Fatalf("view did not settle: %v %s", tt.Texts(), v.problem)
			}
			tt.Frame()
		}
	}
	capture := func(name string) {
		if root := os.Getenv("PAPERLEAP_TEST_CAPTURE_DIR"); root != "" {
			wait(func() bool { return len(v.covers) == 0 && len(posted) == 0 })
			tt.Advance(500 * time.Millisecond)
			f, err := os.Create(filepath.Join(root, "online-"+name+".png"))
			if err != nil {
				t.Fatal(err)
			}
			defer f.Close()
			if err = png.Encode(f, tt.Image()); err != nil {
				t.Fatal(err)
			}
		}
	}
	click := func(label string) {
		t.Helper()
		if err := tt.Click(label); err != nil {
			t.Fatalf("click %s failed: %v, %v", label, err, tt.Texts())
		}
	}
	wait(func() bool { return v.local.backdrop.Peek() != nil })
	if !tt.HasText("查看章节 →") || !tt.HasText("热门漫画") || !tt.HasText("访问原站") || !tt.HasText("加载更多") {
		t.Fatal(tt.Texts())
	}
	first, found := tt.Find(book.Title)
	fifth, last := tt.Find("晴雨之间")
	if !found || !last || fifth.X-first.X != 4*220 || fifth.Y != first.Y {
		t.Fatalf("online covers must use the original five-column layout at 1240 DIP: %+v %+v", first, fifth)
	}
	capture("browse")
	// Preview a monochrome cover, then return to the original colour cover.
	preview := func(target ui.Rect, name string) {
		t.Helper()
		before := v.local.backdrop.Peek()
		tt.MoveTo(target.Center())
		wait(func() bool { return v.local.backdrop.Peek() != before && v.local.backdrop.Peek() != nil })
		capture(name)
	}
	preview(fifth, "monochrome")
	preview(first, "colour")
	tt.MoveTo(ui.Point{X: 300, Y: 70})
	if !tt.HasText("源设置") {
		t.Fatal(tt.Texts())
	}
	parent := tt
	closed := false
	tt = ui.NewTester(func() {
		v.sourceSettingsView(v.online.source, func() { closed = true }, v.post)
	}, 600, 810)
	defer tt.Close()
	if !tt.HasText("登录令牌") || !tt.HasText("查询额度") {
		t.Fatal(tt.Texts())
	}
	capture("settings")
	click("登录并读取额度")
	wait(func() bool { return tt.HasText("请输入 Komiic 邮箱和密码") })
	click("恢复默认")
	if !tt.HasText("保存后将恢复默认线路和游客模式。") {
		t.Fatal(tt.Texts())
	}
	click("取消")
	if !closed {
		t.Fatal("source settings did not close")
	}
	tt = parent
	v.online.more.Set(false)
	tt.Frame()
	tt.Wheel(ui.Point{X: 350, Y: 380}, 0, 99, false, 0)
	tt.Advance(350 * time.Millisecond)
	if v.online.scroll.Y() <= 0 {
		t.Fatal("wheel did not scroll browse grid")
	}
	v.online.scroll.ScrollTo(0, 0)
	tt.Frame()
	tt.Key(ui.Ctrl, ui.KeyF)
	tt.Type("关键词")
	if v.online.query.Peek() != "关键词" {
		t.Fatal("Ctrl+F did not focus search field")
	}
	click("清除搜索内容")
	if v.online.query.Peek() != "" {
		t.Fatal("search text was not cleared")
	}
	browseBackdrop := v.local.backdrop.Peek()
	click(book.Title)
	wait(func() bool { return v.online.detail != nil && !v.online.busy.Peek() })
	if !tt.HasText("风从海上来") || !tt.HasText("共 9 话") || tt.HasText("下载本章") {
		t.Fatal(tt.Texts())
	}
	wait(func() bool { return v.local.backdrop.Peek() != nil && v.local.backdrop.Peek() != browseBackdrop })
	capture("chapters")
	click("第 3 话  ·  候车室")
	if v.online.detail.current.Peek() != 2 || v.isReading() {
		t.Fatal("single click should only select a chapter")
	}
	click("第 1 话  ·  风从海上来")
	click("收藏到书架")
	if len(v.onlineShelf()) != 1 || len(v.onlineRecent()) != 0 {
		t.Fatal("new favorite should have no progress")
	}
	click("章节排序")
	if !db.Preferences().ChapterDescending || !tt.HasText("倒序（最新优先）") || v.online.detail.current.Peek() != 8 {
		t.Fatal("chapter order not remembered")
	}
	click("章节排序")
	if err := tt.Focus("筛选章节"); err != nil {
		t.Fatal(err)
	}
	tt.Type("2")
	if tt.HasText("第一班车") || v.online.detail.current.Peek() != 1 || !tt.HasText("匹配 1 / 9 话") {
		t.Fatal(tt.Texts())
	}
	tt.Type("0")
	if !tt.HasText("没有匹配的章节") || v.online.detail.current.Peek() != -1 {
		t.Fatal(tt.Texts())
	}
	tt.Key(0, ui.KeyEscape)
	if v.online.detail == nil || v.online.detail.current.Peek() != 0 {
		t.Fatal(tt.Texts())
	}
	click("下载与管理")
	wait(func() bool { return tt.HasText("已离线保存") })
	capture("downloads")
	click("下载本章")
	wait(func() bool { return !v.online.busy.Peek() && tt.HasText("已保存 1 个章节") })
	click("开始阅读")
	wait(func() bool { return v.isReading() && len(v.surface.Pages) > 0 })
	if len(v.onlineRecent()) != 1 {
		t.Fatal("progress not recorded")
	}
	capture("reading")
	tt.Key(0, ui.KeyPageDown)
	wait(func() bool {
		p := v.online.shelf.Find(v.online.source.ID, book.ID).Progress
		return p != nil && p.ChapterID == "2"
	})
	click("章节目录")
	if v.isReading() || v.online.detail.current.Peek() != 1 || v.online.prefetch != nil || !tt.HasText("继续阅读") {
		t.Fatalf("catalog did not restore the selection: %v", tt.Texts())
	}
	click("已收藏（点击移出）")
	if len(v.onlineShelf()) != 0 || len(v.onlineRecent()) != 1 {
		t.Fatal("removing from shelf lost progress")
	}
	click("收藏到书架")
	click("书库首页")
	v.local.scroll.ScrollTo(0, 400)
	tt.Frame()
	if err := tt.RightClick("选章节"); err != nil {
		t.Fatal(err, tt.Texts())
	}
	if err := tt.ChooseMenuItem("移出在线书架"); err != nil {
		t.Fatal(err, tt.Menu())
	}
	if len(v.onlineShelf()) != 0 {
		t.Fatal("home card retained after remove")
	}
	click("撤销移出")
	if len(v.onlineShelf()) != 1 {
		t.Fatal("undo did not restore membership")
	}
	click("选章节")
	wait(func() bool { return v.online.detail != nil && !v.online.busy.Peek() })
	if v.online.detail.current.Peek() != 1 {
		t.Fatal("home catalog lost progress")
	}
	// Browsing another catalogue must not replace the suspended reader's
	// chapter queue. Jump far enough to take the drawer's direct route.
	click("在线书库")
	click(other.Title)
	wait(func() bool { return v.online.detail != nil && !v.online.busy.Peek() })
	if v.online.detail.book != other {
		t.Fatal("other catalogue was not selected")
	}
	click("回到阅读")
	tt.Key(0, ui.KeyB)
	tt.Advance(300 * time.Millisecond)
	if !tt.HasText("共 9 话 · 当前第 2 话") || v.readerDetail == nil || v.readerDetail.book != book {
		t.Fatal(tt.Texts())
	}
	click("第 6 话  ·  第一班车")
	wait(func() bool {
		p := v.online.shelf.Find(v.online.source.ID, book.ID).Progress
		return v.isReading() && v.readerChapter == 5 && p != nil && p.ChapterID == "6"
	})
	click("章节目录")
	if v.online.detail.book != book || v.online.detail.current.Peek() != 5 {
		t.Fatal("drawer selected a chapter from the wrong book")
	}
	click("书库首页")
	v.onlineShelf()[0].open()
	tt.Frame()
	if !v.online.shelfOpening || v.screen.Peek() != localScreen || !tt.HasText("正在打开《山海线》") {
		t.Fatal(tt.Texts())
	}
	tt.Key(0, ui.KeyEscape)
	if v.online.shelfOpening || !tt.HasText("已取消打开") {
		t.Fatal(tt.Texts())
	}
	v.onlineShelf()[0].open()
	wait(func() bool { return v.isReading() && len(v.surface.Pages) > 0 })
	if v.readerChapter != 5 {
		t.Fatal("shelf did not open the saved chapter")
	}
	tt.Key(0, ui.KeyEscape)
	if v.screen.Peek() != localScreen {
		t.Fatal("shelf resume did not return home")
	}
	if len(tt.Untracked()) > 0 || len(tt.OwnedWrites()) > 0 {
		t.Log("MyGo diagnostics", tt.Untracked(), tt.OwnedWrites())
	}
}
