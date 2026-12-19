// Package reader renders paged comics without a UI event loop or a .NET runtime.
// All page indices are zero-based. Rendered pixels use premultiplied RGBA.
package reader

import (
	"context"
	"errors"
	"image"
	"math"
	"os"
	"path/filepath"
	"strings"
)

var (
	ErrClosed      = errors.New("reader: closed")
	ErrInvalid     = errors.New("reader: invalid input")
	ErrPage        = errors.New("reader: page out of range")
	ErrTooLarge    = errors.New("reader: size limit exceeded")
	ErrPDFPassword = errors.New("reader: PDF needs a valid password")
)

// Document implementations must support concurrent Size and Render. Render
// transfers ownership of each returned buffer to the caller.
type Document interface {
	Count() int
	Size(ctx context.Context, index int) (Size, error)
	Render(ctx context.Context, req Request) (*image.RGBA, error)
	Close() error
}

func Open(path, pdfiumDLL string) (Document, error) {
	info, err := os.Stat(path)
	if err != nil {
		return nil, err
	}
	if !info.IsDir() && strings.EqualFold(filepath.Ext(path), ".pdf") {
		return OpenPDF(path, pdfiumDLL)
	}
	return OpenImages(path)
}

type Size struct{ Width, Height float64 }

func positive(n float64) bool { return n > 0 && !math.IsInf(n, 1) }
func (s Size) Valid() bool {
	return positive(s.Width) && positive(s.Height) && positive(s.Width/s.Height)
}

type Priority uint8

const (
	Background Priority = iota
	Prefetch
	Visible
	Immediate
)

type Purpose uint8

const (
	Page Purpose = iota
	Tile
	Thumbnail
)

type Flags uint8

const (
	Annotations Flags = 1 << iota
	Monochrome
	AIDenoise
	ComicHD
)
const (
	MaxEnhancePixels = 12_000_000
	MaxRenderPixels  = 36_000_000
	maxPageWidth     = 12_288
	maxVirtual       = 262_144
)

// Region uses fractions of the uncropped page, relative to its top left.
type Region struct{ X, Y, Width, Height float64 }

func FullRegion() Region      { return Region{Width: 1, Height: 1} }
func (r Region) IsFull() bool { return r == FullRegion() }
func (r Region) Valid() bool {
	return r.X >= 0 && r.Y >= 0 && r.Width > 0 && r.Height > 0 && r.X < 1 && r.Y < 1 && r.X+r.Width <= 1 && r.Y+r.Height <= 1
}

// Width is the full page's pixel width even for a tile. Height, when set,
// may align a full page to the device grid within two pixels of its aspect ratio.
type Request struct {
	Page, Width, Height int
	Region              Region
	Purpose             Purpose
	Priority            Priority
	Flags               Flags
	Background          uint32 // ARGB
	nativeInput         bool
}

func FullPage(index, width int) Request {
	return Request{Page: index, Width: width, Region: FullRegion(), Priority: Visible, Flags: Annotations, Background: 0xffffffff}
}
func (r Request) full() bool    { return r.Purpose == Page && r.Region.IsFull() }
func (r Request) HD() bool      { return r.full() && r.Flags&ComicHD != 0 }
func (r Request) Denoise() bool { return r.full() && r.Flags&(AIDenoise|ComicHD) == AIDenoise }
func (r Request) UsesAI() bool  { return r.HD() || r.Denoise() }
func (r Request) ResolveHeight(natural int) int {
	if r.full() && r.Height > 0 && r.Height >= natural-2 && r.Height <= natural+2 {
		return r.Height
	}
	return natural
}
func FitsAI(w, h int) bool { return w >= 2 && h >= 2 && w <= 8192 && h <= 8192 && w*h <= 4_194_304 }
func (r Request) UseNative(w, h, outWidth, outHeight int) bool {
	return r.nativeInput && r.UsesAI() && FitsAI(w, h) && w*2 <= outWidth*3 && outWidth*outHeight <= MaxEnhancePixels
}
func (r Request) validate() error {
	if r.Page < 0 {
		return ErrPage
	}
	if !r.Region.Valid() || r.Purpose > Thumbnail || r.Priority > Immediate || r.Width <= 0 || r.Height < 0 || r.Flags & ^(Annotations|Monochrome|AIDenoise|ComicHD) != 0 {
		return ErrInvalid
	}
	return nil
}
func (r Request) width() int {
	if r.Region.IsFull() {
		return min(max(128, r.Width), maxPageWidth)
	}
	return min(max(128, r.Width), maxVirtual)
}
func (r Request) normalized() Request {
	r.Width = r.width()
	switch {
	case !r.full():
		r.Flags &= Annotations
		r.Height = 0
	case r.HD():
		r.Flags &^= AIDenoise | Monochrome
	case r.Denoise():
		r.Flags &^= Monochrome
	}
	if r.Height == 0 && r.Flags & ^Annotations == 0 {
		r.Width = (r.Width + 127) / 128 * 128
	}
	return r
}

// Dimensions bounds the output allocation independently of the virtual page.
// Only the crop should be allocated, including for very high zoom.
func (r Request) Dimensions(s Size) (int, int, image.Rectangle, error) {
	if err := r.validate(); err != nil {
		return 0, 0, image.Rectangle{}, err
	}
	if !s.Valid() {
		return 0, 0, image.Rectangle{}, ErrInvalid
	}
	w := r.width()
	natural := math.Ceil(float64(w) * s.Height / s.Width)
	h := min(maxVirtual, r.ResolveHeight(max(1, int(min(float64(maxVirtual), natural)))))
	for {
		rw, rh := max(1, int(math.Ceil(float64(w)*r.Region.Width))), max(1, int(math.Ceil(float64(h)*r.Region.Height)))
		if rw*rh <= MaxRenderPixels {
			x := min(w-1, int(math.RoundToEven(float64(w)*r.Region.X)))
			y := min(h-1, int(math.RoundToEven(float64(h)*r.Region.Y)))
			return w, h, image.Rect(x, y, min(w, x+rw), min(h, y+rh)), nil
		}
		scale := math.Sqrt(float64(MaxRenderPixels) / float64(rw*rh))
		w, h = max(1, int(float64(w)*scale)), max(1, int(float64(h)*scale))
	}
}
