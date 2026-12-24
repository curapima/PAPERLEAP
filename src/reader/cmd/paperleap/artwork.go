package main

import (
	"context"
	"image"
	"math"
	"runtime"
	"sync"
	"time"

	s "github.com/egoist/mygo/style"
	"github.com/egoist/mygo/ui"
)

type vinylSize struct {
	w, h  int
	scale float64
}

func printDimensions(size ui.Size, dpi float32) vinylSize {
	const limit = 3840 * 2160
	w, h := float64(size.Width), float64(size.Height)
	if w <= 0 || h <= 0 {
		return vinylSize{}
	}
	scale := min(float64(dpi), math.Sqrt(limit/(w*h)), 8192/max(w, h))
	width := max(1, int(math.RoundToEven(w*scale)))
	height := min(max(1, int(math.RoundToEven(h*scale))), limit/width)
	return vinylSize{width, height, scale}
}

func (v *viewer) libraryBackdrop() {
	l := &v.local
	window := ui.Current()
	ui.Watch(func() vinylSize { return printDimensions(window.Size().Get(), window.Scale().Get()) }, func(size, _ vinylSize) {
		l.printSize = size
		if l.requested != nil {
			v.artwork(l.requested, 140*time.Millisecond)
		}
	})
	ui.OnCleanup(func() {
		if l.hover != nil {
			l.hover.Stop()
		}
		if l.cancelPrint != nil {
			l.cancelPrint()
		}
		l.pinned = false
		l.requested = nil
		l.backdrop.Set(nil)
	})
	ui.Box().Style(s.Position(s.Absolute), s.Top(0), s.Left(0), s.Bottom(0), s.Right(0), s.Background(s.Hex("#f8f8f8"))).Children(func() {
		ui.DynamicOn(l.backdrop.Get, func(cover *ui.Bitmap) {
			if cover == nil {
				return
			}
			ui.Image(cover).Fit(ui.FillBox).Style(s.Position(s.Absolute), s.Top(0), s.Bottom(0), s.Left(0), s.Right(0),
				ui.Animate(&ui.Transition{Opacity: true, Animation: ui.Animation{Duration: 340 * time.Millisecond}}),
				s.Enter(s.Opacity(0)), s.Exit(s.Opacity(0)))
		})
	})
}

// Keep the previous print while the new directory's covers are still decoding.
func (v *viewer) beginCoverView() {
	l := &v.local
	l.pinned = false
	if l.hover != nil {
		l.hover.Stop()
	}
	v.artwork(nil, 450*time.Millisecond)
}

