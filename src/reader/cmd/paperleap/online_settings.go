package main

import (
	"context"
	"fmt"

	"github.com/egoist/mygo"
	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"

	"paperleap/reader/online"
)

func sourceHints(src *online.Source) (string, string) {
	if src.Account {
		return "登录信息只发送到这个原站。切换地区请在漫画源下拉框选择另一条 Komiic 线路。", "也可导入浏览器中此站的 komiic-access-token 值。凭据过期时重新登录；不同地区的登录状态分开保存。"
	}
	api := "通常保持默认；源更换线路时，可填写包含 API 路径的新地址。"
	token := fmt.Sprintf("填写原站 Authorization 请求头（%s …），也可以只粘贴令牌部分。", src.Scheme)
	switch src.ID {
	case "baozimh", "manhuagui", "mangabz", "manhuaren", "dm5", "manhuadui":
		api = "填写此漫画站的 HTTPS 地址。原站需要浏览器验证时，可能暂时无法读取。"
		if src.ID == "manhuadui" {
			api = "旧域名当前未返回漫画书库，此入口待恢复；建议选择其他漫画源。"
		}
		token = "此源读取公开网页，通常留空即可。浏览器登录状态不会自动导入。"
	case "creativecomic":
		token = "游客可读公开章节；账号章节可填写自己的原站 Bearer 令牌，权限以原站为准。"
	}
	return api, token
}

func (v *viewer) sourceSettings(src *online.Source) {
	parent := v.win.Bounds()
	work := mygo.Screen.DisplayMatching(parent).WorkArea
	w, h := 600, 510
	if src.Account {
		h = 850
	}
	pos := &mygo.Point{X: parent.X + (parent.Width-w)/2, Y: parent.Y + (parent.Height-h)/2}
	if work.Width > 0 && work.Height > 0 {
		w, h = min(w, work.Width), min(h, work.Height)
		pos.X = max(work.X, min(pos.X, work.X+work.Width-w))
		pos.Y = max(work.Y, min(pos.Y, work.Y+work.Height-h))
	}
	var dlg *mygo.Window
	dlg = mygo.NewWindow(mygo.WindowOptions{
		Title: src.Name + " — 源设置", Parent: v.win, Modal: true, DisableResize: true, DisableMinimize: true, DisableMaximize: true,
		Width: w, Height: h, Position: pos, BackgroundColor: "#fafafa", Content: ui.View(func() {
			v.sourceSettingsView(src, func() { dlg.Close() }, func(f func()) { dlg.Update(f) })
		}),
	})
}

