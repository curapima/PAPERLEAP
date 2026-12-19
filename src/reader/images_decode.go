package reader

import (
	"bytes"
	"context"
	"fmt"
	"image"
	_ "image/gif"
	_ "image/jpeg"
	_ "image/png"
	"io"
	"math"
	"path/filepath"
	"strings"

	_ "golang.org/x/image/bmp"
	"golang.org/x/image/draw"
	_ "golang.org/x/image/tiff"
	_ "golang.org/x/image/webp"
)

const (
	maxImageBytes  = 512 << 20
	maxImagePixels = 100_000_000
)

// A single 100 MP color scan can require several hundred MiB before
// resampling. Serialize only these unusually large source decodes, regardless
// of how many foreground and prefetch workers are active.
var largeImageSlot = make(chan struct{}, 1)

func IsImage(path string) bool {
	switch strings.ToLower(filepath.Ext(path)) {
	case ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tiff", ".tif", ".webp":
		return true
	}
	return false
}

type imageReader struct {
	ctx context.Context
	r   io.Reader
}

func (r imageReader) Read(buf []byte) (int, error) {
	if err := r.ctx.Err(); err != nil {
		return 0, err
	}
	// Bound the amount of decompression between cancellation checks.
	if len(buf) > 128<<10 {
		buf = buf[:128<<10]
	}
	return r.r.Read(buf)
}

func readImageSize(r io.Reader) (Size, error) {
	cfg, _, err := image.DecodeConfig(r)
	if err != nil {
		return Size{}, fmt.Errorf("image header: %w", err)
	}
	// Check by division before invoking a decoder that allocates its pixel buffer.
	if cfg.Width <= 0 || cfg.Height <= 0 || cfg.Width > maxImagePixels/cfg.Height {
		return Size{}, ErrTooLarge
	}
	return Size{Width: float64(cfg.Width), Height: float64(cfg.Height)}, nil
}

// ImageSize reads the encoded dimensions before rendering an online or local page.
func ImageSize(data []byte) (Size, error) {
	if len(data) > maxImageBytes {
		return Size{}, ErrTooLarge
	}
	return readImageSize(bytes.NewReader(data))
}

// DecodeImage uses the same sampling coordinates for full pages and tiles.
// A tile allocates its own output rectangle even at very large virtual zooms.
func DecodeImage(ctx context.Context, data []byte, req Request) (*image.RGBA, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	size, err := ImageSize(data)
	if err != nil {
		return nil, err
	}
	return decodeSizedImage(ctx, data, size, req)
}

func decodeSizedImage(ctx context.Context, data []byte, size Size, req Request) (*image.RGBA, error) {
	w, h, crop, err := req.Dimensions(size)
	if err != nil {
		return nil, err
	}
	if size.Width*size.Height > MaxRenderPixels {
		select {
		case largeImageSlot <- struct{}{}:
			defer func() { <-largeImageSlot }()
		case <-ctx.Done():
			return nil, ctx.Err()
		}
	}
	if req.UseNative(int(size.Width), int(size.Height), crop.Dx(), crop.Dy()) {
		w, h = int(size.Width), int(size.Height)
		crop = image.Rect(0, 0, w, h)
	}
	canvas := image.Rect(0, 0, int(size.Width), int(size.Height))
	src := reducedJPEG(ctx, data, canvas.Size(), image.Pt(w, h))
	if src != nil {
		canvas = src.Bounds()
	} else {
		if err := ctx.Err(); err != nil {
			return nil, err
		}
		var format string
		src, format, err = image.Decode(imageReader{ctx, bytes.NewReader(data)})
		if err != nil {
			return nil, fmt.Errorf("decode page: %w", err)
		}
		if format == "webp" {
			if err := expandWebPRange(ctx, src); err != nil {
				return nil, err
			}
		}
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	bounds := src.Bounds()
	if bounds != canvas {
		// GIF can store its first frame as a subrectangle of the logical screen.
		if bounds.Empty() || !bounds.In(canvas) {
			return nil, ErrInvalid
		}
		frame := image.NewRGBA(canvas)
		draw.Draw(frame, bounds, src, bounds.Min, draw.Src)
		src = frame
	}
	target := image.Rect(0, 0, w, h)
	if canvas == target && crop == target {
		if rgba, ok := src.(*image.RGBA); ok {
			return rgba, nil
		}
	}
	// At a large reduction, a single bilinear sample can miss a thin ink
	// stroke entirely. Halve first so the last pass sees prefiltered pixels.
	for canvas.Dx() > 2*w && canvas.Dy() > 2*h {
		half := image.NewRGBA(image.Rect(0, 0, (canvas.Dx()+1)/2, (canvas.Dy()+1)/2))
		if err := scaleImage(ctx, half, half.Bounds(), src); err != nil {
			return nil, err
		}
		src = half
		canvas = half.Bounds()
	}
	out := image.NewRGBA(image.Rect(0, 0, crop.Dx(), crop.Dy()))
	// Scale into a translated destination. Clipping happens before sampling, so
	// neighboring tiles agree at their edges without decoding a giant bitmap.
	if canvas == target {
		draw.Draw(out, out.Bounds(), src, crop.Min, draw.Src)
	} else if err := scaleImage(ctx, out, target.Sub(crop.Min), src); err != nil {
		return nil, err
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	return out, nil
}

// x/image/webp returns VP8's limited-range samples. Go's YCbCr converters
// expect full-range JPEG levels. Keep chroma centered on neutral gray (128).
var vp8Luma, vp8Chroma = func() (y, c [256]byte) {
	for i := range y {
		y[i] = byte(min(255, max(0, math.Round(float64(i-16)*255/219))))
		c[i] = byte(min(255, max(0, 128+math.Round(float64(i-128)*255/224))))
	}
	return y, c
}()

func expandWebPRange(ctx context.Context, src image.Image) error {
	var planes *image.YCbCr
	switch img := src.(type) {
	case *image.YCbCr:
		planes = img
	case *image.NYCbCrA:
		planes = &img.YCbCr // The alpha plane is already full range.
	default:
		return nil // Lossless VP8L decodes directly to RGB.
	}
	// The decoder owns fresh planes. Convert in place before any scaling,
	// without allocating another page-sized RGB buffer.
	for i, plane := range [][]byte{planes.Y, planes.Cb, planes.Cr} {
		table := &vp8Chroma
		if i == 0 {
			table = &vp8Luma
		}
		for len(plane) > 0 {
			if err := ctx.Err(); err != nil {
				return err
			}
			chunk := plane[:min(len(plane), 1<<20)]
			for j, v := range chunk {
				chunk[j] = table[v]
			}
			plane = plane[len(chunk):]
		}
	}
	return nil
}

func scaleImage(ctx context.Context, dst *image.RGBA, target image.Rectangle, src image.Image) error {
	// Bound cancellation latency during high-magnification requests. Each
	// strip is clipped against one global transform to avoid seams.
	rows := max(1, 512*1024/dst.Rect.Dx())
	for y := 0; y < dst.Rect.Dy(); y += rows {
		if err := ctx.Err(); err != nil {
			return err
		}
		strip := dst.SubImage(image.Rect(0, y, dst.Rect.Dx(), y+rows)).(*image.RGBA)
		draw.ApproxBiLinear.Scale(strip, target, src, src.Bounds(), draw.Src, nil)
	}
	return nil
}
