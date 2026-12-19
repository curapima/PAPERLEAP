package reader

import (
	"archive/zip"
	"bytes"
	"context"
	"encoding/base64"
	"encoding/binary"
	"errors"
	"fmt"
	"image"
	"image/color"
	"image/gif"
	"image/jpeg"
	"image/png"
	"io"
	"os"
	"path/filepath"
	"sync"
	"testing"

	"golang.org/x/image/bmp"
	"golang.org/x/image/tiff"
)

func imageFixture(t testing.TB, w, h int, ext string) []byte {
	t.Helper()
	im := image.NewRGBA(image.Rect(0, 0, w, h))
	for y := 0; y < h; y++ {
		for x := 0; x < w; x++ {
			im.SetRGBA(x, y, color.RGBA{uint8(x * 255 / w), uint8(y * 255 / h), 100, 255})
		}
	}
	var buf bytes.Buffer
	var err error
	switch ext {
	case "png":
		err = png.Encode(&buf, im)
	case "jpg":
		err = jpeg.Encode(&buf, im, nil)
	case "gif":
		err = gif.Encode(&buf, im, nil)
	case "bmp":
		err = bmp.Encode(&buf, im)
	case "tiff":
		err = tiff.Encode(&buf, im, nil)
	case "webp":
		// A lossless 60x90 solid color WebP.
		data, e := base64.StdEncoding.DecodeString("UklGRiQAAABXRUJQVlA4TBcAAAAvO0AWAAdQqCLXo/8BICH8ny9F9D91BgA=")
		if e != nil {
			t.Fatal(e)
		}
		return data
	default:
		t.Fatal(ext)
	}
	if err != nil {
		t.Fatal(err)
	}
	return buf.Bytes()
}

func TestImageFormatsAndTiles(t *testing.T) {
	for _, format := range []string{"png", "jpg", "gif", "bmp", "tiff", "webp"} {
		t.Run(format, func(t *testing.T) {
			encoded := imageFixture(t, 60, 90, format)
			size, err := ImageSize(encoded)
			if err != nil || size != (Size{60, 90}) {
				t.Fatalf("size %v, %v", size, err)
			}
			req := FullPage(0, 256)
			full, err := DecodeImage(t.Context(), encoded, req)
			if err != nil || full.Bounds() != image.Rect(0, 0, 256, 384) {
				t.Fatalf("full image: %v", err)
			}
			req.Purpose = Tile
			req.Region = Region{.5, 0, .5, 1}
			tile, err := DecodeImage(t.Context(), encoded, req)
			if err != nil || tile.Bounds() != image.Rect(0, 0, 128, 384) {
				t.Fatalf("tile: %v", err)
			}
			for y := range tile.Bounds().Dy() {
				if !bytes.Equal(tile.Pix[y*tile.Stride:(y+1)*tile.Stride], full.Pix[y*full.Stride+128*4:(y+1)*full.Stride]) {
					t.Fatalf("tile and full page differ at row %d", y)
				}
			}
		})
	}
}

func TestLossyWebPChapterLevels(t *testing.T) {
	// 128x32 VP8 strips of black, white, middle gray and red, encoded at
	// quality 95 with and without an alpha plane. Sample away from edges.
	for _, tc := range []struct {
		name, data string
		alpha      uint8
	}{
		{"opaque", "UklGRl4AAABXRUJQVlA4IFIAAACwBACdASqAACAAPhkKhEGhBcKTAAQAYSzhDgAcYD8AP0AARdq00NcvY7emFqAAAP75SBL8AukkufWP//45k3MMT/jm3//+LCeBxRkf/iogAAAA", 255},
		{"transparent", "UklGRogAAABXRUJQVlA4WAoAAAAQAAAAfwAAHwAAQUxQSBAAAAABB1DAiAgACeH/ey2i/6kfVlA4IFIAAACwBACdASqAACAAPhkKhEGhBcKTAAQAYSzhDgAcYD8AP0AARdq00NcvY7emFqAAAP75SBL8AukkufWP//45k3MMT/jm3//+LCeBxRkf/iogAAAA", 128},
	} {
		t.Run(tc.name, func(t *testing.T) {
			data, err := base64.StdEncoding.DecodeString(tc.data)
			if err != nil {
				t.Fatal(err)
			}
			chapter, err := NewChapter([]Size{{}}, func(context.Context, int, Priority) ([]byte, error) {
				return data, nil
			}, ChapterOptions{})
			if err != nil {
				t.Fatal(err)
			}
			defer chapter.Close()
			a, gray := tc.alpha, tc.alpha/2
			want := []color.RGBA{{0, 0, 0, a}, {a, a, a, a}, {gray, gray, gray, a}, {a, 0, 0, a}}
			for _, width := range []int{128, 256} {
				img, err := chapter.Render(t.Context(), FullPage(0, width))
				if err != nil {
					t.Fatal(err)
				}
				for i, c := range want {
					got := img.RGBAAt((2*i+1)*width/8, width/8)
					if got.A != c.A || magnitude(int(got.R)-int(c.R)) > 2 ||
						magnitude(int(got.G)-int(c.G)) > 2 || magnitude(int(got.B)-int(c.B)) > 2 {
						t.Errorf("width %d strip %d: got %v, want %v ±2", width, i, got, c)
					}
				}
			}
		})
	}
}

