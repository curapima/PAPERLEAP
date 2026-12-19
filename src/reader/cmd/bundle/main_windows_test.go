package main

import (
	"debug/pe"
	"os"
	"os/exec"
	"path/filepath"
	"testing"
)

func TestBundleRoundTrip(t *testing.T) {
	if testing.Short() {
		t.Skip("compiles and launches an isolated test binary")
	}
	dir := t.TempDir()
	exe := filepath.Join(dir, "bundle.test.exe")
	goExe := filepath.Join(os.Getenv("GOROOT"), "bin", "go.exe")
	if os.Getenv("GOROOT") == "" {
		goExe = "go"
	}
	build := exec.Command(goExe, "test", "-mod=readonly", "-c", "-o", exe, "-ldflags", "-s -w -X main.bundled=yes",
		"../paperleap/native_windows.go", "../paperleap/native_windows_test.go")
	if out, err := build.CombinedOutput(); err != nil {
		t.Fatalf("build: %v\n%s", err, out)
	}
	for _, name := range []string{"pdfium.dll", "DirectML.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll", "comic-hd.onnx", "spanv2-denoise.onnx", "NOTICES.txt"} {
		if err := os.WriteFile(filepath.Join(dir, name), []byte(name), 0600); err != nil {
			t.Fatal(err)
		}
	}
	if err := bundle(exe, "../../../PAPERLEAP/Assets/app.ico", "../../../PAPERLEAP/app.manifest"); err != nil {
		t.Fatal(err)
	}
	binary, err := pe.Open(exe)
	if err != nil {
		t.Fatal(err)
	}
	defer binary.Close()
	if table := binary.Section(".symtab"); table == nil || table.Offset != binary.PointerToSymbolTable {
		t.Fatal("resource update left an invalid COFF symbol table offset")
	}
	if out, err := exec.Command(exe, "-test.v").CombinedOutput(); err != nil {
		t.Fatalf("extract: %v\n%s", err, out)
	}
}
