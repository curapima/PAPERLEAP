// Command bundle attaches the native dependencies and Windows GUI resources
// to a staged Go executable. It only runs during packaging.
package main

import (
	"bytes"
	"debug/buildinfo"
	"debug/pe"
	"encoding/binary"
	"fmt"
	"io"
	"log"
	"os"
	"path/filepath"
	"unsafe"

	"golang.org/x/sys/windows"
)

var (
	kernel = windows.NewLazySystemDLL("kernel32.dll")
	begin  = kernel.NewProc("BeginUpdateResourceW")
	update = kernel.NewProc("UpdateResourceW")
	end    = kernel.NewProc("EndUpdateResourceW")
)

type resource struct {
	kind, id windows.ResourceID
	data     []byte
}

func main() {
	if len(os.Args) != 4 {
		log.Fatal("usage: bundle <staged exe> <app.ico> <app.manifest>")
	}
	if err := bundle(os.Args[1], os.Args[2], os.Args[3]); err != nil {
		log.Fatal(err)
	}
}

func bundle(exe, iconPath, manifestPath string) error {
	icon, err := os.ReadFile(iconPath)
	if err != nil {
		return err
	}
	items, err := icons(icon)
	if err != nil {
		return err
	}
	manifest, err := os.ReadFile(manifestPath)
	if err != nil {
		return err
	}
	items = append(items, resource{windows.RT_MANIFEST, 1, manifest})
	// This list and the runtime loader use the same fixed RCDATA IDs.
	for id, name := range []string{"pdfium.dll", "DirectML.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll", "comic-hd.onnx", "spanv2-denoise.onnx", "NOTICES.txt"} {
		b, err := os.ReadFile(filepath.Join(filepath.Dir(exe), name))
		if err != nil {
			return err
		}
		items = append(items, resource{windows.RT_RCDATA, windows.ResourceID(101 + id), b})
	}
	if err := writeResources(exe, items); err != nil {
		return err
	}
	if err := refreshSymbolOffset(exe); err != nil {
		return err
	}
	if _, err := buildinfo.ReadFile(exe); err != nil {
		return fmt.Errorf("verify Go build information: %w", err)
	}
	// Map as data, without running the app, and verify the complete staged file.
	h, err := windows.LoadLibraryEx(exe, 0, windows.LOAD_LIBRARY_AS_DATAFILE|windows.LOAD_LIBRARY_AS_IMAGE_RESOURCE)
	if err != nil {
		return err
	}
	defer windows.FreeLibrary(h)
	for _, r := range items {
		info, err := windows.FindResource(h, r.id, r.kind)
		if err != nil {
			return err
		}
		got, err := windows.LoadResourceData(h, info)
		if err != nil {
			return err
		}
		if !bytes.Equal(got, r.data) {
			return fmt.Errorf("resource verification failed: type %d, id %d", r.kind, r.id)
		}
	}
	return nil
}

// EndUpdateResource can insert .rsrc before .reloc and .symtab. Windows
// updates the section table but leaves the COFF file offset pointing into
// the new resources. Even stripped Go binaries have a string table there.
func refreshSymbolOffset(path string) error {
	f, err := os.OpenFile(path, os.O_RDWR, 0)
	if err != nil {
		return err
	}
	defer f.Close()
	var word [4]byte
	if _, err = f.ReadAt(word[:], 0x3c); err != nil {
		return err
	}
	header := int64(binary.LittleEndian.Uint32(word[:]))
	if _, err = f.ReadAt(word[:], header); err != nil {
		return err
	}
	if string(word[:]) != "PE\x00\x00" {
		return fmt.Errorf("invalid Windows executable")
	}
	var coff pe.FileHeader
	if _, err = f.Seek(header+4, io.SeekStart); err != nil {
		return err
	}
	if err = binary.Read(f, binary.LittleEndian, &coff); err != nil {
		return err
	}
	if coff.PointerToSymbolTable == 0 {
		return nil
	}
	if _, err = f.Seek(int64(coff.SizeOfOptionalHeader), io.SeekCurrent); err != nil {
		return err
	}
	for i := uint16(0); i < coff.NumberOfSections; i++ {
		var section pe.SectionHeader32
		if err = binary.Read(f, binary.LittleEndian, &section); err != nil {
			return err
		}
		if section.Name != [8]byte{'.', 's', 'y', 'm', 't', 'a', 'b'} {
			continue
		}
		if section.PointerToRawData == coff.PointerToSymbolTable {
			return nil
		}
		if section.PointerToRawData == 0 || uint64(section.SizeOfRawData) < uint64(coff.NumberOfSymbols)*pe.COFFSymbolSize+4 {
			return fmt.Errorf("invalid COFF symbol section")
		}
		binary.LittleEndian.PutUint32(word[:], section.PointerToRawData)
		_, err = f.WriteAt(word[:], header+12)
		return err
	}
	return fmt.Errorf("missing COFF symbol section")
}

func writeResources(exe string, items []resource) error {
	path, err := windows.UTF16PtrFromString(exe)
	if err != nil {
		return err
	}
	h, _, err := begin.Call(uintptr(unsafe.Pointer(path)), 0)
	if h == 0 {
		return fmt.Errorf("BeginUpdateResource: %w", err)
	}
	for _, r := range items {
		if len(r.data) == 0 {
			end.Call(h, 1)
			return fmt.Errorf("empty resource: type %d, id %d", r.kind, r.id)
		}
		ok, _, err := update.Call(h, uintptr(r.kind), uintptr(r.id), 0, uintptr(unsafe.Pointer(&r.data[0])), uintptr(len(r.data)))
		if ok == 0 {
			end.Call(h, 1)
			return fmt.Errorf("UpdateResource: %w", err)
		}
	}
	if ok, _, err := end.Call(h, 0); ok == 0 {
		return fmt.Errorf("EndUpdateResource: %w", err)
	}
	return nil
}

// ICO files point to images by byte offset. A Windows group icon instead
// has 14-byte entries pointing to separate RT_ICON resources by numeric ID.
func icons(raw []byte) ([]resource, error) {
	if len(raw) < 6 || !bytes.Equal(raw[:4], []byte{0, 0, 1, 0}) {
		return nil, fmt.Errorf("invalid ICO header")
	}
	n := int(binary.LittleEndian.Uint16(raw[4:]))
	if n < 1 || len(raw) < 6+16*n {
		return nil, fmt.Errorf("invalid ICO entry count")
	}
	group := make([]byte, 6+n*14)
	copy(group, raw[:6])
	items := []resource{{windows.RT_GROUP_ICON, 1, group}}
	for i := 0; i < n; i++ {
		entry := raw[6+16*i:]
		size := int(binary.LittleEndian.Uint32(entry[8:]))
		offset := int(binary.LittleEndian.Uint32(entry[12:]))
		if size == 0 || offset < 6+n*16 || offset+size > len(raw) {
			return nil, fmt.Errorf("invalid ICO image %d", i)
		}
		target := group[6+14*i:]
		copy(target, entry[:12])
		binary.LittleEndian.PutUint16(target[12:], uint16(i+1))
		items = append(items, resource{windows.RT_ICON, windows.ResourceID(i + 1), raw[offset : offset+size]})
	}
	return items, nil
}
