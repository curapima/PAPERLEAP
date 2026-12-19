package reader

import (
	"math"
	"slices"
	"testing"
)

func TestDoublePageAdvanceCoverAndRTL(t *testing.T) {
	o := ReadingOrder{Double: true, RTL: true, CoverSingle: true}
	page := 0
	for _, pages := range [][]int{{0}, {2, 1}, {4, 3}, {6, 5}, {8, 7}, {9}} {
		s := o.Spread(page, 10)
		if s.Anchor != page || !slices.Equal(s.Pages, pages) {
			t.Fatal(s)
		}
		next := o.Step(page, 10, false)
		if next != page && o.Step(next, 10, true) != page {
			t.Fatal("asymmetric turn", page, next)
		}
		page = next
	}
	for count := 1; count < 20; count++ {
		for _, o := range []ReadingOrder{{}, {Double: true}, {Double: true, RTL: true}, o} {
			seen := make([]bool, count)
			for p := 0; ; {
				s := o.Spread(p, count)
				for _, i := range s.Pages {
					if seen[i] || o.Spread(i, count).Anchor != s.Anchor {
						t.Fatal(o, s)
					}
					seen[i] = true
				}
				next := o.Step(p, count, false)
				if next == p {
					break
				}
				if next < p || o.Step(next, count, true) != p {
					t.Fatal(o, s)
				}
				p = next
			}
			if slices.Contains(seen, false) {
				t.Fatal("orphaned page", count, o, seen)
			}
		}
	}
	if s := o.Spread(-1, 0); s.Anchor != 0 || len(s.Pages) != 0 {
		t.Fatal(s)
	}
}

func TestFullscreenPhysicalGridAndGap(t *testing.T) {
	for _, tc := range []struct{ width, dpi, height float64 }{{1440, 2, 900}, {1000, 1.25, 741}, {1001, 1, 741.75}} {
		l := Layout{Width: tc.width, Height: 900, DPI: tc.dpi, Fullscreen: true, Order: ReadingOrder{Double: true, CoverSingle: true}}
		page := Size{600, 900}
		cover, err := l.Plan(l.Order.Spread(0, 9), []Size{page})
		if err != nil || cover.Slots[0].Height != 900 || cover.Gap != 0 {
			t.Fatal(cover, err)
		}
		pair, err := l.Plan(l.Order.Spread(1, 9), []Size{page, page})
		if err != nil || pair.Gap != 12 || math.Abs(pair.Slots[0].Height-tc.height) > 1e-6 || pair.Slots[0].Width*2+12 > tc.width {
			t.Fatal(pair, err)
		}
		r := pair.Slots[0].Request
		if r.normalized().Width != r.Width || r.Height != int(math.RoundToEven(tc.height*tc.dpi)) {
			t.Fatal(r)
		}
	}
}

func TestFittingModesAndHeightCorrection(t *testing.T) {
	for fit, want := range map[FitMode]float64{FitPage: 600, FitWidth: 1800, ActualSize: 1200} {
		l := Layout{Width: 1200, Height: 600, Fit: fit}
		f, err := l.Plan(l.Order.Spread(0, 1), []Size{{600, 900}})
		if err != nil || f.Slots[0].Height != want {
			t.Fatal(f, err)
		}
	}
	r := FullPage(0, 201)
	r.Height = 302
	if r.ResolveHeight(300) != 302 || r.ResolveHeight(299) != 299 {
		t.Fatal(r)
	}
	r.Flags |= AIDenoise | ComicHD | Monochrome
	if !r.HD() || r.Denoise() || r.normalized().Flags != Annotations|ComicHD {
		t.Fatal(r)
	}
	r.Purpose = Thumbnail
	if n := r.normalized(); n.UsesAI() || n.Height != 0 || n.Width != 256 || n.Flags != Annotations {
		t.Fatal(n)
	}
}

func TestRenderBoundsAndInvalidGeometry(t *testing.T) {
	r := FullPage(0, math.MaxInt)
	for _, s := range []Size{{1, 1}, {1, 200000}, {4000, 1300}, {300, 1}} {
		w, h, c, err := r.Dimensions(s)
		if err != nil || w > maxPageWidth || h > maxVirtual || c.Empty() || c.Dx()*c.Dy() > MaxRenderPixels {
			t.Fatal(w, h, c, err)
		}
	}
	for _, region := range []Region{{}, {0, 0, math.NaN(), 1}, {0, 0, 1, 1.01}, {1, 1, 1, 1}, {-0.1, 0, 0.2, 0.3}} {
		r.Region = region
		if _, _, _, err := r.Dimensions(Size{100, 100}); err == nil {
			t.Fatal(region)
		}
	}
}
