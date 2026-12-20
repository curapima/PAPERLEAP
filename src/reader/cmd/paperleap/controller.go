package main

import (
	"slices"
	"time"

	"github.com/egoist/mygo/ui"
	"paperleap/reader"
	"paperleap/reader/gamepad"
)

func (v *viewer) startGamepad() {
	hwnd := v.win.NativeHandle()
	v.work.Go(func() {
		tick := time.NewTicker(20 * time.Millisecond)
		defer tick.Stop()
		connected := false
		for {
			select {
			case <-v.ctx.Done():
				return
			case <-tick.C:
				in := v.pad.Poll(gamepad.Foreground(hwnd))
				if in.Connected == connected && len(in.Commands) == 0 && in.ScrollX == 0 && in.ScrollY == 0 {
					continue
				}
				connected = in.Connected
				v.post(func() {
					if in.Connected != v.padConnected {
						v.padConnected = in.Connected
						v.refresh()
					}
					if v.choosing || !v.win.IsFocused() {
						v.pad.Reset()
						return
					}
					if v.dialog.Peek() != "" {
						if slices.Contains(in.Commands, gamepad.Back) {
							v.back()
						} else if v.dialog.Peek() == "阅读设置" && v.settingsPad != nil {
							for _, command := range in.Commands {
								if v.settingsPad == nil || v.dialog.Peek() != "阅读设置" {
									break
								}
								v.settingsPad(command)
							}
						}
						v.pad.Reset()
						return
					}
					v.padInput(in)
				})
			}
		}
	})
}

func (v *viewer) padInput(in gamepad.Input) {
	if v.isReading() {
		if in.ScrollX != 0 || in.ScrollY != 0 {
			v.stopCoast()
			v.pan.X -= float32(in.ScrollX)
			v.pan.Y -= float32(in.ScrollY)
			v.stage.Repaint()
		}
	} else if in.ScrollY != 0 || in.ScrollX != 0 {
		// The sticks scroll independently of the D-pad selection.
		scroll := v.local.scroll
		if v.screen.Peek() == onlineScreen {
			scroll = v.online.scroll
			if d := v.online.detail; d != nil {
				scroll = d.scroll
			}
		}
		if scroll != nil {
			scroll.ScrollTo(scroll.X()+float32(in.ScrollX), scroll.Y()+float32(in.ScrollY))
		}
	}
	for _, cmd := range in.Commands {
		if cmd == gamepad.Back {
			v.back()
			return
		}
		if !v.isReading() {
			var dx, dy int
			var key ui.Key
			switch cmd {
			case gamepad.Left, gamepad.Previous:
				dx, key = -1, ui.KeyLeft
			case gamepad.Right, gamepad.Next:
				dx, key = 1, ui.KeyRight
			case gamepad.Up:
				dy, key = -1, ui.KeyUp
			case gamepad.Down:
				dy, key = 1, ui.KeyDown
			case gamepad.Confirm:
				key = ui.KeyEnter
			default:
				continue
			}
			if v.screen.Peek() == onlineScreen {
				v.onlinePad(dx, dy, cmd == gamepad.Confirm)
			} else {
				v.libraryKey(key)
			}
			continue
		}
		switch cmd {
		case gamepad.Left, gamepad.Right:
			v.direction(cmd == gamepad.Left)
		case gamepad.Up:
			v.panVertical(-100)
		case gamepad.Down:
			v.panVertical(100)
		case gamepad.Previous, gamepad.Next, gamepad.Confirm:
			v.step(cmd == gamepad.Previous)
		case gamepad.Retry:
			v.retry()
		case gamepad.FullScreen:
			v.toggleFull()
		case gamepad.Toolbar:
			if v.full.Peek() {
				v.toolbar.Set(!v.toolbar.Peek())
			}
		case gamepad.ZoomIn:
			v.zoomAt(1.08, 0, 0)
		case gamepad.ZoomOut:
			v.zoomAt(1/1.08, 0, 0)
		case gamepad.ReaderMode:
			v.order(func(o *reader.ReadingOrder) { o.Double = !o.Double })
		}
	}
}
