package online

import (
	"context"
	"errors"
	"os"

	"paperleap/reader"
)

func (s *Store) Downloaded(pages []Page) int {
	n := 0
	for _, p := range pages {
		if validImageFile(s.offline(p)) {
			n++
		}
	}
	return n
}
func (s *Store) Remove(pages []Page) error {
	for _, p := range pages {
		path := s.offline(p)
		if path == "" {
			continue
		}
		if err := os.Remove(path); err != nil && !os.IsNotExist(err) {
			return err
		}
	}
	return nil
}

func (s *Store) Download(ctx context.Context, src *Source, comic, chapter string, progress func(int, int)) error {
	pages, err := s.Pages(ctx, src, comic, chapter, false)
	if err != nil {
		return err
	}
	saved := s.Downloaded(pages)
	if progress != nil {
		progress(saved, len(pages))
	}
	for _, p := range pages {
		if err = ctx.Err(); err != nil {
			return err
		}
		path := s.offline(p)
		if path == "" {
			return errors.New("章节索引缺失，无法保存离线页")
		}
		if validImageFile(path) {
			continue
		}
		data, err := s.Image(ctx, src, p, reader.Background)
		if err != nil {
			return err
		}
		if err = ctx.Err(); err != nil {
			return err
		}
		if err = writeAtomic(path, data); err != nil {
			return err
		}
		saved++
		if progress != nil {
			progress(saved, len(pages))
		}
	}
	return nil
}

// Prime just the entrance to the adjacent chapter. The reader owns all
// speculative work within the current chapter.
func (s *Store) Prefetch(ctx context.Context, src *Source, comic, chapter string, back bool) {
	pages, err := s.Pages(ctx, src, comic, chapter, false)
	if err != nil {
		return
	}
	n := 3
	if src.Metered {
		n = 1
	}
	for i := 0; i < min(n, len(pages)); i++ {
		idx := i
		if back {
			idx = len(pages) - 1 - i
		}
		if _, err := s.Image(ctx, src, pages[idx], reader.Prefetch); err != nil {
			return
		}
	}
}
