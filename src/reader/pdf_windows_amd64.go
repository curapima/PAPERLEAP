package reader

import (
	"context"
	"fmt"
	"image"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"unsafe"
)

// PDFium's public/fpdfview.h requires serialized access across all documents.
// A cancellable gate lets a queued render leave when the reader changes pages.
var pdfGate = make(chan struct{}, 1)
var pdfRuntime *pdfAPI // only accessed with pdfGate held

func lockPDF(ctx context.Context) error {
	select {
	case <-ctx.Done():
		return ctx.Err()
	case pdfGate <- struct{}{}:
		if err := ctx.Err(); err != nil {
			unlockPDF()
			return err
		}
		return nil
	}
}

func unlockPDF() { <-pdfGate }

type pdfAPI struct {
	dll                                     *syscall.DLL
	users                                   int
	init, destroy, load, close, count, size *syscall.Proc
	loadPage, closePage, render             *syscall.Proc
	createBitmap, fillBitmap, destroyBitmap *syscall.Proc
}

func acquirePDF(path string) (*pdfAPI, error) {
	if pdfRuntime != nil {
		if !strings.EqualFold(pdfRuntime.dll.Name, path) {
			return nil, fmt.Errorf("pdfium: another library is active at %s", pdfRuntime.dll.Name)
		}
		pdfRuntime.users++
		return pdfRuntime, nil
	}
	dll, err := syscall.LoadDLL(path)
	if err != nil {
		return nil, fmt.Errorf("pdfium: %w", err)
	}
	a := &pdfAPI{dll: dll, users: 1}
	for name, target := range map[string]**syscall.Proc{
		"FPDF_InitLibraryWithConfig": &a.init,
		"FPDF_DestroyLibrary":        &a.destroy,
		"FPDF_LoadDocument":          &a.load,
		"FPDF_CloseDocument":         &a.close,
		"FPDF_GetPageCount":          &a.count,
		"FPDF_GetPageSizeByIndex":    &a.size,
		"FPDF_LoadPage":              &a.loadPage,
		"FPDF_ClosePage":             &a.closePage,
		"FPDF_RenderPageBitmap":      &a.render,
		"FPDFBitmap_CreateEx":        &a.createBitmap,
		"FPDFBitmap_FillRect":        &a.fillBitmap,
		"FPDFBitmap_Destroy":         &a.destroyBitmap,
	} {
		if *target, err = dll.FindProc(name); err != nil {
			dll.Release()
			return nil, fmt.Errorf("pdfium: %w", err)
		}
	}
	a.init.Call(0)
	pdfRuntime = a
	return a, nil
}

func (a *pdfAPI) release() error {
	a.users--
	if a.users != 0 {
		return nil
	}
	a.destroy.Call()
	pdfRuntime = nil
	return a.dll.Release()
}

type pdfDocument struct {
	api          *pdfAPI
	count        int
	closed       atomic.Bool
	sizes        sync.Map // int -> Size, lazily populated under pdfGate
	handle, page uintptr
	pageIndex    int
}

// OpenPDF loads a trusted, absolute PDFium DLL path, or pdfium.dll next to
// the executable when dllPath is empty. No current-directory DLL search.
func OpenPDF(path, dllPath string) (Document, error) {
	return OpenPDFWithPassword(path, dllPath, "")
}

// OpenPDFWithPassword passes a UTF-8 password to PDFium for encrypted books.
func OpenPDFWithPassword(path, dllPath, password string) (Document, error) {
	if dllPath == "" {
		exe, err := os.Executable()
		if err != nil {
			return nil, err
		}
		dllPath = filepath.Join(filepath.Dir(exe), "pdfium.dll")
	}
	if !filepath.IsAbs(dllPath) || path == "" {
		return nil, fmt.Errorf("pdfium: provide a document and an absolute DLL path: %w", ErrInvalid)
	}
	fullPath, err := filepath.Abs(path)
	if err != nil {
		return nil, err
	}
	filename, err := syscall.BytePtrFromString(fullPath)
	if err != nil {
		return nil, err
	}
	secret, err := syscall.BytePtrFromString(password)
	if err != nil {
		return nil, err
	}

	pdfGate <- struct{}{}
	defer unlockPDF()
	api, err := acquirePDF(filepath.Clean(dllPath))
	if err != nil {
		return nil, err
	}
	// Proc.Call captures Win32's thread-local last error before a Go
	// goroutine can move threads. On Windows PDFium stores its error there.
	doc, _, status := api.load.Call(uintptr(unsafe.Pointer(filename)), uintptr(unsafe.Pointer(secret)))
	if doc == 0 {
		api.release()
		if status == syscall.Errno(4) { // FPDF_ERR_PASSWORD
			return nil, fmt.Errorf("%w: %w", ErrPDFPassword, ErrInvalid)
		}
		return nil, fmt.Errorf("pdfium: cannot open %q (PDFium code %d): %w", fullPath, status, ErrInvalid)
	}
	count, _, _ := api.count.Call(doc)
	d := &pdfDocument{api: api, handle: doc, count: int(int32(count))}
	if d.count <= 0 {
		d.closeLocked()
		return nil, fmt.Errorf("pdfium: no readable pages: %w", ErrInvalid)
	}
	if _, err := d.sizeLocked(0); err != nil {
		d.closeLocked()
		return nil, err
	}
	return d, nil
}

