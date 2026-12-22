package reader

import (
	"context"
	"encoding/binary"
	"image"
	"math"
	"runtime"
	"sync"

	"golang.org/x/image/draw"
)

type scaleTap struct {
	i0, i1 int
	w1     uint64 // 0..256
}

func makeScaleTaps(dstStart, dstLen, targetStart, targetLen, srcLen int) []scaleTap {
	taps := make([]scaleTap, dstLen)
	scale := float64(srcLen) / float64(targetLen)
	maxIdx := srcLen - 1
	for i := range dstLen {
		u := (float64(dstStart+i-targetStart)+0.5)*scale - 0.5
		if u <= 0 {
			taps[i] = scaleTap{0, 0, 0}
			continue
		}
		if u >= float64(maxIdx) {
			taps[i] = scaleTap{maxIdx, maxIdx, 0}
			continue
		}
		i0 := int(math.Floor(u))
		w1 := uint64(math.Round((u - float64(i0)) * 256))
		if w1 == 256 {
			taps[i] = scaleTap{i0 + 1, i0 + 1, 0}
		} else {
			taps[i] = scaleTap{i0, i0 + 1, w1}
		}
	}
	return taps
}

func pixelWorkers(pixels int) int {
	if pixels < 131_072 {
		return 1
	}
	return min(runtime.GOMAXPROCS(0), 12, max(1, pixels/131_072))
}

func parallelRows(ctx context.Context, height, workers int, fn func(y0, y1 int)) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	if workers <= 1 || height < 32 {
		fn(0, height)
		return ctx.Err()
	}
	workers = min(workers, height)
	var wg sync.WaitGroup
	for w := range workers - 1 {
		y0 := w * height / workers
		y1 := (w + 1) * height / workers
		wg.Go(func() {
			fn(y0, y1)
		})
	}
	fn((workers-1)*height/workers, height)
	wg.Wait()
	return ctx.Err()
}

// Keep R/B and G/A in separate halves. Each channel has a 16-bit
// lane, enough for a weighted sum of 255*256 plus the rounding bias.
func unpackRGBA(px uint32) uint64 {
	return uint64(px&0x00ff00ff) | uint64(px&0xff00ff00)<<24
}

func packRGBA(v uint64) uint32 {
	return uint32(v)&0x00ff00ff | uint32(v>>24)&0xff00ff00
}

func unpackNRGBA(px uint32) uint64 {
	a := px >> 24
	if a == 255 {
		return unpackRGBA(px)
	}
	if a == 0 {
		return 0
	}
	r := ((px&0xff)*a + 127) / 255
	g := (((px>>8)&0xff)*a + 127) / 255
	b := (((px>>16)&0xff)*a + 127) / 255
	return uint64(r) | uint64(b)<<16 | uint64(g)<<32 | uint64(a)<<48
}

func ycbcrToPackedRGBA(yy, cb, cr byte) uint64 {
	yy1 := int32(yy) * 0x10101
	cb1 := int32(cb) - 128
	cr1 := int32(cr) - 128
	r := (yy1 + 91881*cr1) >> 16
	if uint32(r) > 255 {
		if r < 0 {
			r = 0
		} else {
			r = 255
		}
	}
	g := (yy1 - 22554*cb1 - 46802*cr1) >> 16
	if uint32(g) > 255 {
		if g < 0 {
			g = 0
		} else {
			g = 255
		}
	}
	b := (yy1 + 116130*cb1) >> 16
	if uint32(b) > 255 {
		if b < 0 {
			b = 0
		} else {
			b = 255
		}
	}
	return uint64(r) | uint64(b)<<16 | uint64(g)<<32 | uint64(255)<<48
}

const swarRound8 = 0x0080_0080_0080_0080

