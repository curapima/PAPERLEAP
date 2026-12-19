package reader

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"image"
	"image/color"
	"os"
	"path/filepath"
	"sync"
	"testing"
	"time"
)

func pdfTestDLL(t *testing.T) string {
	t.Helper()
	if path := os.Getenv("PAPERLEAP_PDFIUM"); path != "" {
		return path
	}
	packages := os.Getenv("NUGET_PACKAGES")
	if packages == "" {
		packages = filepath.Join(os.Getenv("USERPROFILE"), ".nuget", "packages")
	}
	dll := filepath.Join(packages, "bblanchon.pdfium.win32", "153.0.7999", "runtimes", "win-x64", "native", "pdfium.dll")
	if _, err := os.Stat(dll); os.IsNotExist(err) {
		t.Skip("set PAPERLEAP_PDFIUM to an absolute pdfium.dll path to run the native tests")
	}
	return dll
}

func pdfFixture(t *testing.T) string {
	t.Helper()
	stream := func(dict, data string) string {
		return fmt.Sprintf("<< %s /Length %d >>\nstream\n%s\nendstream", dict, len(data), data)
	}
	objects := []string{
		"<< /Type /Catalog /Pages 2 0 R >>",
		"<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
		"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 300] /Resources <<>> /Contents 5 0 R /Annots [6 0 R] >>",
		"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 500] /Resources <<>> /Contents 5 0 R >>",
		stream("", "1 0 0 rg 0 200 80 100 re f 0 1 0 rg 120 0 80 100 re f"),
		"<< /Type /Annot /Subtype /Stamp /Rect [100 130 120 150] /AP << /N 7 0 R >> >>",
		stream("/Type /XObject /Subtype /Form /BBox [0 0 20 20] /Resources <<>>", "0 0 1 rg 0 0 20 20 re f"),
	}
	var pdf bytes.Buffer
	pdf.WriteString("%PDF-1.4\n")
	var offsets []int
	for i, s := range objects {
		offsets = append(offsets, pdf.Len())
		fmt.Fprintf(&pdf, "%d 0 obj\n%s\nendobj\n", i+1, s)
	}
	start := pdf.Len()
	fmt.Fprintf(&pdf, "xref\n0 %d\n0000000000 65535 f \n", len(objects)+1)
	for _, offset := range offsets {
		fmt.Fprintf(&pdf, "%010d 00000 n \n", offset)
	}
	fmt.Fprintf(&pdf, "trailer\n<< /Size %d /Root 1 0 R >>\nstartxref\n%d\n%%%%EOF\n", len(objects)+1, start)
	path := filepath.Join(t.TempDir(), "漫画 01.pdf")
	if err := os.WriteFile(path, pdf.Bytes(), 0600); err != nil {
		t.Fatal(err)
	}
	return path
}

func openTestPDF(t *testing.T) Document {
	t.Helper()
	doc, err := OpenPDF(pdfFixture(t), pdfTestDLL(t))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		if err := doc.Close(); err != nil {
			t.Error(err)
		}
	})
	return doc
}

func TestPDFRender(t *testing.T) {
	ctx := context.Background()
	doc := openTestPDF(t)
	if doc.Count() != 2 {
		t.Fatal(doc.Count())
	}
	if _, ok := doc.(*pdfDocument).sizes.Load(1); ok {
		t.Fatal("opening the document eagerly loaded later page sizes")
	}
	for i, expected := range []Size{{Width: 200, Height: 300}, {Width: 400, Height: 500}} {
		if size, err := doc.Size(ctx, i); err != nil || size != expected {
			t.Fatalf("page %d size %v, %v", i, size, err)
		}
	}
	r := FullPage(0, 200)
	r.Background = 0xff402010
	r.Flags |= Annotations
	render := func() *image.RGBA {
		t.Helper()
		img, err := doc.Render(ctx, r)
		if err != nil {
			t.Fatal(err)
		}
		return img
	}
	full := render()
	if full.Bounds() != image.Rect(0, 0, 200, 300) {
		t.Fatal(full.Bounds())
	}
	for pos, want := range map[image.Point]color.RGBA{
		{X: 10, Y: 20}:   {255, 0, 0, 255},
		{X: 110, Y: 160}: {0, 0, 255, 255},
		{X: 150, Y: 290}: {0, 255, 0, 255},
		{X: 90, Y: 190}:  {64, 32, 16, 255},
	} {
		if got := full.RGBAAt(pos.X, pos.Y); got != want {
			t.Errorf("pixel %v = %v, want %v", pos, got, want)
		}
	}
	r.Purpose = Tile
	r.Region = Region{X: .5, Y: .5, Width: .5, Height: .5}
	tile := render()
	if tile.Bounds() != image.Rect(0, 0, 100, 150) {
		t.Fatal(tile.Bounds())
	}
	for y := 0; y < 150; y++ {
		row := full.PixOffset(100, y+150)
		if !bytes.Equal(full.Pix[row:row+400], tile.Pix[y*400:(y+1)*400]) {
			t.Fatalf("tile differs from full page at row %d", y)
		}
	}
	r = FullPage(0, 200)
	r.Flags &^= Annotations
	r.Height = 299
	r.Background = 0x80402010
	plain := render()
	if got := plain.RGBAAt(110, 160); got != (color.RGBA{32, 16, 8, 128}) || plain.Rect.Dy() != 299 {
		t.Fatalf("unaligned render, wrong alpha or visible annotation: %v %v", plain.Bounds(), got)
	}
}