func TestFullRangeImagesKeepDecodedLevels(t *testing.T) {
	for _, format := range []string{"jpg", "png", "webp"} { // VP8L WebP
		data := imageFixture(t, 128, 128, format)
		src, _, err := image.Decode(bytes.NewReader(data))
		if err != nil {
			t.Fatal(err)
		}
		img, err := DecodeImage(t.Context(), data, FullPage(0, 128))
		if err != nil {
			t.Fatal(err)
		}
		for _, pt := range []image.Point{{8, 8}, {64, 64}, {120, 120}} {
			want := color.RGBAModel.Convert(src.At(pt.X*src.Bounds().Dx()/128, pt.Y*src.Bounds().Dy()/128))
			if got := img.RGBAAt(pt.X, pt.Y); got != want {
				t.Fatalf("%s at %v: got %v, want %v", format, pt, got, want)
			}
		}
	}
}

func TestImageBoundsAndCancellation(t *testing.T) {
	req := FullPage(0, 128)
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	if _, err := DecodeImage(ctx, nil, req); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
	bad := imageFixture(t, 2, 2, "bmp")
	binary.LittleEndian.PutUint32(bad[18:], 100_000)
	binary.LittleEndian.PutUint32(bad[22:], 100_000)
	if _, err := DecodeImage(t.Context(), bad, req); !errors.Is(err, ErrTooLarge) {
		t.Fatal(err)
	}
	if _, err := DecodeImage(t.Context(), []byte("bad page"), req); err == nil {
		t.Fatal("bad data accepted")
	}
	req.Width = 262144
	req.Region = Region{.5, .5, 1. / 1024, 1. / 1024}
	tile, err := DecodeImage(t.Context(), imageFixture(t, 64, 64, "png"), req)
	if err != nil || tile.Bounds() != image.Rect(0, 0, 256, 256) {
		t.Fatalf("high zoom: %v", err)
	}
}

func TestNaturalPageOrder(t *testing.T) {
	for _, pair := range [][2]string{
		{"第2卷.PDF", "第10卷.pdf"},
		{"第２卷.PDF", "第１０卷.pdf"},
		{"10.png", "３.png"},
		{"B/1.jpg", "A/001.jpg"},
		{"z\\page9.png", "a/page11.png"},
		{"9.png", "80000000000000000000000000000000.png"},
	} {
		if NaturalCompare(pair[0], pair[1]) >= 0 || NaturalCompare(pair[1], pair[0]) <= 0 {
			t.Fatal(pair)
		}
	}
	if NaturalCompare("Folder/Book2.jpg", "book2.JPG") != 0 {
		t.Fatal("case or directory affects order")
	}
}

func TestImageNativeAIDimensions(t *testing.T) {
	data := imageFixture(t, 201, 300, "jpg")
	req := FullPage(0, 379)
	req.Height = 566
	req.Flags |= ComicHD
	plain, err := DecodeImage(t.Context(), data, req)
	if err != nil || plain.Bounds() != image.Rect(0, 0, 379, 566) {
		t.Fatalf("display: %v", err)
	}
	req.nativeInput = true
	native, err := DecodeImage(t.Context(), data, req)
	if err != nil || native.Bounds() != image.Rect(0, 0, 201, 300) {
		t.Fatalf("native: %v", err)
	}
	req.Purpose = Thumbnail
	thumb, err := DecodeImage(t.Context(), data, req)
	if err != nil || thumb.Bounds().Dx() != 379 {
		t.Fatalf("thumbnail: %v", err)
	}
}

func TestImageScaleUsesConsistentCoordinatesAcrossStrips(t *testing.T) {
	data := imageFixture(t, 320, 480, "png")
	req := FullPage(0, 1024)
	full, err := DecodeImage(t.Context(), data, req)
	if err != nil {
		t.Fatal(err)
	}
	req.Region = Region{0, 0.5, 1, 0.5}
	req.Purpose = Tile
	bottom, err := DecodeImage(t.Context(), data, req)
	if err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(bottom.Pix, full.Pix[full.Stride*768:]) {
		t.Fatal("high zoom tile differs from bottom of full page")
	}
}

