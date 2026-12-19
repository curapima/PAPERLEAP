package main

import (
	"bytes"
	"crypto/rand"
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"

	"golang.org/x/sys/windows"
)

// package.ps1 sets this flag before attaching resources. A damaged release
// must not silently start using arbitrary DLLs placed beside the executable.
var bundled string

func nativeDirectory(root string) (string, error) {
	if bundled == "" {
		exe, err := os.Executable()
		return filepath.Dir(exe), err
	}
	files := make(map[string][]byte)
	version := sha256.New()
	for id, name := range []string{"pdfium.dll", "DirectML.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll", "comic-hd.onnx", "spanv2-denoise.onnx", "NOTICES.txt"} {
		res, err := windows.FindResource(0, windows.ResourceID(101+id), windows.RT_RCDATA)
		if err != nil {
			return "", fmt.Errorf("缺少内置文件 %s: %w", name, err)
		}
		data, err := windows.LoadResourceData(0, res)
		if err != nil {
			return "", err
		}
		files[name] = data
		hash := sha256.Sum256(data)
		version.Write([]byte(name))
		version.Write(hash[:])
	}
	base, err := filepath.Abs(root)
	if err != nil {
		return "", err
	}
	if err := os.MkdirAll(base, 0700); err != nil {
		return "", err
	}
	profile, err := os.OpenRoot(base)
	if err != nil {
		return "", err
	}
	defer profile.Close()
	subdir := filepath.Join("runtime", fmt.Sprintf("%x", version.Sum(nil)[:16]))
	if err := profile.MkdirAll(subdir, 0700); err != nil {
		return "", err
	}
	dir, err := profile.OpenRoot(subdir)
	if err != nil {
		return "", err
	}
	defer dir.Close()
	for name, data := range files {
		if err := ensureResource(dir, name, data); err != nil {
			return "", fmt.Errorf("无法准备 %s: %w", name, err)
		}
	}
	return filepath.Join(base, subdir), nil
}

func matchesResource(dir *os.Root, name string, data []byte) bool {
	info, err := dir.Lstat(name)
	if err != nil || !info.Mode().IsRegular() || info.Size() != int64(len(data)) {
		return false
	}
	f, err := dir.Open(name)
	if err != nil {
		return false
	}
	defer f.Close()
	buf := make([]byte, 128<<10)
	for len(data) > 0 {
		part := buf[:min(len(buf), len(data))]
		if _, err := io.ReadFull(f, part); err != nil || !bytes.Equal(part, data[:len(part)]) {
			return false
		}
		data = data[len(part):]
	}
	return true
}

// Publish a complete file atomically. A second instance may already have
// installed and loaded the same DLL, making rename fail on Windows.
func ensureResource(dir *os.Root, name string, data []byte) error {
	if matchesResource(dir, name, data) {
		return nil
	}
	tmp := rand.Text() + ".tmp"
	f, err := dir.OpenFile(tmp, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	defer dir.Remove(tmp)
	_, err = f.Write(data)
	if err = errors.Join(err, f.Close()); err != nil {
		return err
	}
	if err = dir.Rename(tmp, name); err != nil && !matchesResource(dir, name, data) {
		return err
	}
	return nil
}
