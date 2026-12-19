package reader

import (
	"context"
	"image"
	"runtime"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
)

// Interface identifiers and vtable slots from the Windows SDK wincodec.h.
// Ask for the Windows JPEG decoder explicitly to avoid codec discovery and
// keep color and scale negotiation local to one COM apartment.
var (
	wicCoCreate     = windows.NewLazySystemDLL("ole32.dll").NewProc("CoCreateInstance")
	wicFactoryClass = windows.GUID{Data1: 0xcacaf262, Data2: 0x9370, Data3: 0x4615, Data4: [8]byte{0xa1, 0x3b, 0x9f, 0x55, 0x39, 0xda, 0x4c, 0x0a}}
	wicFactoryID    = windows.GUID{Data1: 0xec5ec8a9, Data2: 0xc395, Data3: 0x4314, Data4: [8]byte{0x9c, 0x77, 0x54, 0xd7, 0xa9, 0x35, 0xff, 0x70}}
	wicJPEGClass    = windows.GUID{Data1: 0x9456a480, Data2: 0xe88b, Data3: 0x43ea, Data4: [8]byte{0x9e, 0x73, 0x0b, 0x2d, 0x9b, 0x71, 0xb1, 0xca}}
	wicDecoderID    = windows.GUID{Data1: 0x9edde9e7, Data2: 0x8dee, Data3: 0x47ea, Data4: [8]byte{0x99, 0xdf, 0xe6, 0xfa, 0xf2, 0xed, 0x44, 0xbf}}
	wicTransformID  = windows.GUID{Data1: 0x3b16811b, Data2: 0x6a43, Data3: 0x4ec9, Data4: [8]byte{0xb7, 0x13, 0x3d, 0x5a, 0x0c, 0x13, 0xb9, 0x40}}
	wicGray8        = windows.GUID{Data1: 0x6fddc324, Data2: 0x4e03, Data3: 0x4bfe, Data4: [8]byte{0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, 0x08}}
	wicBGR24        = windows.GUID{Data1: 0x6fddc324, Data2: 0x4e03, Data3: 0x4bfe, Data4: [8]byte{0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, 0x0c}}
)

const (
	wicQueryInterface = 0
	wicRelease        = 2
	// IWICImagingFactory, IWICStream
	wicCreateStream   = 14
	wicInitFromMemory = 16
	// IWICBitmapDecoder
	wicInitDecoder = 4
	wicGetFrame    = 13
	// IWICBitmapSource
	wicGetSize        = 3
	wicGetPixelFormat = 4
	// IWICBitmapSourceTransform
	wicCopyPixels            = 3
	wicGetClosestSize        = 4
	wicGetClosestPixelFormat = 5
	wicDoesSupportTransform  = 6
)

type wicObject struct {
	vtbl *[wicInitFromMemory + 1]uintptr
}

func newWICObject(class, iid *windows.GUID) *wicObject {
	var obj *wicObject
	hr, _, _ := wicCoCreate.Call(uintptr(unsafe.Pointer(class)), 0,
		windows.CLSCTX_INPROC_SERVER, uintptr(unsafe.Pointer(iid)), uintptr(unsafe.Pointer(&obj)))
	if int32(hr) < 0 {
		return nil
	}
	return obj
}

//go:uintptrescapes
func (o *wicObject) call(slot int, args ...uintptr) bool {
	hr, _, _ := syscall.SyscallN(o.vtbl[slot], append([]uintptr{uintptr(unsafe.Pointer(o))}, args...)...)
	return int32(hr) >= 0
}

func (o *wicObject) release() { syscall.SyscallN(o.vtbl[wicRelease], uintptr(unsafe.Pointer(o))) }

