package reader

import (
	"bytes"
	"context"
	"errors"
	"image"
	"image/png"
	"os"
	"path/filepath"
	"testing"
)

// These stroke levels, page dimensions, and screen patterns match the
// existing MonochromeEnhancerTests fixtures.
func inkEdge(x, middle, spacing int) byte {
	switch {
	case x < middle-2*spacing:
		return 20
	case x < middle-spacing:
		return 36
	case x < middle:
		return 90
	case x < middle+spacing:
		return 165
	case x < middle+2*spacing:
		return 219
	default:
		return 235
	}
}

func TestEnhanceGraySoftEdgeKeepsPaddingAndNoHalos(t *testing.T) {
	for _, tc := range []struct{ w, h, spacing int }{{13, 9, 1}, {157, 73, 1}, {1283, 1280, 2}} {
		w, h, s := tc.w, tc.h, tc.spacing
		middle := w - 5*s
		page := image.NewGray(image.Rect(0, 0, w+3, h))
		page.Rect.Max.X = w
		for y := range h {
			for x := range w {
				page.Pix[y*page.Stride+x] = inkEdge(x, middle, s)
			}
		}
		if err := EnhanceGray(context.Background(), page); err != nil {
			t.Fatal(err)
		}
		center := h/2*page.Stride + middle
		if page.Pix[center-1] >= 90 || page.Pix[center] <= 165 {
			t.Fatalf("%dx%d: soft edge did not gain contrast", w, h)
		}
		for y := range h {
			row := page.Pix[y*page.Stride : (y+1)*page.Stride]
			if row[0] != 20 || row[w-1] != 235 || row[w] != 0 || row[w+1] != 0 || row[w+2] != 0 {
				t.Fatalf("margin or padding changed at row %d", y)
			}
			for x := middle - 4*s; x < w; x++ {
				if row[x] < row[x-1] {
					t.Fatalf("halo at (%d,%d)", x, y)
				}
			}
		}
	}
}

func TestEnhanceGrayPreservesHardInkScreensAndPaper(t *testing.T) {
	const n = 67
	for name, pattern := range map[string]func(x, y int) byte{
		"hard": func(x, y int) byte {
			if x < 30 {
				return 15
			}
			return 239
		},
		"checker": func(x, y int) byte {
			if (x+y)%2 == 0 {
				return 40
			}
			return 175
		},
		"dots": func(x, y int) byte {
			if x%4 == 1 && y%4 == 2 {
				return 51
			}
			return 193
		},
		"paper": func(x, y int) byte { return byte(213 + (x*19+y*13)%19) },
	} {
		page := image.NewGray(image.Rect(0, 0, n, n))
		for i := range page.Pix {
			page.Pix[i] = pattern(i%n, i/n)
		}
		before := bytes.Clone(page.Pix)
		if err := EnhanceGray(context.Background(), page); err != nil || !bytes.Equal(before, page.Pix) {
			t.Fatalf("%s changed: %v", name, err)
		}
	}
}

func TestEnhanceMonochromeProtectsStampsTransparencyAndColorPages(t *testing.T) {
	const n = 81
	page := image.NewRGBA(image.Rect(0, 0, n, n))
	for i := 0; i < len(page.Pix); i += 4 {
		v := inkEdge(i/4%n, 40, 1)
		page.Pix[i], page.Pix[i+1], page.Pix[i+2], page.Pix[i+3] = v, v, v, 255
	}
	mark := (25*n + 40) * 4
	page.Pix[mark] = 200
	copy(page.Pix[mark+4:], []byte{78, 78, 78, 90})
	before := bytes.Clone(page.Pix)
	if err := EnhanceMonochrome(context.Background(), page); err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(before[mark:mark+8], page.Pix[mark:mark+8]) || page.Pix[mark+page.Stride] <= before[mark+page.Stride] {
		t.Fatal("changed protected mark or missed adjacent stroke")
	}
	for i := 0; i < len(before)/4; i += 4 {
		before[i] = 0
	}
	copy(page.Pix, before)
	if err := EnhanceMonochrome(context.Background(), page); err != nil || !bytes.Equal(page.Pix, before) {
		t.Fatalf("color page changed: %v", err)
	}
}

func TestEnhanceCancellationAndOversizeSkipPixelAccess(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if err := EnhanceGray(ctx, &image.Gray{Rect: image.Rect(0, 0, 10, 10)}); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
	if err := EnhanceMonochrome(ctx, &image.RGBA{Rect: image.Rect(0, 0, 10, 10)}); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
	huge := image.Rect(0, 0, 4100, 4100)
	if err := EnhanceGray(context.Background(), &image.Gray{Rect: huge}); err != nil {
		t.Fatal(err)
	}
	if err := EnhanceMonochrome(context.Background(), &image.RGBA{Rect: huge}); err != nil {
		t.Fatal(err)
	}
}