func (v *viewer) sourceSettingsView(src *online.Source, closeDialog func(), post func(func())) {
	applyTheme()
	cfg := src.Settings()
	api, token := ui.NewSignal(cfg.APIBaseURL), ui.NewSignal(cfg.Authorization)
	email, pass := ui.NewSignal(""), ui.NewSignal("")
	busy := ui.NewSignal(false)
	problem := ui.NewSignal("")
	ctx, cancel := context.WithCancel(v.ctx)
	ui.OnCleanup(cancel)
	ui.Shortcut(0, ui.KeyEscape, closeDialog)
	settings := func() online.Settings { return online.Settings{APIBaseURL: api.Peek(), Authorization: token.Peek()} }
	quotaText := ui.NewSignal("游客与账号额度以原站实时返回为准，下载也会消耗图片额度。")
	quota := func(login bool) {
		if busy.Peek() {
			return
		}
		busy.Set(true)
		problem.Set("")
		entered := settings()
		emailValue, pw := email.Peek(), pass.Peek()
		if login {
			quotaText.Set("正在登录…")
		} else {
			quotaText.Set("正在查询额度…")
		}
		pass.Set("")
		v.work.Go(func() {
			var err error
			if login {
				entered, err = src.Login(ctx, emailValue, pw)
				if err == nil {
					post(func() {
						if ctx.Err() == nil {
							token.Set(entered.Authorization)
							quotaText.Set("已取得登录凭据，正在查询额度；点击保存启用。")
						}
					})
				}
			}
			var q online.Quota
			if err == nil {
				q, err = src.Quota(ctx, entered)
			}
			post(func() {
				if ctx.Err() != nil {
					return
				}
				busy.Set(false)
				if err != nil {
					quotaText.Set("")
					problem.Set(err.Error())
					return
				}
				reset := "原站未给出重置倒计时"
				if q.ResetInSeconds > 0 {
					reset = fmt.Sprintf("约 %.1f 小时后重置", float64(q.ResetInSeconds)/3600)
				}
				quotaText.Set(fmt.Sprintf("原站返回：已用 %d / %d 张，剩余 %d 张；%s。", q.Usage, q.Limit, max(0, q.Limit-q.Usage), reset))
			})
		})
	}
	save := func() {
		if busy.Peek() {
			return
		}
		next := settings()
		busy.Set(true)
		v.work.Go(func() {
			if ctx.Err() != nil {
				return
			}
			err := src.Configure(next)
			post(func() {
				if ctx.Err() != nil {
					return
				}
				busy.Set(false)
				if err != nil {
					problem.Set("未能保存：" + err.Error())
					return
				}
				src.LoadError = nil
				closeDialog()
				v.post(func() {
					if v.screen.Peek() != onlineScreen {
						return
					}
					v.online.source = src
					v.online.detail = nil
					v.online.redraw()
					v.searchOnline(false)
				})
			})
		})
	}
	field := func(label, hint string, value *ui.Signal[string], masked, readonly bool) {
		el := ui.TextInput(value).Password(masked).ReadOnly(readonly).Placeholder(hint).OnSubmit(save)
		el.Label(label).Style(onlineFieldStyle(), s.Width(s.Fill), s.Height(36), s.Padding(0, 10))
		if readonly {
			el.Style(s.Background(s.Hex("#f7f7f7")))
		}
	}
	box := func(contents func()) {
		ui.Column().Style(s.Width(s.Fill), s.Background(chrome), s.BorderColor(line), s.BorderWidth(1), s.Radius(12), s.Padding(18), s.NoShrink(true)).Children(contents)
	}
	ui.ScrollView().Style(s.Width(s.Fill), s.Height(s.Fill), s.Background(s.Hex("#fafafa")), s.Font("Segoe UI Variable Text"), s.FontSize(12.5), s.TextColor(ink), s.Padding(24, 28, 26)).Children(func() {
		ui.Text(src.Name).Style(s.FontSize(22), s.FontWeight(s.Semibold), s.MarginBottom(18))
		if src.Account {
			box(func() {
				ui.Text("登录 Komiic 账号").Style(s.FontSize(14), s.FontWeight(s.Semibold))
				ui.Text("邮箱").Style(s.Margin(12, 0, 5), s.FontSize(12), s.TextColor(dim))
				field("Komiic 邮箱", "输入 Komiic 注册邮箱", email, false, false)
				ui.Text("密码").Style(s.Margin(12, 0, 5), s.FontSize(12), s.TextColor(dim))
				field("Komiic 密码", "", pass, true, false)
				ui.Row().Style(s.MarginTop(12), s.Gap(8), s.Align(s.Center)).Children(func() {
					v.primary("登录并读取额度", "", func() { quota(true) }).Disabled(busy)
					v.outline("查询额度", func() { quota(false) }).Disabled(busy)
					v.textButton("打开原站", src.Website, 74, nil, func() { v.sourceSite(src) })
				})
				ui.Text("密码仅用于向原站登录，不保存。登录成功后点击“保存”启用账号。").Style(s.Width(s.Fill), s.FontSize(11.5), s.TextColor(dim), s.MarginTop(10))
				ui.Text(quotaText).Style(s.Width(s.Fill), s.FontSize(12), s.MarginTop(8))
			})
			ui.Box().Style(s.Height(18))
		}
		apiHint, tokenHint := sourceHints(src)
		box(func() {
			ui.Text("接口地址").Style(s.FontWeight(s.Semibold), s.FontSize(13), s.MarginBottom(8))
			field("接口地址", "https://...", api, false, src.Account)
			ui.Text(apiHint).Style(s.Width(s.Fill), s.FontSize(11.5), s.TextColor(dim), s.MarginTop(8))
			ui.Box().Style(s.Width(s.Fill), s.Height(1), s.Background(selected), s.Margin(18, 0))
			ui.Text("登录令牌（可选）").Style(s.FontWeight(s.Semibold), s.FontSize(13), s.MarginBottom(8))
			field("登录令牌", "", token, true, false)
			ui.Text(tokenHint).Style(s.Width(s.Fill), s.FontSize(11.5), s.TextColor(dim), s.MarginTop(8))
			ui.Text("留空使用游客模式。令牌会在本机加密保存，仅用于此源的接口请求；浏览器登录状态不会自动导入。").Style(s.Width(s.Fill), s.FontSize(11.5), s.TextColor(onlineMuted), s.MarginTop(6))
		})
		ui.Text(problem).Style(s.Width(s.Fill), s.FontSize(12), s.TextColor(onlineDanger), s.MarginTop(14))
		ui.Row().Style(s.Width(s.Fill), s.MarginTop(16), s.Gap(8), s.Align(s.Center)).Children(func() {
			v.outline("恢复默认", func() {
				api.Set(src.Default.APIBaseURL)
				token.Set("")
				problem.Set("保存后将恢复默认线路和游客模式。")
			}).Disabled(busy)
			fill()
			v.textButton("取消", "放弃更改", 50, nil, closeDialog)
			v.primary("保存", "", save).Disabled(busy)
		})
	})
}
