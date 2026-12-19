package main

import (
	"bytes"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestNativeDirectory(t *testing.T) {
	root := t.TempDir()
	dir, err := nativeDirectory(root)
	if err != nil {
		t.Fatal(err)
	}
	if bundled == "" {
		exe, err := os.Executable()
		if err != nil || dir != filepath.Dir(exe) {
			t.Fatalf("dev dependencies: %q %v", dir, err)
		}
		return
	}
	if !strings.HasPrefix(dir, filepath.Join(root, "runtime")+string(os.PathSeparator)) {
		t.Fatalf("runtime outside profile: %s", dir)
	}
	for _, name := range []string{"pdfium.dll", "DirectML.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll", "comic-hd.onnx", "spanv2-denoise.onnx", "NOTICES.txt"} {
		if info, err := os.Stat(filepath.Join(dir, name)); err != nil || info.Size() == 0 {
			t.Fatalf("missing resource %q: %v", name, err)
		}
	}
	if second, err := nativeDirectory(root); err != nil || second != dir {
		t.Fatalf("unstable extraction: %q %v", second, err)
	}
}

func TestNativeFileIsVerifiedAndRepaired(t *testing.T) {
	dir, err := os.OpenRoot(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	defer dir.Close()
	name := "fixture.dll"
	data := bytes.Repeat([]byte("expected"), 1<<16)
	if err := dir.WriteFile(name, make([]byte, len(data)), 0600); err != nil {
		t.Fatal(err)
	}
	if err := ensureResource(dir, name, data); err != nil {
		t.Fatal(err)
	}
	if b, err := dir.ReadFile(name); err != nil || !bytes.Equal(b, data) {
		t.Fatalf("failed to repair: %v", err)
	}
}