func scaleImage(ctx context.Context, dst *image.RGBA, target image.Rectangle, src image.Image) error {
	dr := dst.Rect.Intersect(target)
	sb := src.Bounds()
	if dr.Empty() || sb.Empty() || target.Empty() || ctx.Err() != nil {
		return ctx.Err()
	}
	// A very thin intermediate reduction can still have millions of
	// samples on one axis. Do not allocate a per-sample table for it.
	if dr.Dx() > maxVirtual || dr.Dy() > maxVirtual {
		return scaleImageFallback(ctx, dst, target, src)
	}
	switch s := src.(type) {
	case *image.RGBA:
		if target.Size() == sb.Size() && dr == dst.Rect {
			return copyToRGBA(ctx, dst, s, sb.Min.Add(dr.Min.Sub(target.Min)))
		}
		return scaleToRGBA(ctx, dst, dr, target, sb.Dx(), sb.Dy(), func(sy int, taps []scaleTap, out []uint64) {
			row := s.Pix[sy*s.Stride:]
			for x, t := range taps {
				v0 := unpackRGBA(binary.LittleEndian.Uint32(row[t.i0*4:]))
				if t.w1 == 0 {
					out[x] = v0
					continue
				}
				v1 := unpackRGBA(binary.LittleEndian.Uint32(row[t.i1*4:]))
				out[x] = ((v0*(256-t.w1) + v1*t.w1 + swarRound8) >> 8) & 0x00ff_00ff_00ff_00ff
			}
		})
	case *image.NRGBA:
		return scaleToRGBA(ctx, dst, dr, target, sb.Dx(), sb.Dy(), func(sy int, taps []scaleTap, out []uint64) {
			row := s.Pix[sy*s.Stride:]
			for x, t := range taps {
				v0 := unpackNRGBA(binary.LittleEndian.Uint32(row[t.i0*4:]))
				if t.w1 == 0 {
					out[x] = v0
					continue
				}
				v1 := unpackNRGBA(binary.LittleEndian.Uint32(row[t.i1*4:]))
				out[x] = ((v0*(256-t.w1) + v1*t.w1 + swarRound8) >> 8) & 0x00ff_00ff_00ff_00ff
			}
		})
	case *image.Gray:
		if target.Size() == sb.Size() && dr == dst.Rect {
			return copyToRGBA(ctx, dst, s, sb.Min.Add(dr.Min.Sub(target.Min)))
		}
		return scaleGrayPixels(ctx, dst.Pix[dst.PixOffset(dr.Min.X, dr.Min.Y):], dst.Stride, true, dr, target, s)
	case *image.YCbCr:
		return scaleYCbCrToRGBA(ctx, dst, dr, target, s)
	default:
		return scaleImageFallback(ctx, dst, target, src)
	}
}

func scaleImageFallback(ctx context.Context, dst *image.RGBA, target image.Rectangle, src image.Image) error {
	rows := max(1, 512*1024/max(1, dst.Rect.Dx()))
	for y := dst.Rect.Min.Y; y < dst.Rect.Max.Y; y += rows {
		if err := ctx.Err(); err != nil {
			return err
		}
		strip := dst.SubImage(image.Rect(dst.Rect.Min.X, y, dst.Rect.Max.X, min(dst.Rect.Max.Y, y+rows))).(*image.RGBA)
		draw.ApproxBiLinear.Scale(strip, target, src, src.Bounds(), draw.Src, nil)
	}
	return nil
}

func scaleToRGBA(ctx context.Context, dst *image.RGBA, dr, target image.Rectangle, sw, sh int, sampleRow func(sy int, taps []scaleTap, out []uint64)) error {
	w, h := dr.Dx(), dr.Dy()
	xTaps := makeScaleTaps(dr.Min.X, w, target.Min.X, target.Dx(), sw)
	yTaps := makeScaleTaps(dr.Min.Y, h, target.Min.Y, target.Dy(), sh)
	workers := pixelWorkers(w * h)
	return parallelRows(ctx, h, workers, func(y0, y1 int) {
		rows := make([]uint64, 2*w)
		buf0, buf1 := rows[:w], rows[w:]
		row0, row1 := -1, -1
		for y := y0; y < y1; y++ {
			if (y-y0)&63 == 0 && ctx.Err() != nil {
				return
			}
			yt := yTaps[y]
			if yt.i0 != row0 {
				if yt.i0 == row1 {
					buf0, buf1 = buf1, buf0
					row0, row1 = row1, row0
				} else {
					sampleRow(yt.i0, xTaps, buf0)
					row0 = yt.i0
				}
			}
			out := dst.Pix[(dr.Min.Y+y-dst.Rect.Min.Y)*dst.Stride+(dr.Min.X-dst.Rect.Min.X)*4:]
			if yt.w1 == 0 {
				for x, v := range buf0 {
					binary.LittleEndian.PutUint32(out[x*4:], packRGBA(v))
				}
				continue
			}
			if yt.i1 != row1 {
				sampleRow(yt.i1, xTaps, buf1)
				row1 = yt.i1
			}
			wy1 := yt.w1
			wy0 := 256 - wy1
			for x := range w {
				v := ((buf0[x]*wy0 + buf1[x]*wy1 + swarRound8) >> 8) & 0x00ff_00ff_00ff_00ff
				binary.LittleEndian.PutUint32(out[x*4:], packRGBA(v))
			}
		}
	})
}

