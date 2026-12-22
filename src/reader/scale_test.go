package reader

import (
	"bytes"
	"context"
	"errors"
	"image"
	"image/color"
	"testing"

	"golang.org/x/image/draw"
)

func TestParallelScalingMatchesReferenceAndTiles(t *testing.T) {
	// The source has padded rows and a nonzero origin. Check interpolation
	// against x/image as well as exact full vs clipped destination agreement.
	rect := image.Rect(3, 5, 76, 108)
	padded := image.Rect(0, 0, 83, 111)
	rgba := image.NewRGBA(padded).SubImage(rect).(*image.RGBA)
	nrgba := image.NewNRGBA(padded).SubImage(rect).(*image.NRGBA)
	gray := image.NewGray(padded).SubImage(rect).(*image.Gray)
	for y := rect.Min.Y; y < rect.Max.Y; y++ {
		for x := rect.Min.X; x < rect.Max.X; x++ {
			c := color.NRGBA{byte(x * 13), byte(y * 17), byte(x * y), byte(11*x + 7*y)}
			rgba.Set(x, y, c)
			nrgba.SetNRGBA(x, y, c)
			gray.SetGray(x, y, color.Gray{Y: byte(x*31 + y*17)})
		}
	}
	ycc := image.NewYCbCr(padded, image.YCbCrSubsampleRatio420).SubImage(rect).(*image.YCbCr)
	for i := range ycc.Y {
		ycc.Y[i] = byte(i * 13)
	}
	for i := range ycc.Cb {
		ycc.Cb[i] = byte(70 + i%121)
		ycc.Cr[i] = byte(40 + i%149)
	}
	for name, src := range map[string]image.Image{"RGBA": rgba, "NRGBA": nrgba, "Gray": gray, "YCbCr": ycc} {
		t.Run(name, func(t *testing.T) {
			for _, target := range []image.Rectangle{image.Rect(0, 0, 47, 67), image.Rect(0, 0, 601, 773)} {
				got, want := image.NewRGBA(target), image.NewRGBA(target)
				if err := scaleImage(t.Context(), got, target, src); err != nil {
					t.Fatal(err)
				}
				draw.ApproxBiLinear.Scale(want, target, src, rect, draw.Src, nil)
				for i, v := range got.Pix {
					if delta := magnitude(int(v) - int(want.Pix[i])); delta > 3 {
						t.Fatalf("channel %d got %d want %d", i, v, want.Pix[i])
					}
				}
				offset := image.Pt(13, 9)
				tile := image.NewRGBA(target.Sub(offset).Intersect(target))
				if err := scaleImage(t.Context(), tile, target.Sub(offset), src); err != nil {
					t.Fatal(err)
				}
				for y := range tile.Rect.Dy() {
					start := got.PixOffset(offset.X, offset.Y+y)
					if !bytes.Equal(tile.Pix[y*tile.Stride:][:tile.Stride], got.Pix[start:][:tile.Stride]) {
						t.Fatal("tile differs at row", y)
					}
				}
				if src == gray {
					scaled := image.NewGray(target)
					if err := scaleGray(t.Context(), scaled, gray); err != nil {
						t.Fatal(err)
					}
					for i, g := range scaled.Pix {
						if got.Pix[4*i] != g || got.Pix[4*i+3] != 255 {
							t.Fatal("gray expansion differs", i)
						}
					}
				}
			}
		})
	}
}

func TestScalingCancellationAndBoxFilter(t *testing.T) {
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	img := image.NewRGBA(image.Rect(0, 0, 2, 2))
	copy(img.Pix, []byte{255, 0, 0, 255, 0, 128, 0, 128, 0, 0, 64, 64, 0, 0, 0, 0})
	if err := scaleImage(ctx, img, img.Rect, img); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
	half, err := halveImage(t.Context(), img)
	if err != nil || !bytes.Equal(half.Pix, []byte{64, 32, 16, 112}) {
		t.Fatal(half, err)
	}
}

func TestHDCorrectionFractionalCoverage(t *testing.T) {
	src := image.NewGray(image.Rect(0, 0, 13, 12)).SubImage(image.Rect(1, 2, 11, 10)).(*image.Gray)
	for i := range src.Pix {
		src.Pix[i] = 128
	}
	// The +80 impulse straddles the 2.5-column, 8/3-row boundary.
	// The -80 impulse lies entirely in the last display pixel.
	src.Pix[2*src.Stride+2] += 80
	src.Pix[7*src.Stride+9] -= 80
	dst := image.NewGray(image.Rect(0, 0, 4, 3))
	if err := reduceHDCorrection(t.Context(), dst, src); err != nil {
		t.Fatal(err)
	}
	want := []byte{132, 132, 128, 128, 130, 130, 128, 128, 128, 128, 128, 116}
	if !bytes.Equal(dst.Pix, want) {
		t.Fatalf("got %v, want %v", dst.Pix, want)
	}
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	if err := reduceHDCorrection(ctx, dst, src); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
}

func BenchmarkHDDownscale(b *testing.B) {
	src := image.NewGray(image.Rect(0, 0, 2400, 3600))
	dst := image.NewGray(image.Rect(0, 0, 855, 1283))
	for i := range src.Pix {
		src.Pix[i] = byte(96 + i%65)
	}
	for _, tc := range []struct {
		name  string
		scale func(context.Context, *image.Gray, *image.Gray) error
	}{{"Bilinear", scaleGray}, {"Area", reduceHDCorrection}} {
		b.Run(tc.name, func(b *testing.B) {
			b.ReportAllocs()
			for b.Loop() {
				if err := tc.scale(b.Context(), dst, src); err != nil {
					b.Fatal(err)
				}
			}
		})
	}
}

func TestSharpenBandsMatchSingleWorker(t *testing.T) {
	for _, tc := range []struct{ w, h, step, spacing int }{{601, 911, 1, 1}, {1281, 1301, 4, 2}} {
		w, h, step := tc.w, tc.h, tc.step
		stride := w*step + 13
		src := make([]byte, stride*h)
		for y := range h {
			for x := range w {
				i := y*stride + x*step
				v := inkEdge((x+y/9)%51, 24, tc.spacing)
				src[i] = v
				if step == 4 {
					src[i+1], src[i+2], src[i+3] = v, v, 255
				}
			}
		}
		got, want := bytes.Clone(src), bytes.Clone(src)
		if err := sharpenBand(t.Context(), want, w, h, stride, step, tc.spacing, 0, h, nil, nil); err != nil {
			t.Fatal(err)
		}
		if err := sharpen(t.Context(), got, w, h, stride, step); err != nil {
			t.Fatal(err)
		}
		if bytes.Equal(src, want) || !bytes.Equal(got, want) {
			t.Fatal("unchanged", bytes.Equal(src, want), "mismatch", !bytes.Equal(got, want), tc)
		}
	}
}
