package reader

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"image"
	"math"
	"path/filepath"
	"sync"
	"sync/atomic"
)

const (
	aiTile   = 384
	aiBorder = 24
	aiInput  = aiTile + aiBorder*2
	aiOutput = aiTile * 2
)

// Both bundled models consume the same Gray8 tile and crop the reflected
// context internally. HD produces a signed correction centered at 128,
// whereas the denoiser produces absolute luminance.
type tileRunner interface {
	// Buffers belong to the runner. Only restore may use them, under
	// inferenceGate and before Close. Each run overwrites the full output.
	buffers() (input, output []byte)
	run() error
	Close() error
}

type aiModel struct {
	data   []byte
	runner tileRunner
	err    error
}

// AI owns lazy DirectML sessions. Share an instance across foreground and
// prefetch workers. Closing waits for outstanding Process calls.
type AI struct {
	mu          sync.RWMutex
	closed      bool
	dll         string
	hd, denoise aiModel
}

// Limit GPU work across all readers. Cancellation while waiting for a slot
// must not start an expensive session or a stale page.
var inferenceGate = make(chan struct{}, 1)

// NewAI accepts an absolute path to onnxruntime.dll and the bytes of
// comic-hd.onnx and spanv2-denoise.onnx. A missing model or empty DLL path
// selects conventional luminance sharpening for the affected mode.
func NewAI(dllPath string, hdModel, denoiseModel []byte) (*AI, error) {
	if dllPath != "" && !filepath.IsAbs(dllPath) {
		return nil, fmt.Errorf("%w: ONNX Runtime requires an absolute path", ErrInvalid)
	}
	model := func(data []byte) aiModel {
		if dllPath == "" || len(data) == 0 {
			return aiModel{err: errors.New("DirectML runtime or model not configured")}
		}
		return aiModel{data: bytes.Clone(data)}
	}
	return &AI{dll: dllPath, hd: model(hdModel), denoise: model(denoiseModel)}, nil
}

func (a *AI) model(hd bool) *aiModel {
	if hd {
		return &a.hd
	}
	return &a.denoise
}

// Status reports why a mode fell back. A configured mode isn't loaded
// until the first eligible page.
func (a *AI) Status(hd bool) error {
	a.mu.RLock()
	defer a.mu.RUnlock()
	if a.closed {
		return ErrClosed
	}
	inferenceGate <- struct{}{}
	defer func() { <-inferenceGate }()
	return a.model(hd).err
}

func (a *AI) Close() error {
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.closed {
		return nil
	}
	a.closed = true
	var err error
	for _, m := range []*aiModel{&a.hd, &a.denoise} {
		if m.runner != nil {
			err = errors.Join(err, m.runner.Close())
		}
		*m = aiModel{}
	}
	return err
}

