package main

import (
	"context"
	"fmt"
	"net/http"
	"os"
	"strings"

	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"

	"paperleap/reader/internal/update"
)

// package.ps1 supplies the stable version. Development builds never self-update.
var appVersion string

type updatePhase int

const (
	unchecked updatePhase = iota
	checking
	upToDate
	checkFailed
	available
	downloading
	downloadFailed
	readyToInstall
)

type updateState struct {
	version, exe string
	client       *http.Client
	phase        *ui.Signal[updatePhase]
	percent      *ui.Signal[int]
	release      *update.Release
	problem      string
	cancel       context.CancelFunc
	// The download worker owns staged until it posts completion or shutdown joins it.
	staged  string
	restart bool
}

func newUpdateState() updateState {
	return updateState{version: appVersion, client: update.Client(), phase: ui.NewSignal(unchecked), percent: ui.NewSignal(0)}
}

func (v *viewer) checkUpdate() {
	u := &v.updates
	switch u.phase.Peek() {
	case unchecked, upToDate, checkFailed:
	default:
		return
	}
	u.phase.Set(checking)
	v.work.Go(func() {
		r, err := update.Check(v.ctx, u.client, u.version)
		v.post(func() {
			u.release = r
			switch {
			case err != nil:
				u.problem = err.Error()
				u.phase.Set(checkFailed)
			case r == nil:
				u.phase.Set(upToDate)
			default:
				u.phase.Set(available)
			}
		})
	})
}

func (v *viewer) downloadUpdate() {
	u := &v.updates
	if p := u.phase.Peek(); p != available && p != downloadFailed {
		return
	}
	ctx, cancel := context.WithCancel(v.ctx)
	u.cancel = cancel
	u.percent.Set(0)
	u.phase.Set(downloading)
	v.work.Go(func() {
		path, err := u.release.Download(ctx, u.client, u.exe, func(n int) {
			v.post(func() { u.percent.Set(n) })
		})
		u.staged = path
		v.post(func() {
			defer cancel()
			u.cancel = nil
			switch {
			case ctx.Err() != nil:
				u.discard()
				u.phase.Set(available)
			case err != nil:
				u.problem = err.Error()
				u.phase.Set(downloadFailed)
			default:
				u.phase.Set(readyToInstall)
			}
		})
	})
}

func (u *updateState) discard() {
	if u.staged != "" {
		os.Remove(u.staged)
		u.staged = ""
	}
}

func (u *updateState) finish(shutdownErr error) error {
	defer u.discard()
	if shutdownErr != nil || !u.restart {
		return shutdownErr
	}
	return u.release.Install(u.exe, u.staged)
}

func (v *viewer) updateButton() {
	u := &v.updates
	if u.version == "" {
		return
	}
	ui.DynamicOn(u.phase.Get, func(p updatePhase) {
		label := "检查更新"
		switch p {
		case available, downloadFailed:
			label = "发现新版"
		case downloading:
			label = "正在下载"
		case readyToInstall:
			label = "重启更新"
		}
		b := v.button(label, "软件更新", 82, nil, func() {
			v.dialog.Set("软件更新")
			v.checkUpdate()
		})
		if p >= available {
			b.Style(s.Background(s.Hex("#e0f4eb")), s.Hover(s.Background(s.Hex("#d0eddf"))))
		}
		b.Children(func() {
			glyph("Refresh", 12, ink)
			ui.Text(label).Style(s.FontSize(11.5))
		})
	})
	space(6)
}

