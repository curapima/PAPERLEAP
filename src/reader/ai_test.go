package reader

import (
	"bytes"
	"context"
	"errors"
	"image"
	"image/color"
	"os"
	"path/filepath"
	"runtime"
	"testing"
)

type testTileRunner struct {
	call          func([]byte, []byte) error
	calls, closes int
	input, output []byte
}

func (r *testTileRunner) buffers() ([]byte, []byte) {
	if r.input == nil {
		r.input, r.output = make([]byte, aiInput*aiInput), make([]byte, aiOutput*aiOutput)
	}
	return r.input, r.output
}

func (r *testTileRunner) run() error {
	r.calls++
	return r.call(r.input, r.output)
}

func (r *testTileRunner) Close() error {
	r.closes++
	return nil
}

func TestAITilesReflectAndJoinPartialEdges(t *testing.T) {
	// Exercise the corner where four tiles meet and a nonzero subimage origin.
	w, h := aiTile+29, aiTile+1
	src := image.NewRGBA(image.Rect(0, 0, w+8, h+6)).SubImage(image.Rect(3, 4, w+3, h+4)).(*image.RGBA)
	val := func(x, y int) byte { return byte(x + 17*y) }
	for y := 0; y < h; y++ {
		for x := 0; x < w; x++ {
			v := val(x, y)
			src.SetRGBA(x+3, y+4, color.RGBA{v, v, v, 255})
		}
	}
	tile := 0
	fake := &testTileRunner{call: func(input, output []byte) error {
		if tile == 0 && input[0] != val(aiBorder, aiBorder) {
			t.Fatalf("incorrect reflection at origin: %d", input[0])
		}
		if tile == 3 && input[(aiBorder+1)*aiInput+aiBorder+29] != val(w-2, h-2) {
			t.Fatal("incorrect reflection past the last pixel")
		}
		tile++
		for i := range output {
			output[i] = input[(i/aiOutput/2+aiBorder)*aiInput+i%aiOutput/2+aiBorder]
		}
		return nil
	}}
	a := &AI{denoise: aiModel{runner: fake}}
	req := FullPage(0, w*2)
	req.Flags |= AIDenoise
	dst, err := a.Process(context.Background(), src, req)
	if err != nil {
		t.Fatal(err)
	}
	if dst.Rect != image.Rect(0, 0, 2*w, 2*h) || fake.calls != 4 {
		t.Fatalf("bounds %v, calls %d", dst.Rect, fake.calls)
	}
	for y := 0; y < h*2; y++ {
		for x := 0; x < w*2; x++ {
			v := val(x/2, y/2)
			if dst.RGBAAt(x, y) != (color.RGBA{v, v, v, 255}) {
				t.Fatalf("seam at (%d,%d)", x, y)
			}
		}
	}
	if err := errors.Join(a.Close(), a.Close()); err != nil || fake.closes != 1 {
		t.Fatalf("close %v, count %d", err, fake.closes)
	}
	if _, err := a.Process(context.Background(), src, req); !errors.Is(err, ErrClosed) {
		t.Fatalf("after close: %v", err)
	}
}

func TestAICorrectionPreservesColorsAndTransparency(t *testing.T) {
	pixels := []byte{212, 80, 40, 255, 200, 18, 4, 255, 255, 220, 150, 255, 90, 68, 22, 112}
	want := []byte{244, 112, 72, 255, 197, 15, 1, 255, 255, 220, 150, 255, 90, 68, 22, 112}
	if err := aiApplyLuma(context.Background(), pixels, []byte{180, 70, 160, 180}, true); err != nil || !bytes.Equal(pixels, want) {
		t.Fatalf("correction %v, %v", pixels, err)
	}
	s := image.NewRGBA(image.Rect(0, 0, 16, 16))
	for i := range s.Pix {
		s.Pix[i] = 255
	}
	s.Pix[4] = 0
	g, col, err := aiReadLuma(context.Background(), s, true)
	if err != nil || !col || g == nil || g.Pix[1] >= 255 {
		t.Fatal("small stamp disabled denoising")
	}
}

func TestAIBypassBeforeReadback(t *testing.T) {
	if _, err := NewAI("relative.dll", nil, nil); !errors.Is(err, ErrInvalid) {
		t.Fatal(err)
	}
	a, _ := NewAI("", nil, nil)
	defer a.Close()
	ctx := context.Background()
	req := FullPage(0, 4096)
	req.Flags |= ComicHD
	for _, rect := range []image.Rectangle{image.Rect(0, 0, 800, 1000), image.Rect(0, 0, 4096, 4096)} {
		src := &image.RGBA{Rect: rect}
		dst, err := a.Process(ctx, src, req)
		if err != nil || dst != src {
			t.Fatalf("bypass %v: %v", rect, err)
		}
	}
	src := image.NewRGBA(image.Rect(0, 0, 128, 128))
	req = FullPage(0, 128)
	req.Flags |= AIDenoise
	if dst, err := a.Process(ctx, src, req); err != nil || dst != src {
		t.Fatal("transparent page was filtered")
	}
	req.Width = 256
	if dst, err := a.Process(ctx, src, req); err != nil || dst.Rect.Dx() != 256 {
		t.Fatal("color bypass must honor requested dimensions")
	}
	req.Flags |= ComicHD
	req.Purpose = Thumbnail
	if dst, err := a.Process(ctx, src, req); err != nil || dst != src {
		t.Fatal("thumbnail was filtered")
	}
}

