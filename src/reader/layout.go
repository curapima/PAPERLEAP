package reader

import (
	"image"
	"math"
)

// ReadingOrder determines grouping and visual order. Logical page numbers
// always increase going forward, even when the right page is shown first.
type ReadingOrder struct{ Double, RTL, CoverSingle bool }
type Spread struct {
	Anchor int
	Pages  []int // left to right
}

func (o ReadingOrder) Spread(page, count int) Spread {
	if count <= 0 {
		return Spread{}
	}
	anchor := min(max(page, 0), count-1)
	if o.Double && !(anchor == 0 && o.CoverSingle) {
		start := 0
		if o.CoverSingle {
			start = 1
		}
		anchor -= (anchor - start) % 2
		if anchor < count-1 {
			pages := []int{anchor, anchor + 1}
			if o.RTL {
				pages[0], pages[1] = pages[1], pages[0]
			}
			return Spread{anchor, pages}
		}
	}
	return Spread{anchor, []int{anchor}}
}

func (o ReadingOrder) Step(page, count int, backward bool) int {
	s := o.Spread(page, count)
	if backward {
		return o.Spread(s.Anchor-1, count).Anchor
	}
	if s.Anchor+len(s.Pages) >= count {
		return s.Anchor
	}
	return s.Anchor + len(s.Pages)
}

type FitMode uint8

const (
	FitPage FitMode = iota
	FitWidth
	ActualSize
)

type Layout struct {
	Order         ReadingOrder
	Width, Height float64 // viewport in device-independent pixels
	Zoom, DPI     float64 // zero selects 1
	Fit           FitMode
	Fullscreen    bool
	Filters       Flags
	SkipPreview   bool // the caller already displays this spread while refining it
}

func (l Layout) normalized() (Layout, error) {
	if l.Zoom == 0 {
		l.Zoom = 1
	}
	if l.DPI == 0 {
		l.DPI = 1
	}
	if !positive(l.Width) || !positive(l.Height) || !positive(l.Zoom) || !positive(l.DPI) || l.Fit > ActualSize || l.Filters & ^(Monochrome|AIDenoise|ComicHD) != 0 {
		return Layout{}, ErrInvalid
	}
	l.Zoom = min(4, max(0.25, l.Zoom))
	return l, nil
}
func (l Layout) gap() float64 {
	if l.Fullscreen {
		return 12
	}
	return 24
}

// Slot holds the geometry of one page and the exact device-pixel cache key.
type Slot struct {
	Request       Request
	Width, Height float64
	Image         *image.RGBA // read-only once published
}
type Frame struct {
	Anchor    int
	Slots     []Slot
	Gap       float64
	CacheHits int // visible slots found in cache before this turn's render
}

// Plan uses the same geometry for a visible spread and its prefetch.
func (l Layout) Plan(s Spread, sizes []Size) (Frame, error) {
	l, err := l.normalized()
	if err != nil {
		return Frame{}, err
	}
	if len(s.Pages) == 0 || len(s.Pages) > 2 || len(sizes) != len(s.Pages) {
		return Frame{}, ErrInvalid
	}
	f := Frame{Anchor: s.Anchor, Slots: make([]Slot, len(sizes))}
	if len(sizes) == 2 {
		f.Gap = l.gap()
	}
	var aspect, tallest float64
	for _, size := range sizes {
		if !size.Valid() {
			return Frame{}, ErrInvalid
		}
		aspect += size.Width / size.Height
		tallest = max(tallest, size.Height)
	}
	height := (l.Width - f.Gap) / aspect
	switch l.Fit {
	case FitPage:
		height = min(height, l.Height)
	case ActualSize:
		height = tallest * 96 / 72
	}
	height = max(128, height*l.Zoom)
	if !positive(height) || !positive(height*l.DPI) {
		return Frame{}, ErrInvalid
	}
	for i, size := range sizes {
		width := height * (size.Width / size.Height)
		if l.Fullscreen && l.Fit == FitPage && l.Zoom <= 1 {
			width = max(1, math.Floor(width*l.DPI+1e-6)) / l.DPI
		} else {
			width = max(128, width)
		}
		if !positive(width) || !positive(width*l.DPI) {
			return Frame{}, ErrInvalid
		}
		r := FullPage(s.Pages[i], max(1, int(min(maxPageWidth, math.RoundToEven(width*l.DPI)))))
		r.Height = max(1, int(min(maxVirtual, math.RoundToEven(height*l.DPI))))
		r.Flags |= l.Filters
		f.Slots[i] = Slot{Request: r, Width: width, Height: height}
	}
	return f, nil
}
