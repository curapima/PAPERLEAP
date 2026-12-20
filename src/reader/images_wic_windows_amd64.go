package reader

import (
	"bytes"
	"context"
	"encoding/binary"
	"image"
	"runtime"
	"sync"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
)

// Interface identifiers and vtable slots from the Windows SDK wincodec.h.
// Ask for Windows codecs explicitly to avoid codec discovery overhead and
// keep COM apartment rules strictly respected.
var (
	wicCoCreate     = windows.NewLazySystemDLL("ole32.dll").NewProc("CoCreateInstance")
	wicFactoryClass = windows.GUID{Data1: 0xcacaf262, Data2: 0x9370, Data3: 0x4615, Data4: [8]byte{0xa1, 0x3b, 0x9f, 0x55, 0x39, 0xda, 0x4c, 0x0a}}
	wicFactoryID    = windows.GUID{Data1: 0xec5ec8a9, Data2: 0xc395, Data3: 0x4314, Data4: [8]byte{0x9c, 0x77, 0x54, 0xd7, 0xa9, 0x35, 0xff, 0x70}}
	wicJPEGClass    = windows.GUID{Data1: 0x9456a480, Data2: 0xe88b, Data3: 0x43ea, Data4: [8]byte{0x9e, 0x73, 0x0b, 0x2d, 0x9b, 0x71, 0xb1, 0xca}}
	wicPNGClass     = windows.GUID{Data1: 0x389ea17b, Data2: 0x5078, Data3: 0x4cde, Data4: [8]byte{0xb6, 0xef, 0x25, 0xc1, 0x51, 0x75, 0xc7, 0x51}}
	wicDecoderID    = windows.GUID{Data1: 0x9edde9e7, Data2: 0x8dee, Data3: 0x47ea, Data4: [8]byte{0x99, 0xdf, 0xe6, 0xfa, 0xf2, 0xed, 0x44, 0xbf}}
	wicTransformID  = windows.GUID{Data1: 0x3b16811b, Data2: 0x6a43, Data3: 0x4ec9, Data4: [8]byte{0xb7, 0x13, 0x3d, 0x5a, 0x0c, 0x13, 0xb9, 0x40}}
	wicGray8        = windows.GUID{Data1: 0x6fddc324, Data2: 0x4e03, Data3: 0x4bfe, Data4: [8]byte{0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, 0x08}}
	wicBGR24        = windows.GUID{Data1: 0x6fddc324, Data2: 0x4e03, Data3: 0x4bfe, Data4: [8]byte{0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, 0x0c}}
	wicPRGBA32      = windows.GUID{Data1: 0x3cc4a650, Data2: 0xa527, Data3: 0x4d37, Data4: [8]byte{0xa9, 0x16, 0x31, 0x42, 0xc7, 0xeb, 0xed, 0xba}}
	pngIENDTrailer  = []byte{0x00, 0x00, 0x00, 0x00, 'I', 'E', 'N', 'D', 0xae, 0x42, 0x60, 0x82}
)