func TestImageDownsamplePreservesThinStrokes(t *testing.T) {
	source := image.NewRGBA(image.Rect(0, 0, 512, 512))
	for y := range 512 {
		for x := range 512 {
			c := uint8(255)
			if x%4 == 0 {
				c = 0
			}
			source.SetRGBA(x, y, color.RGBA{c, c, c, 255})
		}
	}
	var buf bytes.Buffer
	if err := png.Encode(&buf, source); err != nil {
		t.Fatal(err)
	}
	result, err := DecodeImage(t.Context(), buf.Bytes(), FullPage(0, 128))
	if err != nil {
		t.Fatal(err)
	}
	if r := result.RGBAAt(64, 64).R; r < 189 || r > 193 {
		t.Fatalf("expected darkened pixel, got %d", r)
	}
}

func TestImageArchiveChecksumAndClosedMetadata(t *testing.T) {
	var d imageDocument
	d.seven = &sevenCache{gate: make(chan struct{}, 1), budget: 2048}
	s := new(solidStream)
	data := imageFixture(t, 8, 8, "png")
	for i := range 2 {
		if err := d.addMember(fmt.Sprintf("%d.png", i), uint64(len(data)), func() (io.ReadCloser, error) {
			return io.NopCloser(bytes.NewReader(data)), nil
		}, s); err != nil {
			t.Fatal(err)
		}
	}
	d.pages[0].crc = 1
	if _, err := d.Size(t.Context(), 0); !errors.Is(err, zip.ErrChecksum) {
		t.Fatal(err)
	}
	if d.pages[0].cached != nil {
		t.Fatal("corrupt member retained")
	}
	if _, err := d.Render(t.Context(), FullPage(1, 128)); err != nil {
		t.Fatal(err)
	}
	if err := d.Close(); err != nil {
		t.Fatal(err)
	}
	if err := d.WarmMetadata(t.Context(), 0); !errors.Is(err, ErrClosed) {
		t.Fatal(err)
	}
}

func writeImageFixture(t *testing.T, path string, data []byte) {
	t.Helper()
	if err := os.WriteFile(path, data, 0600); err != nil {
		t.Fatal(err)
	}
}

func TestImageFolderAndZIPConcurrent(t *testing.T) {
	root := t.TempDir()
	path := filepath.Join(root, "book.cbz")
	var buf bytes.Buffer
	z := zip.NewWriter(&buf)
	for i := 24; i > 0; i-- {
		data := imageFixture(t, 120+i, 60, "bmp")
		name := fmt.Sprintf("page%d.BMP", i)
		writeImageFixture(t, filepath.Join(root, name), data)
		w, err := z.Create("nested/" + name)
		if err != nil {
			t.Fatal(err)
		}
		if _, err = w.Write(data); err != nil {
			t.Fatal(err)
		}
	}
	if _, err := z.Create("readme.txt"); err != nil {
		t.Fatal(err)
	}
	if err := z.Close(); err != nil {
		t.Fatal(err)
	}
	writeImageFixture(t, path, buf.Bytes())
	for _, source := range []string{root, path, filepath.Join(root, "page1.BMP")} {
		d, err := OpenImages(source)
		if err != nil {
			t.Fatal(err)
		}
		want := 24
		if IsImage(source) {
			want = 1
		}
		if d.Count() != want {
			t.Fatalf("count %d", d.Count())
		}
		var work sync.WaitGroup
		work.Go(func() {
			if err := d.(*imageDocument).WarmMetadata(t.Context(), 1); err != nil {
				t.Error(err)
			}
		})
		for i := range want {
			work.Go(func() {
				size, err := d.Size(t.Context(), i)
				if err != nil || size.Width != float64(121+i) {
					t.Errorf("page %d: %v %v", i, size, err)
				}
				im, err := d.Render(t.Context(), FullPage(i, 128))
				if err != nil || im.Bounds().Dx() != 128 {
					t.Errorf("page %d: %v", i, err)
				}
			})
		}
		work.Wait()
		if _, err := d.Size(t.Context(), want); !errors.Is(err, ErrPage) {
			t.Fatal(err)
		}
		if err := d.Close(); err != nil {
			t.Fatal(err)
		}
		if _, err := d.Render(t.Context(), FullPage(0, 128)); !errors.Is(err, ErrClosed) {
			t.Fatal(err)
		}
		if err := d.Close(); err != nil {
			t.Fatal(err)
		}
	}
}

