package reader

import (
	"bytes"
	"context"
	"image"
	"image/jpeg"
	"math"
	"runtime"
	"sync"
	"syscall"
	"testing"

	"golang.org/x/sys/windows"
)

func TestWICJPEGNativeScale(t *testing.T) {
	data := imageFixture(t, 2048, 1536, "jpg")
	for _, factor := range []int{2, 4, 8} {
		target := image.Pt(2048/factor, 1536/factor)
		src := reducedJPEG(t.Context(), data, image.Pt(2048, 1536), target)
		if src == nil {
			t.Fatalf("no WIC decode at reduction %d", factor)
		}
		if src.Bounds().Size() != target {
			t.Fatalf("got %s, want %s", src.Bounds().Size(), target)
		}
	}
}

func TestWICJPEGGray(t *testing.T) {
	gray := image.NewGray(image.Rect(0, 0, 1536, 1024))
	for i := range gray.Pix {
		gray.Pix[i] = 100
	}
	var buf bytes.Buffer
	if err := jpeg.Encode(&buf, gray, nil); err != nil {
		t.Fatal(err)
	}
	src := reducedJPEG(t.Context(), buf.Bytes(), gray.Bounds().Size(), image.Pt(384, 256))
	if src == nil {
		t.Fatal("no WIC grayscale")
	}
	r, g, b, a := src.At(10, 10).RGBA()
	if r != g || g != b || a != 65535 || r>>8 < 98 || r>>8 > 102 {
		t.Fatalf("unexpected grayscale %d %d %d %d", r, g, b, a)
	}
}

func TestWICFallbackOnMalformedOrCanceled(t *testing.T) {
	data := imageFixture(t, 1500, 900, "jpg")
	size, target := image.Pt(1500, 900), image.Pt(300, 180)
	if reducedJPEG(t.Context(), data[:len(data)-2], size, target) != nil {
		t.Fatal("accepted truncated JPEG")
	}
	if _, err := DecodeImage(t.Context(), data[:len(data)/2], FullPage(0, 300)); err == nil {
		t.Fatal("truncated image was rendered")
	}
	if reducedJPEG(t.Context(), data, image.Pt(994, 1094), target) != nil {
		t.Fatal("accepted dimensions inconsistent with the JPEG frame")
	}
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	if reducedJPEG(ctx, data, size, target) != nil {
		t.Fatal("accepted canceled JPEG")
	}
}

func TestWICJPEGMatchesReference(t *testing.T) {
	data := imageFixture(t, 2049, 1537, "jpg")
	// A trailing pad suppresses the native shortcut while keeping identical
	// JPEG content for the portable decoder.
	padded := append(bytes.Clone(data), 0)
	if reducedJPEG(t.Context(), data, image.Pt(2049, 1537), image.Pt(423, 318)) == nil {
		t.Fatal("could not reduce odd-sized JPEG")
	}
	for _, region := range []Region{FullRegion(), {.25, .25, .5, .5}} {
		req := FullPage(0, 423)
		req.Region = region
		got, err := DecodeImage(t.Context(), data, req)
		if err != nil {
			t.Fatal(err)
		}
		want, err := DecodeImage(t.Context(), padded, req)
		if err != nil {
			t.Fatal(err)
		}
		if got.Bounds() != want.Bounds() {
			t.Fatalf("geometry %s != %s", got.Bounds(), want.Bounds())
		}
		var sum float64
		for i, v := range got.Pix {
			if i%4 == 3 && v != 255 {
				t.Fatal("lost opacity")
			}
			sum += math.Abs(float64(v) - float64(want.Pix[i]))
		}
		if mean := sum / float64(len(got.Pix)); mean > 3 {
			t.Fatalf("mean channel deviation %.2f", mean)
		}
	}
}

func TestWICJPEGConcurrent(t *testing.T) {
	data := imageFixture(t, 1152, 1024, "jpg")
	var wg sync.WaitGroup
	for range 4 {
		wg.Go(func() {
			for range 3 {
				im := reducedJPEG(t.Context(), data, image.Pt(1152, 1024), image.Pt(288, 256))
				if im == nil || im.Bounds().Size() != image.Pt(288, 256) {
					t.Errorf("concurrent WIC decode failed")
				}
			}
		})
	}
	wg.Wait()
}

func TestWICLeavesExistingSTAAlone(t *testing.T) {
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	if err := windows.CoInitializeEx(0, windows.COINIT_APARTMENTTHREADED); err != nil && err != syscall.Errno(1) {
		t.Skip(err)
	}
	defer windows.CoUninitialize()
	data := imageFixture(t, 1152, 1024, "jpg")
	if reducedJPEG(t.Context(), data, image.Pt(1152, 1024), image.Pt(288, 256)) != nil {
		t.Error("expected fallback with incompatible COM apartment")
	}
	if _, err := DecodeImage(t.Context(), data, FullPage(0, 288)); err != nil {
		t.Fatal(err)
	}
}

func BenchmarkJPEGDownscale(b *testing.B) {
	data := imageFixture(b, 4096, 3072, "jpg")
	padded := append(bytes.Clone(data), 0)
	req := FullPage(0, 1024)
	for _, test := range []struct {
		name  string
		bytes []byte
	}{{"WIC", data}, {"Portable", padded}} {
		b.Run(test.name, func(b *testing.B) {
			b.ReportAllocs()
			for b.Loop() {
				img, err := DecodeImage(b.Context(), test.bytes, req)
				if err != nil || img.Bounds() != image.Rect(0, 0, 1024, 768) {
					b.Fatalf("decode: %v", err)
				}
			}
		})
	}
}
