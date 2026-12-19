package library

import (
	"container/list"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"image"
	"image/draw"
	"image/jpeg"
	"io"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"time"

	"paperleap/reader"
)

const (
	coverWidth  = 360
	memoryLimit = 96 << 20
	diskLimit   = 256 << 20
)

type coverCache struct {
	mu        sync.Mutex
	inFlight  map[string]*coverLoad
	byName    map[string]*list.Element
	lru       list.List
	bytes     int
	diskMu    sync.Mutex
	files     map[string]thumbnail
	diskBytes int64
}

type thumbnail struct {
	name     string
	size     int64
	modified time.Time
}

type coverLoad struct {
	name   string
	ready  chan struct{}
	pixels *image.RGBA
	err    error
}

// Match the previous cover-cache key, including .NET's 100 ns UTC ticks.
func coverName(path string, info os.FileInfo) string {
	t := info.ModTime()
	ticks := (t.Unix()+62135596800)*10000000 + int64(t.Nanosecond()/100)
	key := fmt.Sprintf("%s\n%d\n%d\nv1", strings.ToUpper(path), info.Size(), ticks)
	return fmt.Sprintf("%X.jpg", sha256.Sum256([]byte(key)))
}

// Cover performs blocking document work. Call it from a background worker
// and treat the result as read-only. Shared loads survive cancelled waiters.
func (s *Store) Cover(ctx context.Context, item Item, pdfiumDLL string) (*image.RGBA, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	path, err := coverFile(ctx, item)
	if err != nil {
		return nil, err
	}
	info, err := os.Stat(path)
	if err != nil {
		return nil, err
	}
	name := coverName(path, info)
	c := &s.covers
	for {
		if err := ctx.Err(); err != nil {
			return nil, err
		}
		c.mu.Lock()
		if el := c.byName[name]; el != nil {
			c.lru.MoveToFront(el)
			c.mu.Unlock()
			return el.Value.(*coverLoad).pixels, nil
		}
		if pending := c.inFlight[name]; pending != nil {
			c.mu.Unlock()
			select {
			case <-ctx.Done():
				return nil, ctx.Err()
			case <-pending.ready:
				if errors.Is(pending.err, context.Canceled) || errors.Is(pending.err, context.DeadlineExceeded) {
					// The first request left the view. Retry under our context.
					continue
				}
				return pending.pixels, pending.err
			}
		}
		call := &coverLoad{name: name, ready: make(chan struct{})}
		if c.inFlight == nil {
			c.inFlight = make(map[string]*coverLoad)
			c.byName = make(map[string]*list.Element)
		}
		c.inFlight[name] = call
		c.mu.Unlock()

		diskPath := filepath.Join(s.dir, "cover-cache", name)
		call.pixels = readThumbnail(diskPath)
		if call.pixels == nil {
			call.pixels, call.err = renderCover(ctx, path, pdfiumDLL)
			if call.err == nil {
				c.persist(diskPath, call.pixels)
			}
		}
		c.mu.Lock()
		delete(c.inFlight, name)
		if call.err == nil {
			c.byName[name] = c.lru.PushFront(call)
			c.bytes += cap(call.pixels.Pix)
			for c.bytes > memoryLimit {
				old := c.lru.Remove(c.lru.Back()).(*coverLoad)
				c.bytes -= cap(old.pixels.Pix)
				delete(c.byName, old.name)
			}
		}
		close(call.ready)
		c.mu.Unlock()
		return call.pixels, call.err
	}
}

func renderCover(ctx context.Context, path, pdfiumDLL string) (*image.RGBA, error) {
	doc, err := reader.Open(path, pdfiumDLL)
	if err != nil {
		return nil, err
	}
	defer doc.Close()
	size, err := doc.Size(ctx, 0)
	if err != nil {
		return nil, err
	}
	req := reader.FullPage(0, coverWidth)
	req.Priority, req.Purpose = reader.Background, reader.Thumbnail
	// Some comics contain an entire chapter as a single long strip.
	if size.Height > 3*size.Width {
		req.Region.Height = 3 * size.Width / size.Height
	}
	return doc.Render(ctx, req)
}

func readThumbnail(path string) *image.RGBA {
	f, err := os.Open(path)
	if err != nil {
		return nil
	}
	defer f.Close()
	config, err := jpeg.DecodeConfig(io.LimitReader(f, 4<<20))
	if err != nil || config.Width > 1024 || config.Height > 2048 {
		return nil
	}
	if _, err := f.Seek(0, 0); err != nil {
		return nil
	}
	img, err := jpeg.Decode(io.LimitReader(f, 4<<20))
	if err != nil {
		return nil
	}
	pixels := image.NewRGBA(img.Bounds())
	draw.Draw(pixels, pixels.Bounds(), img, image.Point{}, draw.Src)
	return pixels
}

func (c *coverCache) persist(path string, img *image.RGBA) {
	if err := replaceFile(path, func(w io.Writer) error {
		return jpeg.Encode(w, img, &jpeg.Options{Quality: 82})
	}); err != nil {
		return
	}
	dir := filepath.Dir(path)
	c.diskMu.Lock()
	defer c.diskMu.Unlock()
	if c.files == nil {
		c.files = make(map[string]thumbnail)
		entries, _ := os.ReadDir(dir)
		for _, e := range entries {
			name := e.Name()
			if !e.Type().IsRegular() || len(name) != 68 || !strings.EqualFold(name[64:], ".jpg") {
				continue
			}
			if _, err := hex.DecodeString(name[:64]); err != nil {
				continue
			}
			if info, err := e.Info(); err == nil {
				c.track(info)
			}
		}
	} else if info, err := os.Stat(path); err == nil {
		c.track(info)
	}
	if c.diskBytes <= diskLimit {
		return
	}
	files := make([]thumbnail, 0, len(c.files))
	for _, file := range c.files {
		files = append(files, file)
	}
	slices.SortFunc(files, func(a, b thumbnail) int { return a.modified.Compare(b.modified) })
	for _, file := range files {
		if c.diskBytes <= diskLimit-diskLimit/10 {
			break
		}
		err := os.Remove(filepath.Join(dir, file.name))
		if err == nil || errors.Is(err, os.ErrNotExist) {
			c.diskBytes -= file.size
			delete(c.files, file.name)
		}
	}
}

func (c *coverCache) track(info os.FileInfo) {
	c.diskBytes += info.Size() - c.files[info.Name()].size
	c.files[info.Name()] = thumbnail{info.Name(), info.Size(), info.ModTime()}
}
