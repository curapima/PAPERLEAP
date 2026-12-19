package library

import (
	"archive/zip"
	"bytes"
	"context"
	"errors"
	"image"
	"image/color"
	"image/draw"
	"image/png"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"testing"
)

func TestRootFoldersPersistAndForgetWithoutDeletingBooks(t *testing.T) {
	dir := t.TempDir()
	root := filepath.Join(dir, "漫画")
	path := filepath.Join(root, "1.pdf")
	write(t, path, "sample")
	s := openProfile(t, dir)
	if err := s.AddRoot(path); err == nil {
		t.Fatal("allowed book as root")
	}
	for _, entry := range []string{root, root + string(os.PathSeparator)} {
		if err := s.AddRoot(entry); err != nil {
			t.Fatal(err)
		}
	}
	flush(t, s)
	s = openProfile(t, dir)
	got := s.Roots()
	if len(got) != 1 || !got[0].Root || !got[0].Folder || got[0].Name != "漫画" || got[0].Path != root {
		t.Fatalf("roots %+v", got)
	}
	s.RemoveRoot(strings.ToUpper(root))
	flush(t, s)
	if len(openProfile(t, dir).Roots()) != 0 || read(t, path) != "sample" {
		t.Fatal("removing the root changed a book or left it in the profile")
	}
}

func TestListAndVolumeQueueRespectDirectChildren(t *testing.T) {
	dir := filepath.Join(t.TempDir(), "Series")
	for _, path := range []string{"v10.7z", "v2.ZIP", "v12.pdf", "v3.cbz", "v4/1.webp", "v11/1/01.jpg", "v6/1.PNG",
		"page10.png", "page2.jpg", "ignored.exe", "notes.txt"} {
		write(t, filepath.Join(dir, path), "sample")
	}
	items, err := List(dir)
	if err != nil {
		t.Fatal(err)
	}
	names := []string{}
	for _, item := range items {
		names = append(names, item.Name)
	}
	if !slices.Equal(names, []string{"Series（本文件夹）", "v4", "v6", "v11", "v2", "v3", "v10", "v12"}) ||
		items[0].Folder || !items[1].Folder || items[1].Root || items[4].Label != "ZIP" {
		t.Fatalf("items %+v", items)
	}
	queue, err := Books(dir)
	if err != nil {
		t.Fatal(err)
	}
	for i := range queue {
		queue[i] = filepath.Base(queue[i])
	}
	if !slices.Equal(queue, []string{"Series", "v2.ZIP", "v3.cbz", "v4", "v6", "v10.7z", "v12.pdf"}) {
		t.Fatalf("queue %+v", queue)
	}
	for child, want := range map[string]bool{"v4": true, "v6": true, "v11": false} {
		if got, err := ContainsImages(t.Context(), filepath.Join(dir, child)); err != nil || got != want {
			t.Fatal(child, got, err)
		}
	}
}

func imageData(t *testing.T, h int, c color.RGBA) string {
	t.Helper()
	img := image.NewRGBA(image.Rect(0, 0, 48, h))
	draw.Draw(img, img.Bounds(), image.NewUniform(c), image.Point{}, draw.Src)
	var buf bytes.Buffer
	if err := png.Encode(&buf, img); err != nil {
		t.Fatal(err)
	}
	return buf.String()
}

func TestCoverUsesNaturalOrderCachesAndInvalidates(t *testing.T) {
	dir := t.TempDir()
	series := filepath.Join(dir, "漫画")
	first := filepath.Join(series, "2", "p2.png")
	red := color.RGBA{R: 230, A: 255}
	blue := color.RGBA{B: 230, A: 255}
	write(t, filepath.Join(series, "1", "nested", "p1.png"), imageData(t, 80, blue))
	write(t, filepath.Join(series, "2", "p10.png"), imageData(t, 80, blue))
	write(t, first, imageData(t, 80, red))
	s := openProfile(t, dir)
	root := folder(series, true)
	var group sync.WaitGroup
	var covers [10]*image.RGBA
	for i := range covers {
		group.Go(func() {
			img, err := s.Cover(t.Context(), root, "")
			if err != nil {
				t.Error(err)
			}
			covers[i] = img
		})
	}
	group.Wait()
	for _, img := range covers {
		if img == nil || img != covers[0] || img.RGBAAt(0, 0).R < 200 || img.Bounds().Dx() != 360 {
			t.Fatal("wrong or duplicate cover")
		}
	}
	info, err := os.Stat(first)
	if err != nil {
		t.Fatal(err)
	}
	disk := filepath.Join(dir, "cover-cache", coverName(first, info))
	if img := readThumbnail(disk); img == nil || img.RGBAAt(0, 0).R < 200 {
		t.Fatalf("thumbnail not persisted at %s", disk)
	}
	if img, err := openProfile(t, dir).Cover(t.Context(), Item{Path: filepath.Dir(first)}, ""); err != nil || img.RGBAAt(0, 0).R < 200 {
		t.Fatalf("disk thumbnail unavailable: %v", err)
	}
	write(t, first, imageData(t, 800, blue))
	img, err := s.Cover(t.Context(), root, "")
	if err != nil || img.Bounds().Dy() > 1080 || img.RGBAAt(0, 0).B < 200 {
		t.Fatalf("stale or oversized thumbnail: %v", err)
	}
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	if _, err := s.Cover(ctx, root, ""); !errors.Is(err, context.Canceled) {
		t.Fatalf("ignored cancellation: %v", err)
	}
}

func TestArchiveCoverRebuildsInvalidThumbnail(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "01.cbz")
	var buf bytes.Buffer
	z := zip.NewWriter(&buf)
	page, err := z.Create("chapter/p01.png")
	if err != nil {
		t.Fatal(err)
	}
	if _, err := page.Write([]byte(imageData(t, 64, color.RGBA{G: 255, A: 255}))); err != nil {
		t.Fatal(err)
	}
	if err := z.Close(); err != nil {
		t.Fatal(err)
	}
	write(t, path, buf.String())
	info, err := os.Stat(path)
	if err != nil {
		t.Fatal(err)
	}
	disk := filepath.Join(dir, "cover-cache", coverName(path, info))
	write(t, disk, "bad")
	img, err := openProfile(t, dir).Cover(t.Context(), folder(dir, true), "")
	if err != nil || img.RGBAAt(0, 0).G < 200 || readThumbnail(disk) == nil {
		t.Fatalf("failed to restore CBZ cover: %v", err)
	}
}
