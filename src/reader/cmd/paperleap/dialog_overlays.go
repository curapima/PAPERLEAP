package main

import (
	"context"
	"os"
	"path/filepath"
	"time"

	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/transfer"
	"github.com/egoist/mygo/ui"

	"paperleap/reader/library"
)

func (v *viewer) toastViewport() {
	ui.ToastViewportBase(func(viewport ui.Element) {
		viewport.PassThrough(true).Style(s.AlignSelf(s.Center), s.Align(s.Center), s.Gap(8), s.MarginTop(func() float32 {
			if v.full.Get() {
				return 18
			}
			if v.screen.Get() == readingScreen {
				return 116
			}
			return 70
		}))
	}, func(t ui.ToastParts) {
		t.Root.PassThrough(true).Style(s.Direction(s.Horizontal), s.Align(s.Center), s.Gap(10), s.Padding(9, 16),
			s.Background(s.Hex("#161616e6")), s.Radius(20), s.MaxWidth(600), s.Font("Segoe UI Variable Text"),
			s.FontSize(12), s.FontWeight(s.Medium), s.TextColor(paper),
			s.Shadow(s.BoxShadow{Y: 5, Blur: 18, Color: s.RGBA(0, 0, 0, .09)}),
			s.Enter(s.Y(-10), s.Opacity(0)), s.Exit(s.Opacity(0)),
			ui.Animate(&ui.Transition{Pose: true, Animation: ui.Animation{Duration: 140 * time.Millisecond}}))
		ui.Text(t.Title).PassThrough(true).Style(s.MinWidth(0), s.MaxLines(2), s.Ellipsis("…"))
		if t.Description != "" {
			ui.Text(t.Description).PassThrough(true)
		}
		if t.Action != "" {
			t.ActionButton().Style(s.Padding(2, 8), s.Radius(12), s.Background(paper), s.TextColor(mint), s.Cursor(s.CursorPointer)).
				Children(func() { ui.Text(t.Action) })
		}
	})
}

func droppedLibrary(ctx context.Context, path string) bool {
	info, err := os.Stat(path)
	if err != nil || !info.IsDir() {
		return false
	}
	images, err := library.ContainsImages(ctx, path)
	return err == nil && !images
}

func (v *viewer) drop(paths []string) {
	if len(paths) == 0 || paths[0] == "" {
		return
	}
	path := paths[0]
	// Classify folders off the UI thread. Navigation or a second drop can
	// supersede the pending request, just like a document open.
	if v.opening {
		v.bookID++
	}
	id := v.bookID
	v.opening = true
	v.refresh()
	v.work.Go(func() {
		add := droppedLibrary(v.ctx, path)
		v.post(func() {
			if v.bookID != id {
				return
			}
			v.opening = false
			if add {
				v.refresh()
				v.addRoot(path)
			} else {
				v.open(path)
			}
		})
	})
}

func (v *viewer) dropOverlay(root ui.Element) {
	const openTitle = "松开即可打开漫画"
	const fallback = "支持 PDF、图片、图片文件夹及 ZIP/CBZ/7Z 压缩包"
	over := ui.NewSignal(false)
	title, subtitle := ui.NewSignal(openTitle), ui.NewSignal(fallback)
	var cancel context.CancelFunc
	show := func(files []string, hover bool) {
		if cancel != nil {
			cancel()
			cancel = nil
		}
		over.Set(hover)
		if !hover {
			return
		}
		title.Set(openTitle)
		if len(files) == 0 {
			subtitle.Set(fallback)
			return
		}
		path := files[0]
		subtitle.Set(filepath.Base(path))
		ctx, stop := context.WithCancel(v.ctx)
		cancel = stop
		v.work.Go(func() {
			if droppedLibrary(ctx, path) {
				v.post(func() {
					if ctx.Err() == nil {
						title.Set("松开即可添加为本地书库")
					}
				})
			}
		})
	}
	// Explorer supplies names in its native file-list offer. Keep the file
	// event path too for senders which only reveal their files at drop time.
	root.OnFileDragOver(func(hover bool) { show(nil, hover) }).
		OnDataDragOver(func(offer transfer.Offer, hover bool) { show(offer.Files, hover) }).
		OnDataDrop(transfer.DropOptions{Formats: []transfer.Format{transfer.FileList}, Operations: transfer.Copy}, func(event transfer.Drop) {
			if paths, err := event.Data.Files(); err == nil {
				v.drop(paths)
			}
		})
	ui.OnCleanup(func() {
		if cancel != nil {
			cancel()
		}
	})
	ui.Show(over, func() {
		ui.Box().PassThrough(true).Style(s.Position(s.Absolute), s.Insets(0), s.Align(s.Center), s.Justify(s.Center),
			s.Background(s.Hex("#fafafacc"))).Children(func() {
			ui.Column().PassThrough(true).Style(s.Width(420), s.Padding(34, 38), s.Align(s.Center),
				s.Background(paper), s.BorderColor(mint), s.BorderWidth(2), s.Radius(20),
				s.Shadow(s.BoxShadow{Y: 9, Blur: 30, Color: s.RGBA(0, 0, 0, .14)})).Children(func() {
				ui.Box().PassThrough(true).Style(s.Width(56), s.Height(56), s.Align(s.Center), s.Justify(s.Center), s.Radius(16),
					s.Background(s.Hex("#f3f3f3"))).Children(func() { glyph("Book", 24, mint) })
				ui.Text(title).PassThrough(true).Style(s.MarginTop(16), s.FontSize(18), s.FontWeight(s.Semibold))
				ui.Text(subtitle).PassThrough(true).Style(s.MarginTop(6), s.FontSize(12), s.TextColor(dim), s.MaxWidth(340), s.MaxLines(1), s.Ellipsis("…"))
			})
		})
	})
}