func TestImageSolidSevenZipReverseOrder(t *testing.T) {
	// bsdtar -caf test.7z pages/10.bmp info.txt pages/2.bmp pages/3.bmp
	const archive = "N3q8ryccAAOhtKLP6QAAAAAAAAAiAAAAAAAAAA6Q7rcAIRNOMh8GoME2nyH/MjYC3KJisr2kS9Mt5P6JBe6CA/0RF7pmDgJDDaQODjp+RFmkRFOD8n3kHrvUG+egWvaMUeC8Y70qzf///OG9QAAAgTMHrg/Smro9QMCQ00PE4fnosgBZKTaKoqihLSNJsk07R87vR+tMvLZ91cbnV/u1ea0/raUK6ksEQziFE1sB0gQ3SP2+CtdpYPxvnaZ92qjyBmLbDHMOfw4RN8uMflgzlpiA/dqcsZa8Rvv7tL2E6+NWhJajrrVIYfTVY+lfS9aUyo6FPBlOmJHFwTT59rslnE8BrJf+8SJeABcGTQEJgJwABwsBAAEjAwEBBV0AAIAADIEbCgEj80HlAAA="
	data, err := base64.StdEncoding.DecodeString(archive)
	if err != nil {
		t.Fatal(err)
	}
	path := filepath.Join(t.TempDir(), "book.7z")
	writeImageFixture(t, path, data)
	d, err := OpenImages(path)
	if err != nil {
		t.Fatal(err)
	}
	defer d.Close()
	if d.Count() != 3 {
		t.Fatalf("count %d", d.Count())
	}
	sizes := []Size{{12, 6}, {9, 3}, {20, 10}}
	for _, i := range []int{0, 1, 2, 1, 0, 2} {
		s, err := d.Size(t.Context(), i)
		if err != nil || s != sizes[i] {
			t.Fatalf("size %d: %v %v", i, s, err)
		}
		frame, err := d.Render(t.Context(), FullPage(i, 128))
		if err != nil || frame.Bounds().Dx() != 128 {
			t.Fatalf("render %d: %v", i, err)
		}
	}
}

func TestImageSevenZipBoundedRewind(t *testing.T) {
	c := sevenCache{gate: make(chan struct{}, 1), budget: 2}
	stream := new(solidStream)
	var d imageDocument
	var reads int
	for i := range 4 {
		if err := d.addMember("p.jpg", 1, func() (io.ReadCloser, error) {
			reads++
			return io.NopCloser(bytes.NewReader([]byte{byte(i)})), nil
		}, stream); err != nil {
			t.Fatal(err)
		}
	}
	for _, i := range []int{3, 2, 0, 1} {
		data, err := c.extract(t.Context(), d.pages[i])
		if err != nil || int(data[0]) != i || c.used > 2 {
			t.Fatalf("index %d: %v %v", i, data, err)
		}
	}
	if reads != 6 {
		t.Fatalf("expected one forward pass plus rewind, got %d reads", reads)
	}
	if err := d.addMember("bad.jpg", maxImageBytes+1, nil, nil); !errors.Is(err, ErrTooLarge) {
		t.Fatal(err)
	}
}

func TestImageConcurrentCloseAndMetadata(t *testing.T) {
	path := filepath.Join(t.TempDir(), "1.png")
	writeImageFixture(t, path, imageFixture(t, 45, 60, "png"))
	d, err := OpenImages(path)
	if err != nil {
		t.Fatal(err)
	}
	var wg sync.WaitGroup
	begin := make(chan struct{})
	check := func(err error) {
		if err != nil && !errors.Is(err, ErrClosed) {
			t.Errorf("unexpected document state: %v", err)
		}
	}
	for range 8 {
		wg.Go(func() {
			<-begin
			check(d.(*imageDocument).WarmMetadata(t.Context(), 0))
			_, err := d.Size(t.Context(), 0)
			check(err)
			_, err = d.Render(t.Context(), FullPage(0, 128))
			check(err)
		})
	}
	wg.Go(func() { <-begin; check(d.Close()) })
	close(begin)
	wg.Wait()
	if _, err := d.Size(t.Context(), 0); !errors.Is(err, ErrClosed) {
		t.Fatal(err)
	}
}

func TestImageArchiveRejectsTruncatedAndOversizedStreams(t *testing.T) {
	p := imagePage{length: 3}
	for _, data := range []string{"xy", "abcd"} {
		p.open = func() (io.ReadCloser, error) { return io.NopCloser(bytes.NewReader([]byte(data))), nil }
		if _, err := p.read(t.Context()); err == nil {
			t.Errorf("accepted stream of %d bytes", len(data))
		}
	}
	gate := sevenCache{gate: make(chan struct{}, 1)}
	gate.gate <- struct{}{}
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	if _, err := gate.extract(ctx, &p); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
}