func (v *viewer) coverBox(c card, width, height int, initial bool) {
	size := s.Width(s.Fill)
	if width != 0 {
		size = s.Width(width)
	}
	bitmap := ui.NewSignal[*ui.Bitmap](nil)
	hover := c.hover
	if hover == nil {
		hover = ui.NewSignal(false)
	}
	preview := func() bool { return hover.Get() || (c.focused != nil && c.focused()) }
	var cover *image.RGBA
	ctx, cancel := context.WithCancel(v.ctx)
	ui.OnCleanup(cancel)
	ui.Watch(preview, func(on, _ bool) {
		if on && cover != nil {
			v.previewCover(ctx, cover, preview)
		}
	})
	box := ui.Box().Style(size, s.Height(height), s.Radius(6), s.NoShrink(true), s.Shadow(s.BoxShadow{Y: 3, Blur: 5, Color: s.Hex("#00000041")}))
	if c.hover == nil {
		box.OnHover(hover.Set)
	}
	box.Children(func() {
		right, fill, border := 0, s.Hex("#eeeeee"), s.Hex("#00000016")
		if c.item.Folder {
			right, fill, border = 12, s.Hex("#fafafa"), s.Hex("#e4e4e4")
			for i, stroke := range []string{"#dcdcdc", "#e2e2e2"} {
				inset := 8 - 4*i
				ui.Box().Style(s.Position(s.Absolute), s.Top(inset), s.Bottom(inset), s.Left(inset*3/2), s.Right(12-inset*3/2), s.Background(chrome), s.Radius(6), s.BorderWidth(1), s.BorderColor(s.Hex(stroke)))
			}
		} else if c.source == "" {
			fill = s.Hex("#f4f4f4")
		}
		ui.Box().Style(s.Position(s.Absolute), s.Top(0), s.Bottom(0), s.Left(0), s.Right(right), s.Background(fill), s.BorderWidth(1), s.BorderColor(border), s.Align(s.Center), s.Justify(s.Center), s.Overflow(s.Clip), s.Radius(6)).Children(func() {
			ui.Show(func() bool { return bitmap.Get() != nil }, func() {
				ui.Image(bitmap.Peek()).Fit(ui.Cover).Style(s.Width(s.Fill), s.Height(s.Fill), ui.Animate(&ui.Transition{Pose: true, Animation: ui.Animation{Duration: 280 * time.Millisecond}}),
					s.Dynamic(func() s.Attr {
						if hover.Get() && !c.item.Folder {
							return s.Scale(1.04)
						}
						return s.Scale(1)
					}))
			}, func() { glyph("Book", 30, s.Hex("#c9c9c9")) })
			if c.item.Folder {
				return
			}
			if c.source != "" || c.last {
				label, bg, fg, pad := c.source, s.Hex("#ffffffef"), ink, 10
				if c.last {
					label, bg, fg, pad = "上次阅读", s.Hex("#161616e6"), paper, 8
				}
				ui.Box().Style(s.Position(s.Absolute), s.Top(pad), s.Left(pad), s.Background(bg), s.Padding(3, 7), s.Radius(5)).Children(func() {
					ui.Text(label).Style(s.FontSize(10), s.TextColor(fg), s.FontWeight(s.Medium))
				})
			}
			if c.item.Path != "" && c.source == "" {
				for i, alpha := range []string{"21", "1b", "15", "0f", "08", "03"} {
					ui.Box().Style(s.Position(s.Absolute), s.Top(0), s.Bottom(0), s.Left(i), s.Width(1), s.Background(s.Hex("#000000"+alpha)))
				}
				ui.Box().Style(s.Position(s.Absolute), s.Top(0), s.Bottom(0), s.Left(6), s.Width(1), s.Background(s.Hex("#ffffff0d")))
			}
			if c.percent > 0 {
				ui.Box().Style(s.Position(s.Absolute), s.Bottom(0), s.Left(0), s.Right(0), s.Height(5), s.Padding(1, 0), s.Background(s.Hex("#ffffffd9"))).Children(func() {
					ui.Box().Style(s.Height(3), s.Width(s.Percent(float32(c.percent))), s.Background(mint))
				})
			}
		})
	})
	if c.cover == nil {
		return
	}
	v.work.Go(func() {
		select {
		case <-ctx.Done():
			return
		case v.covers <- struct{}{}:
		}
		defer func() { <-v.covers }()
		img := c.cover(ctx)
		if img == nil || ctx.Err() != nil {
			return
		}
		b := ui.NewBitmap(img)
		v.post(func() {
			if ctx.Err() != nil {
				return
			}
			bitmap.Set(b)
			cover = img
			if !v.local.pinned && (initial || v.local.requested == nil) {
				if initial {
					v.local.pinned = true
				}
				v.artwork(img, 0)
			}
			if preview() {
				v.previewCover(ctx, img, preview)
			}
		})
	})
}

func (v *viewer) previewCover(ctx context.Context, cover *image.RGBA, over func() bool) {
	l := &v.local
	if l.hover != nil {
		l.hover.Stop()
	}
	l.hover = time.AfterFunc(150*time.Millisecond, func() {
		v.post(func() {
			if ctx.Err() == nil && over() {
				l.pinned = true
				if cover != l.requested {
					v.artwork(cover, 0)
				}
			}
		})
	})
}