func TestAICancellationAndIsolatedFailure(t *testing.T) {
	src := image.NewRGBA(image.Rect(0, 0, aiTile+1, 2))
	for i := range src.Pix {
		src.Pix[i] = 255
	}
	req := FullPage(0, aiTile+1)
	req.Flags |= ComicHD | AIDenoise
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	fake := &testTileRunner{call: func([]byte, []byte) error { cancel(); return nil }}
	a := &AI{hd: aiModel{runner: fake}}
	defer a.Close()
	for i := 0; i < 2; i++ {
		if _, err := a.Process(ctx, src, req); !errors.Is(err, context.Canceled) {
			t.Fatalf("cancellation %v", err)
		}
	}
	if fake.calls != 1 || a.Status(true) != nil {
		t.Fatal("canceled inference disabled the model or continued after cancellation")
	}
	failure := errors.New("device lost")
	fake.call = func([]byte, []byte) error { return failure }
	for i := 0; i < 2; i++ {
		if dst, err := a.Process(context.Background(), src, req); err != nil || !bytes.Equal(dst.Pix, src.Pix) {
			t.Fatalf("fallback %v", err)
		}
	}
	if fake.calls != 2 || fake.closes != 1 || !errors.Is(a.Status(true), failure) || a.Status(false) != nil {
		t.Fatal("failed model was not isolated or retried")
	}
}

func checkHDStroke(t *testing.T, a *AI) {
	t.Helper()
	const w, h = 413, 64
	src := image.NewRGBA(image.Rect(0, 0, w, h))
	edge := []byte{25, 28, 43, 87, 159, 203, 218, 221}
	for y := 0; y < h; y++ {
		for x := 1; x < w; x++ {
			v := edge[min(7, max(0, x-380))]
			src.SetRGBA(x, y, color.RGBA{v + 15, v, v - 20, 255})
		}
	}
	before := bytes.Clone(src.Pix)
	req := FullPage(0, w)
	req.Flags |= ComicHD
	dst, err := a.Process(context.Background(), src, req)
	if err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(before, src.Pix) {
		t.Fatal("source mutated")
	}
	row := w * 30 * 4
	mid := row + aiTile*4 + 1
	if !bytes.Equal(dst.Pix[row:row+100], before[row:row+100]) || !bytes.Equal(dst.Pix[len(before)-100:], before[len(before)-100:]) {
		t.Fatal("flat fill changed")
	}
	p := dst.Pix
	if int(p[mid])-int(p[mid-4]) <= int(before[mid])-int(before[mid-4]) || p[mid-1]-p[mid] != 15 || p[mid]-p[mid+1] != 20 {
		t.Fatalf("soft stroke contrast/chroma failed: %v -> %v", before[mid-5:mid+2], p[mid-5:mid+2])
	}
}

func TestAISharpenWithoutGPU(t *testing.T) {
	a, _ := NewAI("", nil, nil)
	defer a.Close()
	checkHDStroke(t, a)
}

// Set PAPERLEAP_ONNX to the absolute path to the DirectML build of
// onnxruntime.dll. A silent fallback must fail this integration test.
func TestAIDirectML(t *testing.T) {
	dll := os.Getenv("PAPERLEAP_ONNX")
	if dll == "" {
		t.Skip("set PAPERLEAP_ONNX for the DirectML integration test")
	}
	read := func(name string) []byte {
		data, err := os.ReadFile(filepath.Join("..", "PAPERLEAP", "Assets", name))
		if err != nil {
			t.Fatal(err)
		}
		return data
	}
	a, err := NewAI(dll, read("comic-hd.onnx"), read("spanv2-denoise.onnx"))
	if err != nil {
		t.Fatal(err)
	}
	defer a.Close()
	checkHDStroke(t, a)
	if err := a.Status(true); err != nil {
		t.Fatal(err)
	}
	src := image.NewRGBA(image.Rect(0, 0, 80, 42))
	for i := range src.Pix {
		src.Pix[i] = 255
	}
	for y := 10; y < 32; y++ {
		for x := 20; x < 55; x++ {
			src.SetRGBA(x, y, color.RGBA{A: 255})
		}
	}
	req := FullPage(0, 160)
	req.Flags |= AIDenoise
	dst, err := a.Process(context.Background(), src, req)
	if err != nil {
		t.Fatal(err)
	}
	if err := a.Status(false); err != nil {
		t.Fatal(err)
	}
	if dst.Rect != image.Rect(0, 0, 160, 84) || dst.RGBAAt(6, 6).R < 220 || dst.RGBAAt(78, 42).R > 35 {
		t.Fatal("denoised page geometry or contrast lost")
	}
	before := bytes.Clone(dst.Pix)
	in, out := a.denoise.runner.buffers()
	runtime.GC()
	for i := range src.Pix {
		src.Pix[i] = 255
	}
	white, err := a.Process(t.Context(), src, req)
	if err != nil {
		t.Fatal(err)
	}
	if err := a.Status(false); err != nil {
		t.Fatal(err)
	}
	nextIn, nextOut := a.denoise.runner.buffers()
	if &in[0] != &nextIn[0] || &out[0] != &nextOut[0] || white.RGBAAt(78, 42).R < 220 || !bytes.Equal(before, dst.Pix) {
		t.Fatal("tile storage replaced or leaked into published pages")
	}
	if err := a.Close(); err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(before, dst.Pix) {
		t.Fatal("closing the model invalidated the page")
	}
}
