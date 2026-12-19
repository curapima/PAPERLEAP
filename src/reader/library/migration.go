package library

import (
	"encoding/hex"
	"errors"
	"io"
	"io/fs"
	"os"
	"path/filepath"
	"strings"
)

// Keep the two original migration markers independent. Users who already
// imported their books may still have valid image cache entries to import.
func migrate(dir string) error {
	if !strings.EqualFold(filepath.Base(dir), "PAPERLEAP") {
		return nil
	}
	legacy := filepath.Join(filepath.Dir(dir), "ComicAgain")
	books := importOnce(legacy, dir, ".legacy-import-complete", func() error {
		for _, name := range []string{rootsFile, historyFile, settingsFile, "online-shelf.json", "online-shelf.json.bak"} {
			if err := copyMissing(filepath.Join(legacy, name), filepath.Join(dir, name)); err != nil {
				return err
			}
		}
		for _, name := range []string{"source-settings", "shelf-covers"} {
			err := filepath.WalkDir(filepath.Join(legacy, name), func(path string, entry fs.DirEntry, err error) error {
				if err != nil || !entry.Type().IsRegular() {
					return err
				}
				rel, err := filepath.Rel(legacy, path)
				if err != nil {
					return err
				}
				return copyMissing(path, filepath.Join(dir, rel))
			})
			if err != nil && !errors.Is(err, os.ErrNotExist) {
				return err
			}
		}
		return nil
	})

	source := filepath.Join(legacy, "online-cache")
	cache := importOnce(source, dir, ".legacy-cache-import-complete", func() error {
		entries, err := os.ReadDir(source)
		if err != nil {
			return err
		}
		for _, file := range entries {
			name := file.Name()
			if !file.Type().IsRegular() || len(name) != 64+len(".image") || !strings.EqualFold(name[64:], ".image") {
				continue
			}
			if _, err := hex.DecodeString(name[:64]); err != nil {
				continue
			}
			info, err := file.Info()
			if err != nil {
				return err
			}
			if info.Size() <= 0 || info.Size() > 32<<20 {
				continue
			}
			if err := copyMissing(filepath.Join(source, name), filepath.Join(dir, "online-cache", name)); err != nil {
				return err
			}
		}
		return nil
	})
	return errors.Join(books, cache)
}

func importOnce(source, dir, marker string, copyFiles func() error) error {
	path := filepath.Join(dir, marker)
	if _, err := os.Lstat(path); !errors.Is(err, os.ErrNotExist) {
		return err
	}
	info, err := os.Lstat(source)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil || !info.IsDir() {
		return err
	}
	if err := copyFiles(); err != nil {
		return err
	}
	if err := os.MkdirAll(dir, 0700); err != nil {
		return err
	}
	return os.WriteFile(path, []byte("PAPERLEAP import completed."), 0600)
}

func copyMissing(src, dst string) error {
	info, err := os.Lstat(src)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil || !info.Mode().IsRegular() {
		return err
	}
	if err := os.MkdirAll(filepath.Dir(dst), 0700); err != nil {
		return err
	}
	out, err := os.OpenFile(dst, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if errors.Is(err, os.ErrExist) {
		return nil
	}
	if err != nil {
		return err
	}
	return copyTo(src, out)
}

func backupCorrupt(path string) error {
	out, err := os.CreateTemp(filepath.Dir(path), filepath.Base(path)+".invalid-*")
	if err != nil {
		return err
	}
	return copyTo(path, out)
}

func copyTo(src string, out *os.File) error {
	in, err := os.Open(src)
	if err == nil {
		_, err = io.Copy(out, in)
		in.Close()
	}
	if err = errors.Join(err, out.Close()); err != nil {
		os.Remove(out.Name())
	}
	return err
}