// Resize bursts and fast pointer movement supersede pending print jobs.
func (v *viewer) artwork(cover *image.RGBA, delay time.Duration) {
	l := &v.local
	if l.cancelPrint != nil {
		l.cancelPrint()
	}
	l.requested = cover
	size := l.printSize
	if size.w == 0 || size.h == 0 || (cover == nil && l.backdrop.Peek() == nil) {
		return
	}
	ctx, cancel := context.WithCancel(v.ctx)
	l.cancelPrint = cancel
	v.work.Go(func() {
		if delay > 0 {
			select {
			case <-ctx.Done():
				return
			case <-time.After(delay):
			}
		}
		var b *ui.Bitmap
		if cover != nil {
			img := vinyl(ctx, cover, size)
			if img == nil || ctx.Err() != nil {
				return
			}
			b = ui.NewBitmap(img)
		}
		v.post(func() {
			if ctx.Err() == nil {
				l.backdrop.Set(b)
			}
		})
	})
}

// Both layers sample the same crop, with pixel centres aligned at every DPI.
type printSample struct{ start, end, weight int }

func sampleAt(x float64, n, stride int) printSample {
	x = min(float64(n-1), max(0, x))
	first := int(x)
	return printSample{first * stride, min(n-1, first+1) * stride, int((x - float64(first)) * 256)}
}

func interpolate(p []byte, y, x printSample, ch int) int {
	a, b := x.start+ch, x.end+ch
	upper := int(p[y.start+a])*(256-x.weight) + int(p[y.start+b])*x.weight
	lower := int(p[y.end+a])*(256-x.weight) + int(p[y.end+b])*x.weight
	return (upper*(256-y.weight) + lower*y.weight) >> 16
}

// The row already contains an 8-bit fractional weight from vertical sampling.
func (x printSample) tintAt(row []int, ch int) int {
	return (row[x.start+ch]*(256-x.weight) + row[x.end+ch]*x.weight) >> 16
}

const acrylicWhite = 250

// Diffuse the cover colour over about 12 DIP inside the acrylic. Filtering a
// thumbnail keeps the surface grooves sharp and avoids a window-sized blur pass.
// The fourth byte controls transmission. Keep broad shadows light enough for
// captions while letting saturated colours and fine dark details through.
func acrylicTint(pixels []byte, w, h, step int) ([]byte, int, int) {
	tw, th := (w+step-1)/step, (h+step-1)/step
	tint := make([]byte, 0, 4*tw*th)
	for y := 0; y < h; y += step {
		bottom := min(y+step, h)
		for x := 0; x < w; x += step {
			right := min(x+step, w)
			var r, g, b int
			for j := y; j < bottom; j++ {
				line := pixels[4*(j*w+x) : 4*(j*w+right)]
				for len(line) >= 4 {
					r += int(line[0])
					g += int(line[1])
					b += int(line[2])
					line = line[4:]
				}
			}
			n := (bottom - y) * (right - x)
			// Ramp from 38% for black to full strength at half brightness.
			transmission := min(255, 98+max(r, g, b)*157/(128*n))
			tint = append(tint, byte(r/n), byte(g/n), byte(b/n), byte(transmission))
		}
	}
	return tint, tw, th
}

// A stationary satin grain, shared by all channels and all covers.
func acrylicGrain(x, y int) float64 {
	n := uint32(x)*0x9e3779b1 + uint32(y)*0x85ebca77
	n = (n ^ (n >> 16)) * 0x7feb352d
	return float64(n>>24)/64 - 2
}

