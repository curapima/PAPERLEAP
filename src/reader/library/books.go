package library

import (
	"context"
	"errors"
	"io"
	"os"
	"path/filepath"
	"slices"
	"strings"

	"paperleap/reader"
)

type Item struct {
	Path, Name, Label string
	Folder, Root      bool
}

func folder(path string, root bool) Item {
	item := Item{Path: path, Name: filepath.Base(path), Label: "文件夹", Folder: true, Root: root}
	if root {
		item.Label = path
		if item.Name == string(os.PathSeparator) {
			item.Name = path
		}
	}
	return item
}

func (s *Store) Roots() []Item {
	s.mu.RLock()
	paths := slices.Clone(s.roots)
	s.mu.RUnlock()
	slices.SortStableFunc(paths, reader.NaturalCompare)
	items := make([]Item, 0, len(paths))
	for _, path := range paths {
		items = append(items, folder(path, true))
	}
	return items
}

type directory struct {
	image          string // the first image also represents the whole folder
	folders, books []string
}

// Scan only direct children. Automatic traversal never follows symlinks
// or junctions, so a loop in a library cannot trap a cover request.
func scan(ctx context.Context, path string, imagesOnly bool) (directory, error) {
	var d directory
	f, err := os.Open(path)
	if err != nil {
		return d, err
	}
	defer f.Close()
	for {
		if err := ctx.Err(); err != nil {
			return d, err
		}
		entries, err := f.ReadDir(256)
		for _, entry := range entries {
			name := entry.Name()
			switch {
			case entry.IsDir():
				if !imagesOnly {
					d.folders = append(d.folders, filepath.Join(path, name))
				}
			case !entry.Type().IsRegular():
				continue
			case reader.IsImage(name):
				if d.image == "" || reader.NaturalCompare(name, d.image) < 0 {
					d.image = filepath.Join(path, name)
					if imagesOnly {
						return d, nil
					}
				}
			case !imagesOnly:
				switch strings.ToLower(filepath.Ext(name)) {
				case ".pdf", ".zip", ".cbz", ".7z":
					d.books = append(d.books, filepath.Join(path, name))
				}
			}
		}
		if errors.Is(err, io.EOF) {
			break
		}
		if err != nil {
			return d, err
		}
	}
	slices.SortStableFunc(d.folders, reader.NaturalCompare)
	slices.SortStableFunc(d.books, reader.NaturalCompare)
	return d, nil
}

// ContainsImages distinguishes dropped image books from library roots
// without walking subfolders or opening any images.
func ContainsImages(ctx context.Context, path string) (bool, error) {
	d, err := scan(ctx, path, true)
	return d.image != "", err
}

// List includes one book for all images in the current directory, plus
// navigable child folders and standalone PDF or archive files.
func List(path string) ([]Item, error) {
	path = absolute(path)
	d, err := scan(context.Background(), path, false)
	if err != nil {
		return nil, err
	}
	items := make([]Item, 0, len(d.folders)+len(d.books)+1)
	if d.image != "" {
		items = append(items, Item{Path: path, Name: filepath.Base(path) + "（本文件夹）", Label: "图片漫画"})
	}
	for _, child := range d.folders {
		items = append(items, folder(child, false))
	}
	for _, book := range d.books {
		ext := filepath.Ext(book)
		items = append(items, Item{
			Path: book, Name: strings.TrimSuffix(filepath.Base(book), ext), Label: strings.ToUpper(ext[1:]),
		})
	}
	return items, nil
}

// Books builds a reading queue without opening any documents. Pass the
// parent of the current volume, including for an image-directory volume.
func Books(path string) ([]string, error) {
	path = absolute(path)
	d, err := scan(context.Background(), path, false)
	if err != nil {
		return nil, err
	}
	books := d.books
	if d.image != "" {
		books = append(books, path)
	}
	for _, child := range d.folders {
		if hasImages, err := ContainsImages(context.Background(), child); err == nil && hasImages {
			books = append(books, child)
		}
	}
	slices.SortStableFunc(books, reader.NaturalCompare)
	return books, nil
}

// Search breadth first so a nearby volume is preferred over an arbitrary
// book many levels down in the first series.
func coverFile(ctx context.Context, item Item) (string, error) {
	path := absolute(item.Path)
	info, err := os.Stat(path)
	if err != nil || !info.IsDir() {
		return path, err
	}
	pending := []string{path}
	for len(pending) != 0 {
		cur := pending[0]
		pending = pending[1:]
		if err := ctx.Err(); err != nil {
			return "", err
		}
		d, err := scan(ctx, cur, false)
		if err != nil {
			if cur == path || ctx.Err() != nil {
				return "", err
			}
			continue
		}
		if d.image != "" {
			return d.image, nil
		}
		if !item.Folder {
			break
		}
		if len(d.books) != 0 {
			return d.books[0], nil
		}
		pending = append(pending, d.folders...)
	}
	return "", os.ErrNotExist
}