// reducedJPEG returns nil to select the portable decoder. WIC supports
// reduced IDCT at 1/2, 1/4 and 1/8. Never upscale a lower resolution decode.
func reducedJPEG(ctx context.Context, data []byte, source, target image.Point) image.Image {
	n := len(data)
	if n < 4 || data[0] != 0xff || data[1] != 0xd8 || data[n-2] != 0xff || data[n-1] != 0xd9 ||
		source.X*source.Y < 1_000_000 || target.X*2 > source.X || target.Y*2 > source.Y || ctx.Err() != nil {
		return nil
	}

	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	err := windows.CoInitializeEx(0, windows.COINIT_MULTITHREADED)
	// S_FALSE still requires an uninitialize. Leave an existing STA alone.
	if err != nil && err != syscall.Errno(1) {
		return nil
	}
	defer windows.CoUninitialize()
	// IWICStream holds a view of the input buffer. Defer Unpin before
	// registering COM releases so it runs only after all objects are gone.
	var pin runtime.Pinner
	pin.Pin(&data[0])
	defer pin.Unpin()

	factory := newWICObject(&wicFactoryClass, &wicFactoryID)
	if factory == nil {
		return nil
	}
	defer factory.release()
	var stream *wicObject
	if !factory.call(wicCreateStream, uintptr(unsafe.Pointer(&stream))) || stream == nil {
		return nil
	}
	defer stream.release()
	if !stream.call(wicInitFromMemory, uintptr(unsafe.Pointer(&data[0])), uintptr(n)) {
		return nil
	}
	decoder := newWICObject(&wicJPEGClass, &wicDecoderID)
	if decoder == nil {
		return nil
	}
	defer decoder.release()
	if !decoder.call(wicInitDecoder, uintptr(unsafe.Pointer(stream)), 0) {
		return nil
	}
	var frame *wicObject
	if !decoder.call(wicGetFrame, 0, uintptr(unsafe.Pointer(&frame))) || frame == nil {
		return nil
	}
	defer frame.release()
	var w, h uint32
	var format windows.GUID
	if !frame.call(wicGetSize, uintptr(unsafe.Pointer(&w)), uintptr(unsafe.Pointer(&h))) ||
		int(w) != source.X || int(h) != source.Y ||
		!frame.call(wicGetPixelFormat, uintptr(unsafe.Pointer(&format))) || (format != wicGray8 && format != wicBGR24) {
		return nil
	}
	var tx *wicObject
	if !frame.call(wicQueryInterface, uintptr(unsafe.Pointer(&wicTransformID)), uintptr(unsafe.Pointer(&tx))) || tx == nil {
		return nil
	}
	defer tx.release()
	w, h = uint32(target.X), uint32(target.Y)
	var supported int32
	if !tx.call(wicGetClosestSize, uintptr(unsafe.Pointer(&w)), uintptr(unsafe.Pointer(&h))) ||
		int(w) < target.X || int(h) < target.Y || int(w) > (source.X+1)/2 || int(h) > (source.Y+1)/2 ||
		!tx.call(wicGetClosestPixelFormat, uintptr(unsafe.Pointer(&format))) ||
		!tx.call(wicDoesSupportTransform, 0, uintptr(unsafe.Pointer(&supported))) || supported == 0 || ctx.Err() != nil {
		return nil
	}

	size := image.Rect(0, 0, int(w), int(h))
	var buf []byte
	var result image.Image
	var stride int
	switch format {
	case wicGray8:
		gray := image.NewGray(size)
		result, buf, stride = gray, gray.Pix, gray.Stride
	case wicBGR24:
		rgba := image.NewRGBA(size)
		result, buf, stride = rgba, rgba.Pix, int(w)*3
	default:
		return nil
	}
	pin.Pin(&buf[0])
	if !tx.call(wicCopyPixels, 0, uintptr(w), uintptr(h), uintptr(unsafe.Pointer(&format)),
		0, uintptr(stride), uintptr(stride*int(h)), uintptr(unsafe.Pointer(&buf[0]))) || ctx.Err() != nil {
		return nil
	}
	if format == wicBGR24 {
		// Expand backwards in the same buffer to avoid a second pixel copy.
		for i := int(w)*int(h) - 1; i >= 0; i-- {
			if i&0x3ffff == 0 && ctx.Err() != nil {
				return nil
			}
			s, d := i*3, i*4
			buf[d], buf[d+1], buf[d+2], buf[d+3] = buf[s+2], buf[s+1], buf[s], 255
		}
	}
	return result
}
