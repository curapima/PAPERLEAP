package reader

import (
	"bytes"
	"image"
	"image/color"
	"image/png"
	"testing"
)

func TestWICFullColorAndAlpha(t *testing.T) {
	for _, alpha := range []bool{false, true} {
		src := image.NewNRGBA(image.Rect(0, 0, 737, 519))
		for y := range src.Rect.Dy() {
			for x := range src.Rect.Dx() {
				a := byte(255)
				if alpha {
					a = byte(5*x + 3*y)
				}
				src.SetNRGBA(x, y, color.NRGBA{R: byte(x * 13), G: byte(y * 11), B: byte(x + y), A: a})
			}
		}
		var buf bytes.Buffer
		if err := png.Encode(&buf, src); err != nil {
			t.Fatal(err)
		}
		size := src.Rect.Size()
		got := decodeNativeImage(t.Context(), buf.Bytes(), size, size)
		if got == nil || got.Bounds() != src.Rect {
			t.Fatalf("missing native PNG (alpha %v)", alpha)
		}
		for y := range size.Y {
			for x := range size.X {
				want := color.RGBAModel.Convert(src.At(x, y)).(color.RGBA)
				c := color.RGBAModel.Convert(got.At(x, y)).(color.RGBA)
				if c.A != want.A || magnitude(int(c.R)-int(want.R)) > 1 || magnitude(int(c.G)-int(want.G)) > 1 || magnitude(int(c.B)-int(want.B)) > 1 {
					t.Fatalf("pixel (%d,%d) got %v want %v", x, y, c, want)
				}
			}
		}
		if decodeNativeImage(t.Context(), buf.Bytes()[:buf.Len()-1], size, size) != nil {
			t.Fatal("accepted truncated PNG")
		}
	}
}
