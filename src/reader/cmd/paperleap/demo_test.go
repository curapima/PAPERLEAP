package main

import (
	"errors"
	"os"
	"testing"

	"paperleap/reader"
)

func TestDemoOpensRealCBZAndReleasesIt(t *testing.T) {
	doc, err := openDemo()
	if err != nil {
		t.Fatal(err)
	}
	defer doc.Close()
	if doc.Count() != 9 {
		t.Fatalf("got %d pages", doc.Count())
	}
	for i := range doc.Count() {
		size, err := doc.Size(t.Context(), i)
		if err != nil || size != (reader.Size{Width: 1000, Height: 1400}) {
			t.Fatalf("page %d metadata = %+v, %v", i+1, size, err)
		}
		page, err := doc.Render(t.Context(), reader.FullPage(i, 250))
		if err != nil || page.Rect.Dx() != 250 || page.Rect.Dy() != 350 {
			t.Fatalf("page %d decode failed: %v", i+1, err)
		}
	}
	if err := doc.Close(); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(doc.(*demoBook).path); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("temp archive still accessible: %v", err)
	}
	if err := doc.Close(); err != nil {
		t.Fatal(err)
	}
}
