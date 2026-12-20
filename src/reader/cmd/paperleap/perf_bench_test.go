package main

import (
	"image"
	"image/color"
	"image/draw"
	"testing"
)

func BenchmarkVinylBackdrop(b *testing.B) {
	src := image.NewRGBA(image.Rect(0, 0, 360, 520))
	draw.Draw(src, src.Bounds(), image.NewUniform(color.RGBA{R: 180, G: 110, B: 85, A: 255}), image.Point{}, draw.Src)
	for y := 40; y < 480; y += 8 {
		for x := 30; x < 330; x++ {
			src.SetRGBA(x, y, color.RGBA{R: 25, G: 25, B: 25, A: 255})
		}
	}
	for _, tc := range []struct {
		name string
		size vinylSize
	}{
		{"1080p", vinylSize{1920, 1080, 1.25}},
		{"4K", vinylSize{3840, 2160, 1.5}},
	} {
		b.Run(tc.name, func(b *testing.B) {
			b.SetBytes(int64(tc.size.w * tc.size.h * 4))
			b.ReportAllocs()
			for b.Loop() {
				out := vinyl(b.Context(), src, tc.size)
				if out == nil {
					b.Fatal("nil vinyl")
				}
			}
		})
	}
}