func TestPDFErrorsAndReopen(t *testing.T) {
	if _, err := OpenPDF("x.pdf", "pdfium.dll"); !errors.Is(err, ErrInvalid) {
		t.Fatalf("accepted a relative DLL path: %v", err)
	}
	dll := pdfTestDLL(t)
	path := filepath.Join(t.TempDir(), "bad.pdf")
	if err := os.WriteFile(path, []byte("not a PDF"), 0600); err != nil {
		t.Fatal(err)
	}
	if doc, err := OpenPDF(path, dll); doc != nil || !errors.Is(err, ErrInvalid) {
		t.Fatalf("corrupt PDF accepted: %v %v", doc, err)
	}
	ctx := context.Background()
	doc := openTestPDF(t)
	for _, index := range []int{-1, doc.Count()} {
		if _, err := doc.Render(ctx, FullPage(index, 200)); !errors.Is(err, ErrPage) {
			t.Fatalf("index %d: %v", index, err)
		}
	}
	canceled, cancel := context.WithCancel(ctx)
	cancel()
	if _, err := doc.Render(canceled, FullPage(0, 200)); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
	if err := doc.Close(); err != nil {
		t.Fatal(err)
	}
	if _, err := doc.Render(ctx, FullPage(0, 200)); !errors.Is(err, ErrClosed) {
		t.Fatal(err)
	}
	if _, err := openTestPDF(t).Render(ctx, FullPage(0, 200)); err != nil {
		t.Fatal(err)
	}
}

func TestPDFCancelledWaiterDoesNotBlockBehindRender(t *testing.T) {
	doc := openTestPDF(t)
	pdfGate <- struct{}{}
	defer unlockPDF()
	ctx, cancel := context.WithTimeout(context.Background(), 25*time.Millisecond)
	defer cancel()
	done := make(chan error, 1)
	go func() {
		_, err := doc.Render(ctx, FullPage(0, 200))
		done <- err
	}()
	select {
	case err := <-done:
		if !errors.Is(err, context.DeadlineExceeded) {
			t.Fatal(err)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("cancelled waiter still blocked")
	}
}

func TestPDFConcurrentDocuments(t *testing.T) {
	dll, path := pdfTestDLL(t), pdfFixture(t)
	ctx := context.Background()
	var wg sync.WaitGroup
	for range 8 {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for range 4 {
				doc, err := OpenPDF(path, dll)
				if err != nil {
					t.Error(err)
					return
				}
				if img, err := doc.Render(ctx, FullPage(1, 200)); err != nil || img.Rect.Dy() != 250 {
					t.Errorf("page 2 render: %v", err)
				}
				if err := doc.Close(); err != nil {
					t.Error(err)
				}
			}
		}()
	}
	wg.Wait()
}

func TestPDFCloseRacingWithRenderAndMetadata(t *testing.T) {
	ctx := context.Background()
	doc := openTestPDF(t)
	start := make(chan struct{})
	var wg sync.WaitGroup
	for i := range 16 {
		wg.Add(1)
		go func() {
			defer wg.Done()
			<-start
			var err error
			switch i % 4 {
			case 0:
				_, err = doc.Size(ctx, 1)
			case 1, 2:
				_, err = doc.Render(ctx, FullPage(i%2, 200))
			case 3:
				err = doc.Close()
			}
			if err != nil && !errors.Is(err, ErrClosed) {
				t.Error(err)
			}
		}()
	}
	close(start)
	wg.Wait()
	if _, err := doc.Size(ctx, 0); !errors.Is(err, ErrClosed) {
		t.Fatalf("metadata cache remained accessible after close: %v", err)
	}
}
