package main

import (
	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"
)

func (v *viewer) shortcuts() {
	closePanel := func() { v.dialog.Set("") }
	ui.Shortcut(0, ui.KeyF1, closePanel)
	ui.Shortcut(0, ui.KeySlash, closePanel)
	ui.Shortcut(ui.Shift, ui.KeySlash, closePanel)
	ui.Row().Style(s.Width(s.Fill), s.Align(s.Center), s.Margin(0, 0, 18, 0)).Children(func() {
		ui.Column().Style(s.Gap(4)).Children(func() {
			ui.Text("快捷键与手势").Style(s.FontSize(19), s.FontWeight(s.Semibold))
			ui.Text("在阅读界面与书库中随时高效操作").Style(s.FontSize(11.5), s.TextColor(dim))
		})
		fill()
		v.dialogCloseButton(32)
	})
	ui.ScrollView().Style(s.Width(s.Fill), s.Height(0), s.Grow(1)).Children(func() {
		ui.Row().Style(s.Width(s.Fill), s.Align(s.Start), s.Gap(26)).Children(func() {
			ui.Column().Style(s.Width(0), s.Grow(1), s.Gap(18)).Children(func() {
				shortcutSection("翻页与浏览", [][2]string{
					{"← / → · A / D", "按阅读方向翻页"},
					{"Space / PageDown", "下一页（Shift+Space 上一页）"},
					{"↑ / ↓ · W / S", "缩放时滚动，整页时翻页"},
					{"Home / End", "跳至首页 / 末页"},
					{"G / Ctrl + G", "快速跳页"},
					{"[ / ]", "上一卷（章）/ 下一卷（章）"},
					{"B", "打开 / 收起阅读目录抽屉"},
					{"鼠标拖拽", "放大后平移 / 轻扫翻页"},
				})
				shortcutSection("窗口与导航", [][2]string{
					{"F11", "进入 / 退出全屏"},
					{"Esc", "关闭面板 → 退出全屏 → 返回"},
					{"Alt + ← / 鼠标侧键", "返回上一级"},
					{"Ctrl + O", "打开本地漫画文件"},
					{"Ctrl + F", "聚焦书库 / 在线搜索框"},
					{"? / F1", "打开或关闭本说明"},
				})
			})
			ui.Column().Style(s.Width(0), s.Grow(1), s.Gap(18)).Children(func() {
				shortcutSection("视图与缩放", [][2]string{
					{"Ctrl + 滚轮", "以鼠标为中心无级缩放"},
					{"+ / -", "放大 / 缩小"},
					{"0 / Ctrl + 0", "重置缩放至 100%"},
					{"F", "循环切换适配方式"},
					{"M", "切换单页 / 双页模式"},
					{"R", "切换日漫 RTL / 普通顺序"},
					{"C", "切换封面单独显示"},
					{"H", "切换漫画高清 / 原图"},
					{"E", "切换黑白增强 / 原图"},
					{"I", "切换 AI 降噪 2× / 原图"},
					{"T", "切换背景（纸白 / 暖纸 / 暗夜）"},
					{"F5", "重试失败页面"},
				})
				shortcutSection("Xbox 手柄", [][2]string{
					{"LB / RB · 方向键", "前后翻页 / 移动焦点"},
					{"左 / 右摇杆", "平移页面 / 滚动列表"},
					{"LT / RT", "缩小 / 放大"},
					{"Menu / View", "全屏 / 全屏工具栏"},
					{"A / B / X / Y", "确认 / 返回 / 重试 / 单双页"},
				})
			})
		})
	})
}
func shortcutSection(title string, items [][2]string) {
	size := ui.Current().Size()
	rowHeight := func() float32 { return min(25, max(22, (size.Get().Height*.96-190)/17)) }
	ui.Column().Style(s.Width(s.Fill)).Children(func() {
		ui.Text(title).Style(s.FontSize(13), s.FontWeight(s.Semibold), s.Margin(0, 0, 10, 0))
		for _, item := range items {
			ui.Row().Style(s.Width(s.Fill), s.MinHeight(rowHeight), s.Align(s.Center), s.FontSize(12), s.TextColor(dim)).Children(func() {
				ui.Text(item[0]).Style(s.Width(112))
				ui.Text(item[1]).Style(s.Width(0), s.Grow(1))
			})
		}
	})
}
