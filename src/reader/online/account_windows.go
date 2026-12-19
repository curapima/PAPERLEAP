package online

import (
	"bytes"
	"unsafe"

	"golang.org/x/sys/windows"
)

// Protect and Unprotect match the existing CurrentUser DPAPI data format.
func Protect(data, entropy []byte) ([]byte, error)   { return dpapi(data, entropy, false) }
func Unprotect(data, entropy []byte) ([]byte, error) { return dpapi(data, entropy, true) }
func dpapi(data, entropy []byte, decode bool) ([]byte, error) {
	if len(data) > 1<<30 || len(entropy) > 1<<30 {
		return nil, errFormat
	}
	input := windows.DataBlob{Size: uint32(len(data)), Data: unsafe.SliceData(data)}
	extra := windows.DataBlob{Size: uint32(len(entropy)), Data: unsafe.SliceData(entropy)}
	var out windows.DataBlob
	var err error
	if decode {
		err = windows.CryptUnprotectData(&input, nil, &extra, 0, nil, windows.CRYPTPROTECT_UI_FORBIDDEN, &out)
	} else {
		err = windows.CryptProtectData(&input, nil, &extra, 0, nil, windows.CRYPTPROTECT_UI_FORBIDDEN, &out)
	}
	if err != nil {
		return nil, err
	}
	defer windows.LocalFree(windows.Handle(unsafe.Pointer(out.Data)))
	raw := unsafe.Slice(out.Data, out.Size)
	defer clear(raw)
	return bytes.Clone(raw), nil
}