func scaleGray(ctx context.Context, dst, src *image.Gray) error {
	return scaleGrayPixels(ctx, dst.Pix, dst.Stride, false, dst.Rect, dst.Rect, src)
}

// Below native page size each display pixel spans more than two HD samples.
// Average the entire footprint so a repeating pattern of opposite corrections
// can't alias into a uniform light or dark patch. Integer overlap weights sum
// to sw*sh, preserving the neutral value 128 with a single rounding step.
func reduceHDCorrection(ctx context.Context, dst, src *image.Gray) error {
	sw, sh := src.Rect.Dx(), src.Rect.Dy()
	w, h := dst.Rect.Dx(), dst.Rect.Dy()
	// FitsAI caps the 2x map at 2^24 samples, so even 255*area plus
	// the rounding bias fits in uint32.
	area := uint32(sw * sh)
	// sw > 2*w, so the two boundary columns are always distinct.
	type span struct {
		first, last int
		left, right uint32
	}
	spans := make([]span, w)
	for x := range spans {
		left, right := x*sw, (x+1)*sw
		first, last := left/w, (right-1)/w
		spans[x] = span{first, last, uint32((first+1)*w - left), uint32(right - last*w)}
	}
	return parallelRows(ctx, h, pixelWorkers(w*h), func(y0, y1 int) {
		cols := make([]uint32, sw)
		for y := y0; y < y1; y++ {
			clear(cols)
			top, bottom := y*sh, (y+1)*sh
			for sy := top / h; sy*h < bottom; sy++ {
				if sy&63 == 0 && ctx.Err() != nil {
					return
				}
				weight := uint32(min(bottom, (sy+1)*h) - max(top, sy*h))
				for x, v := range src.Pix[sy*src.Stride:][:sw] {
					cols[x] += uint32(v) * weight
				}
			}
			row := dst.Pix[y*dst.Stride:][:w]
			for x, s := range spans {
				sum := cols[s.first]*s.left + cols[s.last]*s.right
				for sx := s.first + 1; sx < s.last; sx++ {
					sum += cols[sx] * uint32(w)
				}
				row[x] = byte((sum + area/2) / area)
			}
		}
	})
}

// Interpolate luminance once, writing either Gray8 or opaque RGBA directly.
func scaleGrayPixels(ctx context.Context, pixels []byte, stride int, rgba bool, dr, target image.Rectangle, src *image.Gray) error {
	sb := src.Bounds()
	w, h := dr.Dx(), dr.Dy()
	xTaps := makeScaleTaps(dr.Min.X, w, target.Min.X, target.Dx(), sb.Dx())
	yTaps := makeScaleTaps(dr.Min.Y, h, target.Min.Y, target.Dy(), sb.Dy())
	workers := pixelWorkers(w * h)
	sample := func(sy int, out []uint32) {
		row := src.Pix[sy*src.Stride:]
		for x, t := range xTaps {
			v0 := uint32(row[t.i0])
			if t.w1 == 0 {
				out[x] = v0 << 8
				continue
			}
			v1 := uint32(row[t.i1])
			out[x] = v0*uint32(256-t.w1) + v1*uint32(t.w1)
		}
	}
	return parallelRows(ctx, h, workers, func(y0, y1 int) {
		rows := make([]uint32, 2*w)
		buf0, buf1 := rows[:w], rows[w:]
		row0, row1 := -1, -1
		for y := y0; y < y1; y++ {
			if (y-y0)&63 == 0 && ctx.Err() != nil {
				return
			}
			yt := yTaps[y]
			if yt.i0 != row0 {
				if yt.i0 == row1 {
					buf0, buf1 = buf1, buf0
					row0, row1 = row1, row0
				} else {
					sample(yt.i0, buf0)
					row0 = yt.i0
				}
			}
			out := pixels[y*stride:]
			if yt.i1 != row1 {
				sample(yt.i1, buf1)
				row1 = yt.i1
			}
			wy1 := uint32(yt.w1)
			wy0 := 256 - wy1
			if rgba {
				for x := range w {
					v := (buf0[x]*wy0 + buf1[x]*wy1 + 32768) >> 16
					binary.LittleEndian.PutUint32(out[x*4:], v*0x00010101|0xff000000)
				}
			} else {
				for x := range w {
					out[x] = byte((buf0[x]*wy0 + buf1[x]*wy1 + 32768) >> 16)
				}
			}
		}
	})
}