func vinyl(ctx context.Context, cover *image.RGBA, size vinylSize) *image.RGBA {
	w, h := size.w, size.h
	b := cover.Bounds()
	sw := min(512, b.Dx())
	sh := min(2*sw, b.Dy())
	if sw < 1 || sh < 1 || w < 1 || h < 1 || ctx.Err() != nil {
		return nil
	}
	origin := b.Min.Add(image.Pt((b.Dx()-sw)/2, (b.Dy()-sh)/5))
	// The fourth channel holds the original cover's groove density.
	scratch := make([]byte, sw*sh*4)
	for y := range sh {
		pos := cover.PixOffset(origin.X, origin.Y+y)
		for x := range sw {
			src := cover.Pix[pos+4*x : pos+4*x+4]
			dst := scratch[4*(y*sw+x):][:4]
			alpha := int(src[3])
			luma := (77*int(src[0]) + 150*int(src[1]) + 29*int(src[2]) + 128) >> 8
			dst[3] = byte(max(0, alpha-luma))
			for ch := range 3 {
				dst[ch] = byte(int(src[ch]) + (acrylicWhite*(255-alpha)+127)/255)
			}
		}
	}
	ratio := min(float64(sw)/float64(w), float64(sh)/float64(h))
	left := (float64(sw) - float64(w)*ratio) / 2
	top := (float64(sh) - float64(h)*ratio) * .15
	cx, cy := float64(w)*.375, float64(h)*1.375
	scale := max(1, size.scale)
	pitch := 4.4 * scale
	step := max(1, int(math.Round(12*ratio*scale)))
	tint, tw, th := acrylicTint(scratch, sw, sh, step)
	columns := make([]printSample, w)
	tintColumns := make([]printSample, w)
	fade := make([]float64, w)
	for x := range w {
		u := left + (float64(x)+.5)*ratio
		columns[x] = sampleAt(u-.5, sw, 4)
		tintColumns[x] = sampleAt(u/float64(step)-.5, tw, 4)
		t := (float64(x) + .5) / float64(w)
		// Keep the left margin lighter under the navigation labels.
		fade[x] = min(1, .55+t)
	}
	out := image.NewRGBA(image.Rect(0, 0, w, h))
	var group sync.WaitGroup
	workers := min(runtime.GOMAXPROCS(0), 12, max(1, w*h/131072))
	for worker := range workers {
		group.Go(func() {
			// Interpolate vertically once per tint cell, not per output pixel.
			tintLine := make([]int, tw*4)
			for y := worker * h / workers; y < (worker+1)*h/workers; y++ {
				if ctx.Err() != nil {
					return
				}
				v := top + (float64(y)+.5)*ratio
				row := sampleAt(v-.5, sh, 4*sw)
				tintRow := sampleAt(v/float64(step)-.5, th, tw*4)
				for i := range tintLine {
					tintLine[i] = int(tint[tintRow.start+i])*(256-tintRow.weight) + int(tint[tintRow.end+i])*tintRow.weight
				}
				dy := float64(y) - cy
				t := (float64(y) + .5) / float64(h)
				vertical := .68 + .32*min(1, t/.25)
				reflection := (.15 + .24*t) * float64(w)
				slope := 5 / float64(w)
				line := out.Pix[y*out.Stride:][:w*4]
				for x, col := range columns {
					p := line[4*x:][:4]
					p[3] = 255
					// A broad diagonal reflection through the milky backing.
					d := (float64(x) - reflection) * slope
					glow := max(0, 1-d*d)
					base := acrylicWhite + acrylicGrain(x, y) + 2*glow
					tc := tintColumns[x]
					transmission := float64(tc.tintAt(tintLine, 3)) / 255
					strength := vertical * fade[x] * (1 - .16*glow*glow) * transmission
					for ch := range 3 {
						diffuse := float64(tc.tintAt(tintLine, ch))
						p[ch] = byte(base + (diffuse-base)*(.23*strength) + .5)
					}
					dx := float64(x) - cx
					turns := math.Sqrt(dx*dx+dy*dy) / pitch
					distance := math.Abs(turns-math.RoundToEven(turns)) * pitch
					// Even the darkest possible stroke cannot reach this pixel.
					if distance > scale*1.19+.5 {
						continue
					}
					tone := interpolate(scratch, row, col, 3)
					if tone <= 8 {
						continue
					}
					half := scale * (.9 + float64(tone)*.29/255)
					coverage := min(1, max(0, half+.5-distance))
					if coverage == 0 {
						continue
					}
					opacity := coverage * .72 * strength
					for ch := range 3 {
						color := float64(interpolate(scratch, row, col, ch))
						back := float64(p[ch])
						p[ch] = byte(back + (color-back)*opacity + .5)
					}
				}
			}
		})
	}
	group.Wait()
	if ctx.Err() != nil {
		return nil
	}
	return out
}
