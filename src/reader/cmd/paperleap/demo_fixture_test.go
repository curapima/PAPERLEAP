package main

import (
	"archive/zip"
	"embed"
	"errors"
	"os"
	"sync"

	"paperleap/reader"
)

// Mountain Line is an original nine-page test book. Feed it through the
// ordinary file-backed CBZ reader so the cover, metadata and page decoders
// follow the same path as the user's books.
//
//go:embed demo/*.jpg
var demoPages embed.FS

type demoBook struct {
	reader.Document
	path string
	once sync.Once
	err  error
}

func (d *demoBook) Close() error {
	d.once.Do(func() {
		closeErr := d.Document.Close()
		d.err = errors.Join(closeErr, os.Remove(d.path))
	})
	return d.err
}

func openDemo() (reader.Document, error) {
	f, err := os.CreateTemp("", "PAPERLEAP-sample-*.cbz")
	if err != nil {
		return nil, err
	}
	z := zip.NewWriter(f)
	err = errors.Join(z.AddFS(demoPages), z.Close(), f.Close())
	if err == nil {
		var doc reader.Document
		doc, err = reader.Open(f.Name(), "")
		if err == nil {
			return &demoBook{Document: doc, path: f.Name()}, nil
		}
	}
	return nil, errors.Join(err, os.Remove(f.Name()))
}
