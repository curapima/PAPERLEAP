package reader

import (
	"context"
	"image"
	"os"
	"path/filepath"
	"testing"
)

func BenchmarkDecodeComicPage(b *testing.B) {
	jpg2k := imageFixture(b, 2000, 3000, "jpg")
	png2k := imageFixture(b, 2000, 3000, "png")
	reqFit := FullPage(0, 1440)
	reqNative := FullPage(0, 2000)

	b.Run("JPEG_2000x3000_to_1440", func(b *testing.B) {
		b.ReportAllocs()
		for b.Loop() {
			img, err := DecodeImage(b.Context(), jpg2k, reqFit)
			if err != nil || img.Rect.Dx() != 1440 {
				b.Fatalf("decode: %v", err)
			}
		}
	})
	b.Run("JPEG_2000x3000_to_2000", func(b *testing.B) {
		b.ReportAllocs()
		for b.Loop() {
			img, err := DecodeImage(b.Context(), jpg2k, reqNative)
			if err != nil || img.Rect.Dx() != 2000 {
				b.Fatalf("decode: %v", err)
			}
		}
	})
	b.Run("PNG_2000x3000_to_1440", func(b *testing.B) {
		b.ReportAllocs()
		for b.Loop() {
			img, err := DecodeImage(b.Context(), png2k, reqFit)
			if err != nil || img.Rect.Dx() != 1440 {
				b.Fatalf("decode: %v", err)
			}
		}
	})
}

func BenchmarkScaleRGBA(b *testing.B) {
	src := image.NewRGBA(image.Rect(0, 0, 2000, 3000))
	for i := range src.Pix {
		src.Pix[i] = byte(i)
	}
	dst := image.NewRGBA(image.Rect(0, 0, 1440, 2160))
	b.SetBytes(int64(len(dst.Pix)))
	b.ReportAllocs()
	for b.Loop() {
		if err := scaleImage(b.Context(), dst, dst.Bounds(), src); err != nil {
			b.Fatal(err)
		}
	}
}

func BenchmarkAIProcessDirectML(b *testing.B) {
	dll := os.Getenv("PAPERLEAP_ONNX")
	if dll == "" {
		b.Skip("set PAPERLEAP_ONNX for DirectML benchmark")
	}
	read := func(name string) []byte {
		data, err := os.ReadFile(filepath.Join("..", "PAPERLEAP", "Assets", name))
		if err != nil {
			b.Fatal(err)
		}
		return data
	}
	ai, err := NewAI(dll, read("comic-hd.onnx"), read("spanv2-denoise.onnx"))
	if err != nil {
		b.Fatal(err)
	}
	defer ai.Close()

	src := image.NewRGBA(image.Rect(0, 0, 1200, 1800))
	for i := 0; i < len(src.Pix); i += 4 {
		v := inkEdge(i/4%60, 30, 1)
		src.Pix[i], src.Pix[i+1], src.Pix[i+2], src.Pix[i+3] = v, v, v, 255
	}
	for _, tc := range []struct {
		name string
		flag Flags
	}{{"ComicHD", ComicHD}, {"AIDenoise", AIDenoise}} {
		b.Run(tc.name, func(b *testing.B) {
			req := FullPage(0, 1800)
			req.Flags |= tc.flag
			// Warm up session initialization outside timed loop.
			if _, err := ai.Process(b.Context(), src, req); err != nil {
				b.Fatal(err)
			}
			if err := ai.Status(tc.flag == ComicHD); err != nil {
				b.Fatalf("DirectML unavailable: %v", err)
			}
			b.ResetTimer()
			b.ReportAllocs()
			for b.Loop() {
				out, err := ai.Process(b.Context(), src, req)
				if err != nil || out.Rect.Dx() != 1800 {
					b.Fatalf("process: %v", err)
				}
			}
			if err := ai.Status(tc.flag == ComicHD); err != nil {
				b.Fatalf("DirectML failed: %v", err)
			}
		})
	}
}

func BenchmarkSessionCacheHitTurn(b *testing.B) {
	dir := b.TempDir()
	data := imageFixture(b, 800, 1200, "jpg")
	for _, name := range []string{"01.jpg", "02.jpg", "03.jpg", "04.jpg"} {
		if err := os.WriteFile(filepath.Join(dir, name), data, 0600); err != nil {
			b.Fatal(err)
		}
	}
	doc, err := OpenImages(dir)
	if err != nil {
		b.Fatal(err)
	}
	s, err := NewSession(doc, Options{})
	if err != nil {
		doc.Close()
		b.Fatal(err)
	}
	defer s.Close()
	l := Layout{Width: 1280, Height: 900, DPI: 1.5, Order: ReadingOrder{Double: true, RTL: true}}
	// Warm pages 0..3 into cache.
	for _, p := range []int{0, 2} {
		t, err := s.Navigate(context.Background(), p, l, false)
		if err != nil {
			b.Fatal(err)
		}
		for u := range t.Updates {
			if u.Err != nil {
				b.Fatal(u.Err)
			}
		}
	}
	b.ResetTimer()
	b.ReportAllocs()
	page := 0
	for b.Loop() {
		page = 2 - page
		t, err := s.Navigate(b.Context(), page, l, false)
		if err != nil {
			b.Fatal(err)
		}
		for u := range t.Updates {
			if u.Err != nil || u.Frame.Anchor != page || u.Frame.CacheHits != 2 {
				b.Fatal("expected cached spread", page, u)
			}
		}
	}
}