func scaleYCbCrToRGBA(ctx context.Context, dst *image.RGBA, dr, target image.Rectangle, src *image.YCbCr) error {
	sb := src.Bounds()
	sw, sh := sb.Dx(), sb.Dy()
	// Precompute chroma X lookup only for common subsample ratios; fall back for exotic ratios.
	var xShift, yShift uint
	switch src.SubsampleRatio {
	case image.YCbCrSubsampleRatio444:
		xShift, yShift = 0, 0
	case image.YCbCrSubsampleRatio422:
		xShift, yShift = 1, 0
	case image.YCbCrSubsampleRatio420:
		xShift, yShift = 1, 1
	case image.YCbCrSubsampleRatio440:
		xShift, yShift = 0, 1
	default:
		return scaleImageFallback(ctx, dst, target, src)
	}
	minX, minY := sb.Min.X, sb.Min.Y
	return scaleToRGBA(ctx, dst, dr, target, sw, sh, func(sy int, taps []scaleTap, out []uint64) {
		yPos := minY + sy
		yOff := (yPos - src.Rect.Min.Y) * src.YStride
		cOff := (yPos>>yShift - src.Rect.Min.Y>>yShift) * src.CStride
		yRow := src.Y[yOff:]
		cbRow := src.Cb[cOff:]
		crRow := src.Cr[cOff:]
		baseCX := src.Rect.Min.X >> xShift
		for x, t := range taps {
			x0 := minX + t.i0
			ci0 := (x0 >> xShift) - baseCX
			v0 := ycbcrToPackedRGBA(yRow[x0-src.Rect.Min.X], cbRow[ci0], crRow[ci0])
			if t.w1 == 0 {
				out[x] = v0
				continue
			}
			x1 := minX + t.i1
			ci1 := (x1 >> xShift) - baseCX
			v1 := ycbcrToPackedRGBA(yRow[x1-src.Rect.Min.X], cbRow[ci1], crRow[ci1])
			out[x] = ((v0*(256-t.w1) + v1*t.w1 + swarRound8) >> 8) & 0x00ff_00ff_00ff_00ff
		}
	})
}

