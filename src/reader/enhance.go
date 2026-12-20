package reader

import (
	"context"
	"image"
)

func magnitude(x int) int { return max(x, -x) }
func validBuffer(pix []byte, stride, rowBytes, height int) bool {
	return stride >= rowBytes && len(pix) >= rowBytes && height-1 <= (len(pix)-rowBytes)/stride
}
func neutral(px []byte) bool {
	return px[3] == 255 && magnitude(int(px[0])-int(px[1])) <= 10 && magnitude(int(px[2])-int(px[1])) <= 10
}

// EnhanceMonochrome sharpens soft ink edges in place. Skip color pages and
// protect individual colored/transparent pixels even on monochrome pages.
func EnhanceMonochrome(ctx context.Context, img *image.RGBA) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	if img == nil {
		return ErrInvalid
	}
	w, h := img.Rect.Dx(), img.Rect.Dy()
	if w < 5 || h < 5 || w > MaxEnhancePixels/h {
		return nil
	}
	if !validBuffer(img.Pix, img.Stride, w*4, h) {
		return ErrInvalid
	}
	dx, dy := max(1, w/96), max(1, h/96)
	samples, colored := 0, 0
	for y := dy / 2; y < h; y += dy {
		for x := dx / 2; x < w; x += dx {
			if !neutral(img.Pix[y*img.Stride+4*x:]) {
				colored++
			}
			samples++
		}
	}
	if colored*100 > samples {
		return nil
	}
	return sharpen(ctx, img.Pix, w, h, img.Stride, 4)
}

func EnhanceGray(ctx context.Context, img *image.Gray) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	if img == nil {
		return ErrInvalid
	}
	w, h := img.Rect.Dx(), img.Rect.Dy()
	if w < 5 || h < 5 || w > MaxEnhancePixels/h {
		return nil
	}
	if !validBuffer(img.Pix, img.Stride, w, h) {
		return ErrInvalid
	}
	return sharpen(ctx, img.Pix, w, h, img.Stride, 1)
}

// Keep an unmodified rolling window. Contrast growth between two radii
// distinguishes soft strokes from hard edges and halftone patterns.
func sharpen(ctx context.Context, pix []byte, w, h, stride, step int) error {
	spacing := 1
	if min(w, h) >= 1280 {
		spacing = 2
	}
	radius := 2 * spacing
	workers := min(pixelWorkers(w*h), max(1, h/64))
	if workers == 1 {
		return sharpenBand(ctx, pix, w, h, stride, step, spacing, 0, h, nil, nil)
	}

	// Snapshot only the rows shared by neighboring bands before any writes.
	// Each worker then reads its own original rows via a rolling window.
	overlap := 2 * radius * w
	edges := make([]byte, (workers-1)*overlap)
	for i := 1; i < workers; i++ {
		y := i*h/workers - radius
		for j := range 2 * radius {
			start := (i-1)*overlap + j*w
			readInkRow(edges[start:start+w], pix[(y+j)*stride:], step)
		}
	}
	return parallelRows(ctx, h, workers, func(y0, y1 int) {
		i := (y0*workers + h - 1) / h
		var above, below []byte
		if y0 > 0 {
			above = edges[(i-1)*overlap:][:radius*w]
		}
		if y1 < h {
			below = edges[i*overlap+radius*w:][:radius*w]
		}
		_ = sharpenBand(ctx, pix, w, h, stride, step, spacing, y0, y1, above, below)
	})
}

func readInkRow(dst, src []byte, step int) {
	if step == 1 {
		copy(dst, src)
		return
	}
	for x := range dst {
		dst[x] = src[x*4+1]
	}
}

func sharpenBand(ctx context.Context, pix []byte, w, h, stride, step, spacing, y0, y1 int, above, below []byte) error {
	radius := 2 * spacing
	rows := make([]byte, (2*radius+1)*w)
	row := func(i int) []byte { start := i % (2*radius + 1) * w; return rows[start : start+w] }
	first := max(0, y0-radius)
	for y := first; y < min(h, y1+radius); y++ {
		if (y-first)%32 == 0 && ctx.Err() != nil {
			return ctx.Err()
		}
		bot := row(y)
		switch {
		case y < y0:
			copy(bot, above[(y-first)*w:])
		case y >= y1:
			copy(bot, below[(y-y1)*w:])
		default:
			readInkRow(bot, pix[y*stride:], step)
		}
		if y < first+2*radius {
			continue
		}
		top, up, mid, down := row(y-2*radius), row(y-radius-spacing), row(y-radius), row(y-spacing)
		out := pix[(y-radius)*stride:]
		for x := radius; x < w-radius; x++ {
			c, l, r, u, d := int(mid[x]), int(mid[x-spacing]), int(mid[x+spacing]), int(up[x]), int(down[x])
			nearLow, nearHigh := min(c, l, r, u, d), max(c, l, r, u, d)
			ll, rr, uu, dd := int(mid[x-radius]), int(mid[x+radius]), int(top[x]), int(bot[x])
			low, high := min(nearLow, ll, rr, uu, dd), max(nearHigh, ll, rr, uu, dd)
			growth := high - low - (nearHigh - nearLow)
			if growth <= 13 || high-low <= 40 {
				continue
			}
			dx, dy := 2*c-ll-rr, 2*c-uu-dd
			score := min(high-low, 3*growth) - min(magnitude(dx), magnitude(dy))/2 - 40
			weight := min(64, score, (100-max(c-nearLow, nearHigh-c))*2)
			if weight <= 0 {
				continue
			}
			detail := min(16*8, max(-24*8, 2*(4*c-l-r-u-d)+dx+dy))
			result := min(high, max(low, c+((detail*weight+256)>>9)))
			if result == c {
				continue
			}
			if step == 1 {
				out[x] = byte(result)
				continue
			}
			if px := out[x*4:]; neutral(px) {
				for i := range 3 {
					px[i] = byte(min(255, max(0, int(px[i])+result-c)))
				}
			}
		}
	}
	return ctx.Err()
}