func BenchmarkEnhanceMonochrome(b *testing.B) {
	const w, h = 1440, 2160
	page := image.NewRGBA(image.Rect(0, 0, w, h))
	for i := 0; i < len(page.Pix); i += 4 {
		v := inkEdge(i/4%60, 30, 2)
		page.Pix[i], page.Pix[i+1], page.Pix[i+2], page.Pix[i+3] = v, v, v, 255
	}
	before := bytes.Clone(page.Pix)
	b.SetBytes(int64(len(before)))
	b.ReportAllocs()
	for b.Loop() {
		b.StopTimer()
		copy(page.Pix, before)
		b.StartTimer()
		if err := EnhanceMonochrome(b.Context(), page); err != nil {
			b.Fatal(err)
		}
	}
}

func TestEngineEnhancementCachesOnDecodedPNG(t *testing.T) {
	const w, h = 256, 128
	page := image.NewGray(image.Rect(0, 0, w, h))
	for i := range page.Pix {
		page.Pix[i] = inkEdge(i%w, w/2, 1)
	}
	var data bytes.Buffer
	if err := png.Encode(&data, page); err != nil {
		t.Fatal(err)
	}
	path := filepath.Join(t.TempDir(), "ink.png")
	if err := os.WriteFile(path, data.Bytes(), 0600); err != nil {
		t.Fatal(err)
	}

	for _, gpu := range []bool{false, true} {
		name := "fallback"
		if gpu {
			name = "directml"
		}
		t.Run(name, func(t *testing.T) {
			var dll string
			var hd, denoise []byte
			if gpu {
				dll = os.Getenv("PAPERLEAP_ONNX")
				if dll == "" {
					t.Skip("set PAPERLEAP_ONNX for real DirectML")
				}
				read := func(name string) []byte {
					b, err := os.ReadFile(filepath.Join("..", "PAPERLEAP", "Assets", name))
					if err != nil {
						t.Fatal(err)
					}
					return b
				}
				hd, denoise = read("comic-hd.onnx"), read("spanv2-denoise.onnx")
			}
			ai, err := NewAI(dll, hd, denoise)
			if err != nil {
				t.Fatal(err)
			}
			defer ai.Close()
			doc, err := OpenImages(path)
			if err != nil {
				t.Fatal(err)
			}
			engine, err := New(doc, Options{AI: ai, Workers: 2})
			if err != nil {
				doc.Close()
				t.Fatal(err)
			}
			defer engine.Close()

			render := func(req Request) *image.RGBA {
				t.Helper()
				out, err := engine.Render(context.Background(), req)
				if err != nil {
					t.Fatal(err)
				}
				return out
			}
			base := FullPage(0, w)
			src := render(base)
			before := bytes.Clone(src.Pix)
			sharp := base
			sharp.Flags |= Monochrome
			traditional := render(sharp)
			x, y := w/2, h/2
			if traditional.RGBAAt(x, y).R <= 165 || traditional.RGBAAt(x-1, y).R >= 90 {
				t.Fatal("monochrome filter not applied by engine")
			}
			for _, mode := range []Flags{AIDenoise, ComicHD} {
				req := base
				req.Flags |= mode
				req.Priority = Prefetch
				if _, ok := engine.Cached(req); ok {
					t.Fatal("mode reused a different cache entry")
				}
				prefetched := render(req)
				if gpu {
					if err := ai.Status(mode == ComicHD); err != nil {
						t.Fatal(err)
					}
					if ai.model(mode == ComicHD).runner == nil {
						t.Fatal("engine skipped inference")
					}
				} else if !bytes.Equal(prefetched.Pix, traditional.Pix) {
					t.Fatal("unexpected grayscale fallback")
				}
				req.Priority = Immediate
				if got := render(req); got != prefetched {
					t.Fatal("visible request did not reuse prefetched AI pixels")
				}
			}
			if stats := engine.Stats(); stats.Pages != 4 || stats.Misses != 4 || stats.Hits != 2 {
				t.Fatalf("cache: %+v", stats)
			}
			if !bytes.Equal(src.Pix, before) {
				t.Fatal("shared original mutated")
			}

			up := FullPage(0, 2*w)
			up.Height = 2*h + 1
			up.Flags |= ComicHD
			out := render(up)
			if out.Rect != image.Rect(0, 0, 2*w, 2*h+1) {
				t.Fatalf("native input leaked into display output %v", out.Rect)
			}
			if gpu && ai.Status(true) != nil {
				t.Fatal(ai.Status(true))
			}
		})
	}
}