// Process returns a display-sized page without mutating the input. Unsupported
// pages pass through. A failed model is disabled independently for this AI's
// lifetime. Never run an unsupported neural network on the CPU.
func (a *AI) Process(ctx context.Context, src *image.RGBA, req Request) (*image.RGBA, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	a.mu.RLock()
	defer a.mu.RUnlock()
	if a.closed {
		return nil, ErrClosed
	}
	if src == nil {
		return nil, ErrInvalid
	}
	sw, sh := src.Rect.Dx(), src.Rect.Dy()
	if !req.UsesAI() || !FitsAI(sw, sh) || req.Width <= 0 || req.Width > MaxEnhancePixels {
		return src, nil
	}
	w := req.Width
	h := req.ResolveHeight(int(math.Ceil(float64(w) * float64(sh) / float64(sw))))
	if h <= 0 || h > MaxEnhancePixels/w {
		return src, nil
	}
	bounds := image.Rect(0, 0, w, h)
	gray, color, err := aiReadLuma(ctx, src, req.Denoise())
	if err != nil {
		return nil, err
	}
	if gray == nil {
		if sw == w && sh == h {
			return src, nil
		}
		dst := image.NewRGBA(bounds)
		return dst, scaleImage(ctx, dst, bounds, src)
	}

	luma, err := a.restore(ctx, gray, req.HD())
	if err != nil {
		return nil, err
	}
	fallback := luma == nil
	correction := req.HD() && !fallback
	if fallback {
		luma = gray
	}
	// A grayscale denoised page has no color channels to restore. Expand
	// directly into the final buffer without allocating a resized gray page.
	if !fallback && !color && !req.HD() {
		dst := image.NewRGBA(bounds)
		return dst, scaleImage(ctx, dst, bounds, luma)
	}
	if luma.Rect != bounds {
		scaled := image.NewGray(bounds)
		if correction && w < sw {
			err = reduceHDCorrection(ctx, scaled, luma)
		} else {
			err = scaleGray(ctx, scaled, luma)
		}
		if err != nil {
			return nil, err
		}
		luma = scaled
	}
	if fallback {
		if err := EnhanceGray(ctx, luma); err != nil {
			return nil, err
		}
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	dst := image.NewRGBA(bounds)
	if !color && !correction {
		return dst, copyToRGBA(ctx, dst, luma, image.Point{})
	}
	if err := scaleImage(ctx, dst, bounds, src); err != nil {
		return nil, err
	}
	return dst, aiApplyLuma(ctx, dst.Pix, luma.Pix, correction)
}

func aiLuma(r, g, b int) int { return (77*r + 150*g + 29*b + 128) >> 8 }

func aiReadLuma(ctx context.Context, src *image.RGBA, monochromeOnly bool) (*image.Gray, bool, error) {
	w, h := src.Rect.Dx(), src.Rect.Dy()
	if !validBuffer(src.Pix, src.Stride, w*4, h) {
		return nil, false, ErrInvalid
	}
	gray := image.NewGray(image.Rect(0, 0, w, h))
	var color atomic.Bool
	var marks atomic.Int32
	limit := int32(len(gray.Pix) / 100)
	err := parallelRows(ctx, h, pixelWorkers(w*h), func(y0, y1 int) {
		var colored bool
		var count int32
		for y := y0; y < y1; y++ {
			if (y-y0)%32 == 0 && (ctx.Err() != nil || marks.Load() > limit) {
				return
			}
			row := src.Pix[y*src.Stride:][:w*4]
			dst := gray.Pix[y*w:][:w]
			for x := range w {
				p := row[x*4:][:4]
				r, g, b, a := int(p[0]), int(p[1]), int(p[2]), int(p[3])
				if r == g && g == b && a == 255 {
					dst[x] = p[1]
					continue
				}
				colored = true
				// Tolerate a small colored stamp or page number.
				if monochromeOnly && !neutral(p) {
					count++
					if count > limit {
						marks.Add(count)
						return
					}
				}
				// Composite premultiplied RGBA over white for inference only.
				dst[x] = byte(min(255, aiLuma(r, g, b)+255-a))
			}
		}
		if colored {
			color.Store(true)
		}
		marks.Add(count)
	})
	if err != nil {
		return nil, false, err
	}
	if marks.Load() > limit {
		return nil, true, nil
	}
	return gray, color.Load(), nil
}

func aiApplyLuma(ctx context.Context, pixels, luma []byte, correction bool) error {
	return parallelRows(ctx, len(luma), pixelWorkers(len(luma)), func(start, end int) {
		for i := start; i < end; i++ {
			if i%65536 == 0 && ctx.Err() != nil {
				return
			}
			value := luma[i]
			p := pixels[i*4 : i*4+4]
			if p[3] != 255 {
				continue
			}
			r, g, b := int(p[0]), int(p[1]), int(p[2])
			base := 128
			if !correction {
				base = aiLuma(r, g, b)
			}
			// Keep 1/4 of the common headroom, preserving channel differences.
			delta := max(-min(r, g, b)*3/4, min((255-max(r, g, b))*3/4, int(value)-base))
			p[0], p[1], p[2] = byte(r+delta), byte(g+delta), byte(b+delta)
		}
	})
}

func (a *AI) restore(ctx context.Context, gray *image.Gray, hd bool) (*image.Gray, error) {
	select {
	case inferenceGate <- struct{}{}:
		defer func() { <-inferenceGate }()
	case <-ctx.Done():
		return nil, ctx.Err()
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	m := a.model(hd)
	if m.err != nil {
		return nil, nil
	}
	if m.runner == nil {
		m.runner, m.err = newTileRunner(a.dll, m.data)
		m.data = nil
		if m.err != nil {
			return nil, nil
		}
	}
	w, h := gray.Rect.Dx(), gray.Rect.Dy()
	dst := image.NewGray(image.Rect(0, 0, w*2, h*2))
	input, output := m.runner.buffers()
	for y := 0; y < h; y += aiTile {
		for x := 0; x < w; x += aiTile {
			if err := ctx.Err(); err != nil {
				return nil, err
			}
			aiFillTile(gray, x, y, input)
			if err := m.runner.run(); err != nil {
				m.err = errors.Join(err, m.runner.Close())
				m.runner = nil
				return nil, nil
			}
			cols, rows := min(aiOutput, (w-x)*2), min(aiOutput, (h-y)*2)
			for row := 0; row < rows; row++ {
				start := (2*y+row)*dst.Stride + 2*x
				copy(dst.Pix[start:start+cols], output[row*aiOutput:])
			}
		}
	}
	return dst, ctx.Err()
}

func aiReflect(i, n int) int {
	period := 2 * (n - 1)
	i %= period
	if i < 0 {
		i = -i
	}
	return min(i, period-i)
}

func aiFillTile(src *image.Gray, x, y int, tile []byte) {
	var columns [aiInput]int
	for i := range columns {
		columns[i] = aiReflect(x+i-aiBorder, src.Rect.Dx())
	}
	left := max(0, aiBorder-x)
	right := min(aiInput, src.Rect.Dx()-x+aiBorder)
	for row := 0; row < aiInput; row++ {
		start := aiReflect(y+row-aiBorder, src.Rect.Dy()) * src.Stride
		line := tile[row*aiInput : (row+1)*aiInput]
		// Copy the contiguous interior of a tile in one pass. Only the
		// reflected border needs a lookup per pixel.
		copy(line[left:right], src.Pix[start+x-aiBorder+left:])
		for i := 0; i < left; i++ {
			line[i] = src.Pix[start+columns[i]]
		}
		for i := right; i < aiInput; i++ {
			line[i] = src.Pix[start+columns[i]]
		}
	}
}