func (d *pdfDocument) Count() int { return d.count }

func (d *pdfDocument) knownSize(index int) (Size, bool) {
	if size, ok := d.sizes.Load(index); ok && !d.closed.Load() {
		return size.(Size), true
	}
	return Size{}, false
}

func (d *pdfDocument) Size(ctx context.Context, index int) (Size, error) {
	if err := ctx.Err(); err != nil {
		return Size{}, err
	}
	if d.closed.Load() {
		return Size{}, ErrClosed
	}
	if index < 0 || index >= d.count {
		return Size{}, ErrPage
	}
	if size, ok := d.sizes.Load(index); ok {
		return size.(Size), nil
	}
	if err := lockPDF(ctx); err != nil {
		return Size{}, err
	}
	defer unlockPDF()
	if d.closed.Load() {
		return Size{}, ErrClosed
	}
	return d.sizeLocked(index)
}

func (d *pdfDocument) sizeLocked(index int) (Size, error) {
	if size, ok := d.sizes.Load(index); ok {
		return size.(Size), nil
	}
	var size Size
	ok, _, _ := d.api.size.Call(d.handle, uintptr(index),
		uintptr(unsafe.Pointer(&size.Width)), uintptr(unsafe.Pointer(&size.Height)))
	if int32(ok) == 0 || !size.Valid() {
		return Size{}, fmt.Errorf("pdfium: invalid dimensions for page %d: %w", index+1, ErrInvalid)
	}
	d.sizes.Store(index, size)
	return size, nil
}

func (d *pdfDocument) Render(ctx context.Context, req Request) (*image.RGBA, error) {
	size, err := d.Size(ctx, req.Page)
	if err != nil {
		return nil, err
	}
	w, h, crop, err := req.Dimensions(size)
	if err != nil {
		return nil, err
	}
	out, err := d.renderNative(ctx, req, w, h, crop)
	if err != nil {
		return nil, err
	}
	// The pixels are private after the native call. Premultiply straight
	// alpha outside the library gate so other documents can render.
	if req.Background>>24 != 0xff {
		for i := 0; i < len(out.Pix); i += 4 {
			if i%(1<<20) == 0 {
				if err := ctx.Err(); err != nil {
					return nil, err
				}
			}
			p := out.Pix[i : i+4]
			a := uint32(p[3])
			if a < 255 {
				p[0] = byte((uint32(p[0])*a + 127) / 255)
				p[1] = byte((uint32(p[1])*a + 127) / 255)
				p[2] = byte((uint32(p[2])*a + 127) / 255)
			}
		}
	}
	return out, nil
}

func (d *pdfDocument) renderNative(ctx context.Context, req Request, w, h int, crop image.Rectangle) (*image.RGBA, error) {
	if err := lockPDF(ctx); err != nil {
		return nil, err
	}
	defer unlockPDF()
	if d.closed.Load() {
		return nil, ErrClosed
	}
	if d.page == 0 || d.pageIndex != req.Page {
		if d.page != 0 {
			d.api.closePage.Call(d.page)
		}
		d.page, _, _ = d.api.loadPage.Call(d.handle, uintptr(req.Page))
		if d.page == 0 {
			return nil, fmt.Errorf("pdfium: cannot load page %d: %w", req.Page+1, ErrInvalid)
		}
		d.pageIndex = req.Page
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	out := image.NewRGBA(image.Rect(0, 0, crop.Dx(), crop.Dy()))
	// PDFium borrows the buffer across several calls. Destroy the native
	// bitmap before unpinning it, even on cancellation or fill failure.
	var pins runtime.Pinner
	pins.Pin(&out.Pix[0])
	defer pins.Unpin()
	const bgra = 4
	bmp, _, _ := d.api.createBitmap.Call(uintptr(crop.Dx()), uintptr(crop.Dy()), bgra,
		uintptr(unsafe.Pointer(&out.Pix[0])), uintptr(out.Stride))
	if bmp == 0 {
		return nil, fmt.Errorf("pdfium: cannot allocate page bitmap")
	}
	defer d.api.destroyBitmap.Call(bmp)

	// FPDF_REVERSE_BYTE_ORDER writes RGBA directly. FPDFBitmap_FillRect
	// always takes ARGB in BGRA mode, so swap its red and blue beforehand.
	color := req.Background
	fill := color&0xff00ff00 | (color&0xff)<<16 | (color>>16)&0xff
	ok, _, _ := d.api.fillBitmap.Call(bmp, 0, 0, uintptr(crop.Dx()), uintptr(crop.Dy()), uintptr(fill))
	if int32(ok) == 0 {
		return nil, fmt.Errorf("pdfium: cannot initialize page background")
	}
	flags := uintptr(0x10)
	if req.Flags&Annotations != 0 {
		flags |= 0x01
	}
	d.api.render.Call(bmp, d.page, uintptr(-crop.Min.X), uintptr(-crop.Min.Y),
		uintptr(w), uintptr(h), 0, flags)
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	return out, nil
}

func (d *pdfDocument) Close() error {
	pdfGate <- struct{}{}
	defer unlockPDF()
	if d.closed.Swap(true) {
		return nil
	}
	return d.closeLocked()
}

func (d *pdfDocument) closeLocked() error {
	if d.page != 0 {
		d.api.closePage.Call(d.page)
	}
	d.api.close.Call(d.handle)
	return d.api.release()
}