func (v *viewer) updateDialog() {
	u := &v.updates
	ui.Row().Style(s.Width(s.Fill), s.Align(s.Center)).Children(func() {
		ui.Text("软件更新").Style(s.FontSize(16), s.FontWeight(s.Semibold))
		fill()
		ui.Text("当前版本  v"+u.version).Style(s.TextColor(dim), s.FontSize(11.5))
		space(8)
		v.dialogCloseButton(28)
	})
	ui.DynamicOn(u.phase.Get, func(p updatePhase) {
		title, hint := "正在检查更新…", "正在连接 GitHub Releases"
		switch p {
		case checkFailed:
			title, hint = "暂时无法检查更新", u.problem
		case upToDate:
			title, hint = "已是最新版本", "目前没有更新的正式版。"
		case available:
			title = "发现新版本 " + u.release.Tag
			hint = fmt.Sprintf("Windows x64  ·  %.1f MB  ·  可在后台下载", float64(u.release.Size)/1e6)
		case downloading:
			title, hint = "正在下载 "+u.release.Tag, "关闭面板后可以继续阅读，下载不会中断。"
		case downloadFailed:
			title, hint = "更新未完成", u.problem
		case readyToInstall:
			title, hint = u.release.Tag+" 已就绪", "校验通过。重启后将更新程序，保留书库、设置和阅读进度。"
		}
		ui.Column().Style(s.Width(s.Fill), s.Background(rail), s.Padding(16), s.Radius(10), s.Gap(7)).Children(func() {
			ui.Row().Style(s.Width(s.Fill), s.Align(s.Center)).Children(func() {
				ui.Text(title).Style(s.FontSize(14), s.FontWeight(s.Semibold))
				if p == downloading {
					fill()
					ui.Text(func() string { return fmt.Sprintf("%d%%", u.percent.Get()) })
				}
			})
			if p == downloading {
				ui.Box().Style(s.Width(s.Fill), s.Height(5), s.Radius(3), s.Background(s.Hex("#dedede"))).Children(func() {
					ui.Box().Style(s.Dynamic(func() s.Attr { return s.Width(s.Percent(float32(u.percent.Get()))) }), s.Height(5), s.Radius(3), s.Background(mint))
				})
			}
			ui.Text(hint).Style(s.Width(s.Fill), s.TextColor(dim))
		})
		if p == available && u.release.Notes != "" {
			notes := strings.ReplaceAll(u.release.Notes, "\r\n", "\n")
			ui.ScrollView().Style(s.Width(s.Fill), s.MaxHeight(126)).Children(func() {
				ui.Text(notes).Style(s.Width(s.Fill), s.PaddingRight(16))
			})
		}
	})
	auto := ui.NewSignal(!v.db.Preferences().DisableUpdateCheck)
	ui.CheckboxBase(auto).Label("启动时自动检查更新").OnChange(func() {
		prefs := v.db.Preferences()
		prefs.DisableUpdateCheck = !auto.Peek()
		v.db.SetPreferences(prefs)
	}).Style(s.Gap(7), s.Cursor(s.CursorPointer)).Children(func() {
		ui.Box().Style(s.Width(14), s.Height(14), s.BorderWidth(1), s.BorderColor(dim), s.Radius(3), s.Align(s.Center), s.Justify(s.Center)).Children(func() {
			ui.Show(auto, func() { glyph("Check", 11, ink) })
		})
		ui.Text("启动时自动检查更新")
	})
	ui.Row().Style(s.Width(s.Fill), s.Align(s.Center), s.Gap(8)).Children(func() {
		fill()
		closePanel := func() { v.dialog.Set("") }
		ui.DynamicOn(u.phase.Get, func(p updatePhase) {
			switch p {
			case checking:
				v.outline("后台检查", closePanel)
			case checkFailed:
				v.primary("重新检查", "", v.checkUpdate)
			case available:
				v.outline("稍后再说", closePanel)
				v.primary("下载更新", "", v.downloadUpdate)
			case downloading:
				v.outline("取消下载", func() {
					if u.cancel != nil {
						u.cancel()
					}
				})
				v.primary("后台下载", "", closePanel)
			case downloadFailed:
				v.primary("重新下载", "", v.downloadUpdate)
			case readyToInstall:
				v.outline("稍后再说", closePanel)
				v.primary("重启并更新", "", func() {
					u.restart = true
					v.win.Close()
				})
			default:
				v.primary("完成", "", closePanel)
			}
		})
	})
}