const (
	wicQueryInterface = 0
	wicRelease        = 2
	// IWICImagingFactory
	wicCreateConverter = 10
	wicCreateStream    = 14
	// IWICStream
	wicInitFromMemory = 16
	// IWICBitmapDecoder
	wicInitDecoder = 4
	wicGetFrame    = 13
	// IWICBitmapSource
	wicGetSize          = 3
	wicGetPixelFormat   = 4
	wicSourceCopyPixels = 7
	// IWICFormatConverter
	wicInitConverter = 8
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

var (
	wicGlobalOnce    sync.Once
	wicGlobalFactory *wicObject
)

// Keep a single process-wide COM MTA anchor and free-threaded IWICImagingFactory
// alive so decode workers avoid repeated COM apartment creation and factory instantiation.
func sharedWICFactory() *wicObject {
	wicGlobalOnce.Do(func() {
		ready := make(chan *wicObject, 1)
		go func() {
			runtime.LockOSThread()
			err := windows.CoInitializeEx(0, windows.COINIT_MULTITHREADED)
			if err != nil && err != syscall.Errno(1) {
				ready <- nil
				runtime.UnlockOSThread()
				return
			}
			f := newWICObject(&wicFactoryClass, &wicFactoryID)
			ready <- f
			if f == nil {
				windows.CoUninitialize()
				runtime.UnlockOSThread()
				return
			}
			// Keep the MTA anchor alive for the process lifetime.
			select {}
		}()
		wicGlobalFactory = <-ready
	})
	return wicGlobalFactory
}

// enterWIC locks the goroutine to its OS thread, joins COM MTA without disturbing
// an existing STA apartment, and returns the shared factory plus cleanup hook.
func enterWIC() (*wicObject, func()) {
	runtime.LockOSThread()
	err := windows.CoInitializeEx(0, windows.COINIT_MULTITHREADED)
	// S_FALSE still requires an uninitialize. Leave an existing STA alone.
	if err != nil && err != syscall.Errno(1) {
		runtime.UnlockOSThread()
		return nil, nil
	}
	factory := sharedWICFactory()
	if factory == nil {
		windows.CoUninitialize()
		runtime.UnlockOSThread()
		return nil, nil
	}
	return factory, func() {
		windows.CoUninitialize()
		runtime.UnlockOSThread()
	}
}

// Ask WIC to leave room at the end of every BGR row for alpha. Expanding
// backwards within each row allows workers to operate independently without
// another full-frame allocation or overlapping a neighboring row.
func expandBGR24(ctx context.Context, pix []byte, w, h int) error {
	return parallelRows(ctx, h, pixelWorkers(w*h), func(y0, y1 int) {
		for y := y0; y < y1; y++ {
			if (y-y0)%32 == 0 && ctx.Err() != nil {
				return
			}
			row := pix[y*w*4:][:w*4]
			for x := w - 1; x >= 0; x-- {
				bgr := row[x*3:][:3]
				rgba := uint32(bgr[2]) | uint32(bgr[1])<<8 | uint32(bgr[0])<<16 | 0xff000000
				binary.LittleEndian.PutUint32(row[x*4:], rgba)
			}
		}
	})
}

func copyWICFrame(ctx context.Context, factory, frame *wicObject, w, h int, format windows.GUID) image.Image {
	rect := image.Rect(0, 0, w, h)
	var pin runtime.Pinner
	defer pin.Unpin()
	if format == wicGray8 {
		gray := image.NewGray(rect)
		pin.Pin(&gray.Pix[0])
		if !frame.call(wicSourceCopyPixels, 0, uintptr(gray.Stride), uintptr(len(gray.Pix)), uintptr(unsafe.Pointer(&gray.Pix[0]))) || ctx.Err() != nil {
			return nil
		}
		return gray
	}
	if format == wicBGR24 {
		rgba := image.NewRGBA(rect)
		stride := rgba.Stride
		pin.Pin(&rgba.Pix[0])
		if !frame.call(wicSourceCopyPixels, 0, uintptr(stride), uintptr(stride*h), uintptr(unsafe.Pointer(&rgba.Pix[0]))) || ctx.Err() != nil {
			return nil
		}
		if expandBGR24(ctx, rgba.Pix, w, h) != nil {
			return nil
		}
		return rgba
	}
	var conv *wicObject
	if !factory.call(wicCreateConverter, uintptr(unsafe.Pointer(&conv))) || conv == nil {
		return nil
	}
	defer conv.release()
	if !conv.call(wicInitConverter, uintptr(unsafe.Pointer(frame)), uintptr(unsafe.Pointer(&wicPRGBA32)), 0, 0, 0, 0) {
		return nil
	}
	rgba := image.NewRGBA(rect)
	pin.Pin(&rgba.Pix[0])
	if !conv.call(wicSourceCopyPixels, 0, uintptr(rgba.Stride), uintptr(len(rgba.Pix)), uintptr(unsafe.Pointer(&rgba.Pix[0]))) || ctx.Err() != nil {
		return nil
	}
	return rgba
}

// reducedJPEG returns nil to select the portable decoder. WIC supports
// reduced IDCT at 1/2, 1/4 and 1/8. Never upscale a lower resolution decode.
func reducedJPEG(ctx context.Context, data []byte, source, target image.Point) image.Image {
	n := len(data)
	if n < 4 || data[0] != 0xff || data[1] != 0xd8 || data[n-2] != 0xff || data[n-1] != 0xd9 ||
		source.X*source.Y < 1_000_000 || target.X*2 > source.X || target.Y*2 > source.Y || ctx.Err() != nil {
		return nil
	}
	return decodeWIC(ctx, data, source, target, &wicJPEGClass, true)
}

// decodeNativeImage accelerates large JPEG and PNG decodes through Windows WIC's
// native SIMD codecs, falling back to Go's portable decoders on any edge case.
func decodeNativeImage(ctx context.Context, data []byte, source, target image.Point) image.Image {
	n := len(data)
	if n < 16 || ctx.Err() != nil {
		return nil
	}
	// Avoid COM setup for small images and let the portable decoder
	// diagnose streams without a canonical end marker.
	if data[0] == 0xff && data[1] == 0xd8 && data[n-2] == 0xff && data[n-1] == 0xd9 {
		if source.X*source.Y < 250_000 {
			return nil
		}
		return decodeWIC(ctx, data, source, target, &wicJPEGClass, false)
	}
	// PNG: require valid magic + canonical IEND trailer so truncated streams fail
	// strictly through the portable decoder.
	if data[0] == 0x89 && data[1] == 'P' && data[2] == 'N' && data[3] == 'G' &&
		source.X*source.Y >= 65_536 && bytes.Equal(data[n-len(pngIENDTrailer):], pngIENDTrailer) {
		return decodeWIC(ctx, data, source, target, &wicPNGClass, false)
	}
	return nil
}

func decodeWIC(ctx context.Context, data []byte, source, target image.Point, codec *windows.GUID, requireReduced bool) image.Image {
	factory, leave := enterWIC()
	if factory == nil {
		return nil
	}
	defer leave()

	// IWICStream holds a view of the input buffer. Defer Unpin before
	// registering COM releases so it runs only after all objects are gone.
	var pin runtime.Pinner
	pin.Pin(&data[0])
	defer pin.Unpin()

	var stream *wicObject
	if !factory.call(wicCreateStream, uintptr(unsafe.Pointer(&stream))) || stream == nil {
		return nil
	}
	defer stream.release()
	if !stream.call(wicInitFromMemory, uintptr(unsafe.Pointer(&data[0])), uintptr(len(data))) {
		return nil
	}
	decoder := newWICObject(codec, &wicDecoderID)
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
		!frame.call(wicGetPixelFormat, uintptr(unsafe.Pointer(&format))) || ctx.Err() != nil {
		return nil
	}
	if codec == &wicJPEGClass && format != wicGray8 && format != wicBGR24 {
		return nil
	}
	if codec == &wicJPEGClass && source.X*source.Y >= 1_000_000 && target.X*2 <= source.X && target.Y*2 <= source.Y {
		var tx *wicObject
		if frame.call(wicQueryInterface, uintptr(unsafe.Pointer(&wicTransformID)), uintptr(unsafe.Pointer(&tx))) && tx != nil {
			defer tx.release()
			tw, th := uint32(target.X), uint32(target.Y)
			tf := format
			var supported int32
			if tx.call(wicGetClosestSize, uintptr(unsafe.Pointer(&tw)), uintptr(unsafe.Pointer(&th))) &&
				int(tw) >= target.X && int(th) >= target.Y && int(tw) <= (source.X+1)/2 && int(th) <= (source.Y+1)/2 &&
				tx.call(wicGetClosestPixelFormat, uintptr(unsafe.Pointer(&tf))) &&
				tx.call(wicDoesSupportTransform, 0, uintptr(unsafe.Pointer(&supported))) && supported != 0 && ctx.Err() == nil {
				size := image.Rect(0, 0, int(tw), int(th))
				var buf []byte
				var result image.Image
				var stride int
				switch tf {
				case wicGray8:
					gray := image.NewGray(size)
					result, buf, stride = gray, gray.Pix, gray.Stride
				case wicBGR24:
					rgba := image.NewRGBA(size)
					result, buf, stride = rgba, rgba.Pix, rgba.Stride
				default:
					return nil
				}
				pin.Pin(&buf[0])
				if !tx.call(wicCopyPixels, 0, uintptr(tw), uintptr(th), uintptr(unsafe.Pointer(&tf)),
					0, uintptr(stride), uintptr(stride*int(th)), uintptr(unsafe.Pointer(&buf[0]))) || ctx.Err() != nil {
					return nil
				}
				if tf == wicBGR24 && expandBGR24(ctx, buf, int(tw), int(th)) != nil {
					return nil
				}
				return result
			}
		}
		if requireReduced {
			return nil
		}
	}
	return copyWICFrame(ctx, factory, frame, int(w), int(h), format)
}