// copyToRGBA converts src (origin offset srcMin) into dst without scaling.
func copyToRGBA(ctx context.Context, dst *image.RGBA, src image.Image, srcMin image.Point) error {
	w, h := dst.Rect.Dx(), dst.Rect.Dy()
	workers := pixelWorkers(w * h)
	switch s := src.(type) {
	case *image.RGBA:
		return parallelRows(ctx, h, workers, func(y0, y1 int) {
			rowBytes := w * 4
			for y := y0; y < y1; y++ {
				if (y-y0)&63 == 0 && ctx.Err() != nil {
					return
				}
				sp := s.PixOffset(srcMin.X, srcMin.Y+y)
				dp := y * dst.Stride
				copy(dst.Pix[dp:dp+rowBytes], s.Pix[sp:sp+rowBytes])
			}
		})
	case *image.Gray:
		return parallelRows(ctx, h, workers, func(y0, y1 int) {
			for y := y0; y < y1; y++ {
				if (y-y0)&63 == 0 && ctx.Err() != nil {
					return
				}
				sp := s.PixOffset(srcMin.X, srcMin.Y+y)
				sRow := s.Pix[sp : sp+w]
				dRow := dst.Pix[y*dst.Stride : y*dst.Stride+w*4]
				for x, v := range sRow {
					binary.LittleEndian.PutUint32(dRow[x*4:], uint32(v)*0x00010101|0xff000000)
				}
			}
		})
	case *image.NRGBA:
		return parallelRows(ctx, h, workers, func(y0, y1 int) {
			for y := y0; y < y1; y++ {
				if (y-y0)&63 == 0 && ctx.Err() != nil {
					return
				}
				sp := s.PixOffset(srcMin.X, srcMin.Y+y)
				sRow := s.Pix[sp : sp+w*4]
				dRow := dst.Pix[y*dst.Stride : y*dst.Stride+w*4]
				for x := range w {
					px := binary.LittleEndian.Uint32(sRow[x*4:])
					a := px >> 24
					if a == 255 {
						binary.LittleEndian.PutUint32(dRow[x*4:], px)
					} else if a == 0 {
						binary.LittleEndian.PutUint32(dRow[x*4:], 0)
					} else {
						r := ((px&0xff)*a + 127) / 255
						g := (((px>>8)&0xff)*a + 127) / 255
						b := (((px>>16)&0xff)*a + 127) / 255
						binary.LittleEndian.PutUint32(dRow[x*4:], r|g<<8|b<<16|a<<24)
					}
				}
			}
		})
	case *image.YCbCr:
		var xShift, yShift uint
		switch s.SubsampleRatio {
		case image.YCbCrSubsampleRatio444:
			xShift, yShift = 0, 0
		case image.YCbCrSubsampleRatio422:
			xShift, yShift = 1, 0
		case image.YCbCrSubsampleRatio420:
			xShift, yShift = 1, 1
		case image.YCbCrSubsampleRatio440:
			xShift, yShift = 0, 1
		default:
			draw.Draw(dst, dst.Bounds(), src, srcMin, draw.Src)
			return ctx.Err()
		}
		baseCX := s.Rect.Min.X >> xShift
		return parallelRows(ctx, h, workers, func(y0, y1 int) {
			for y := y0; y < y1; y++ {
				if (y-y0)&63 == 0 && ctx.Err() != nil {
					return
				}
				sy := srcMin.Y + y
				yRow := s.Y[(sy-s.Rect.Min.Y)*s.YStride:]
				cOff := (sy>>yShift - s.Rect.Min.Y>>yShift) * s.CStride
				cbRow := s.Cb[cOff:]
				crRow := s.Cr[cOff:]
				dRow := dst.Pix[y*dst.Stride : y*dst.Stride+w*4]
				for x := range w {
					sx := srcMin.X + x
					ci := (sx >> xShift) - baseCX
					v := ycbcrToPackedRGBA(yRow[sx-s.Rect.Min.X], cbRow[ci], crRow[ci])
					binary.LittleEndian.PutUint32(dRow[x*4:], packRGBA(v))
				}
			}
		})
	default:
		draw.Draw(dst, dst.Bounds(), src, srcMin, draw.Src)
		return ctx.Err()
	}
}

// halveImage reduces src by 2x using a parallel 2x2 box filter in SWAR 64-bit
// lanes when src is already RGBA, falling back to scaleImage for other types.
func halveImage(ctx context.Context, src image.Image) (*image.RGBA, error) {
	sb := src.Bounds()
	sw, sh := sb.Dx(), sb.Dy()
	dw, dh := (sw+1)/2, (sh+1)/2
	half := image.NewRGBA(image.Rect(0, 0, dw, dh))
	rgba, ok := src.(*image.RGBA)
	if !ok || sw&1 != 0 || sh&1 != 0 || sb.Min != (image.Point{}) {
		if err := scaleImage(ctx, half, half.Bounds(), src); err != nil {
			return nil, err
		}
		return half, nil
	}
	const swarRound2 = 0x0002_0002_0002_0002
	workers := pixelWorkers(dw * dh)
	err := parallelRows(ctx, dh, workers, func(y0, y1 int) {
		for y := y0; y < y1; y++ {
			if (y-y0)&63 == 0 && ctx.Err() != nil {
				return
			}
			r0 := rgba.Pix[(2*y)*rgba.Stride:]
			r1 := rgba.Pix[(2*y+1)*rgba.Stride:]
			out := half.Pix[y*half.Stride : y*half.Stride+dw*4]
			for x := range dw {
				sx := x * 8
				p00 := unpackRGBA(binary.LittleEndian.Uint32(r0[sx:]))
				p01 := unpackRGBA(binary.LittleEndian.Uint32(r0[sx+4:]))
				p10 := unpackRGBA(binary.LittleEndian.Uint32(r1[sx:]))
				p11 := unpackRGBA(binary.LittleEndian.Uint32(r1[sx+4:]))
				avg := ((p00 + p01 + p10 + p11 + swarRound2) >> 2) & 0x00ff_00ff_00ff_00ff
				binary.LittleEndian.PutUint32(out[x*4:], packRGBA(avg))
			}
		}
	})
	if err != nil {
		return nil, err
	}
	return half, nil
}
