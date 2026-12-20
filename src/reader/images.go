package reader

import (
	"container/list"
	"context"
	"errors"
	"fmt"
	"image"
	"io"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
)

const maxImagePages = 100_000

type imagePage struct {
	name string
	size atomic.Pointer[Size]
	// Archive members have an opener. Standalone files are statted on each
	// open so a modified file cannot trick the decoder into skipping its limits.
	open   func() (io.ReadCloser, error)
	length uint64
	crc    uint32
	stream *solidStream
	offset int
	cached *list.Element
}

type rawBytesCache struct {
	mu      sync.Mutex
	budget  int
	used    int
	entries map[int]*list.Element
	recent  list.List
}

type cachedBytes struct {
	index int
	data  []byte
}

func (c *rawBytesCache) get(index int) ([]byte, bool) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if el := c.entries[index]; el != nil {
		c.recent.MoveToFront(el)
		return el.Value.(cachedBytes).data, true
	}
	return nil, false
}

func (c *rawBytesCache) put(index int, data []byte) {
	if len(data) > c.budget {
		return
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.entries == nil {
		return
	}
	if el := c.entries[index]; el != nil {
		c.recent.MoveToFront(el)
		return
	}
	for c.used+len(data) > c.budget && c.recent.Len() > 0 {
		old := c.recent.Remove(c.recent.Back()).(cachedBytes)
		delete(c.entries, old.index)
		c.used -= len(old.data)
	}
	c.entries[index] = c.recent.PushFront(cachedBytes{index: index, data: data})
	c.used += len(data)
}

func (c *rawBytesCache) clear() {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.entries = nil
	c.recent.Init()
	c.used = 0
}

type imageDocument struct {
	mu      sync.RWMutex
	closed  bool
	pages   []*imagePage
	archive io.Closer
	seven   *sevenCache
	zipRaw  *rawBytesCache
}

// OpenImages opens one file, immediate children of a directory, or a ZIP,
// CBZ, or 7z archive. Only the first page is probed eagerly.
func OpenImages(path string) (Document, error) {
	if strings.TrimSpace(path) == "" {
		return nil, ErrInvalid
	}
	name, err := filepath.Abs(path)
	if err != nil {
		return nil, err
	}
	info, err := os.Stat(name)
	if err != nil {
		return nil, err
	}
	d := new(imageDocument)
	switch {
	case info.IsDir():
		err = d.indexFolder(name)
	case !info.Mode().IsRegular():
		return nil, ErrInvalid
	case IsImage(name):
		d.pages = []*imagePage{{name: name}}
	case strings.EqualFold(filepath.Ext(name), ".7z"):
		err = d.indexSeven(name)
	case strings.EqualFold(filepath.Ext(name), ".cbz"), strings.EqualFold(filepath.Ext(name), ".zip"):
		d.zipRaw = &rawBytesCache{budget: 32 << 20, entries: make(map[int]*list.Element)}
		err = d.indexZip(name)
	default:
		return nil, ErrInvalid
	}
	if err == nil && len(d.pages) == 0 {
		err = fmt.Errorf("no image pages: %w", ErrInvalid)
	}
	if err == nil {
		slices.SortStableFunc(d.pages, func(a, b *imagePage) int { return NaturalCompare(a.name, b.name) })
		_, err = d.Size(context.Background(), 0)
	}
	if err != nil {
		d.Close()
		return nil, err
	}
	return d, nil
}

func (d *imageDocument) indexFolder(path string) error {
	folder, err := os.Open(path)
	if err != nil {
		return err
	}
	defer folder.Close()
	for {
		entries, err := folder.ReadDir(256)
		for _, entry := range entries {
			if entry.Type().IsRegular() && IsImage(entry.Name()) {
				if len(d.pages) >= maxImagePages {
					return ErrTooLarge
				}
				d.pages = append(d.pages, &imagePage{name: filepath.Join(path, entry.Name())})
			}
		}
		if errors.Is(err, io.EOF) {
			return nil
		}
		if err != nil {
			return err
		}
	}
}

func (d *imageDocument) Count() int { return len(d.pages) }

func (d *imageDocument) page(ctx context.Context, index int) (*imagePage, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if d.closed {
		return nil, ErrClosed
	}
	if index < 0 || index >= len(d.pages) {
		return nil, ErrPage
	}
	return d.pages[index], nil
}

func (d *imageDocument) knownSize(index int) (Size, bool) {
	// pages is immutable after indexing and size is atomic. Avoid waiting
	// behind a closing document that is still draining native decoders.
	if index < 0 || index >= len(d.pages) {
		return Size{}, false
	}
	if s := d.pages[index].size.Load(); s != nil {
		return *s, true
	}
	return Size{}, false
}

func (d *imageDocument) Size(ctx context.Context, index int) (Size, error) {
	d.mu.RLock()
	defer d.mu.RUnlock()
	p, err := d.page(ctx, index)
	if err != nil {
		return Size{}, err
	}
	if s := p.size.Load(); s != nil {
		return *s, nil
	}
	var size Size
	if p.stream != nil {
		data, err := d.seven.extract(ctx, p)
		if err != nil {
			return Size{}, err
		}
		size, err = ImageSize(data)
		if err != nil {
			return Size{}, err
		}
	} else {
		r, length, err := p.reader()
		if err != nil {
			return Size{}, err
		}
		defer r.Close()
		size, err = readImageSize(imageReader{ctx, io.LimitReader(r, int64(length))})
		if err != nil {
			return Size{}, err
		}
	}
	p.size.Store(&size)
	return size, nil
}

// WarmMetadata is best effort. A damaged later page should not prevent
// reading the rest of a chapter. Solid streams are probed on first use.
func (d *imageDocument) WarmMetadata(ctx context.Context, start int) error {
	d.mu.RLock()
	closed := d.closed
	d.mu.RUnlock()
	if closed {
		return ErrClosed
	}
	for i := max(0, start); i < d.Count(); i++ {
		if err := ctx.Err(); err != nil {
			return err
		}
		p := d.pages[i]
		if p.stream != nil && len(p.stream.members) > 1 {
			continue
		}
		if _, err := d.Size(ctx, i); errors.Is(err, ErrClosed) {
			return err
		}
	}
	return ctx.Err()
}

func (p *imagePage) reader() (io.ReadCloser, uint64, error) {
	if p.open != nil {
		r, err := p.open()
		return r, p.length, err
	}
	f, err := os.Open(p.name)
	if err != nil {
		return nil, 0, err
	}
	stat, err := f.Stat()
	if err != nil || !stat.Mode().IsRegular() || uint64(stat.Size()) > maxImageBytes {
		f.Close()
		if err != nil {
			return nil, 0, err
		}
		return nil, 0, ErrTooLarge
	}
	return f, uint64(stat.Size()), nil
}

func (p *imagePage) read(ctx context.Context) ([]byte, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	r, length, err := p.reader()
	if err != nil {
		return nil, err
	}
	defer r.Close()
	buf := make([]byte, int(length))
	source := imageReader{ctx, r}
	if _, err := io.ReadFull(source, buf); err != nil {
		return nil, err
	}
	// Read to EOF so zip verifies the checksum and catches inconsistent lengths.
	var extra [1]byte
	n, err := source.Read(extra[:])
	if n != 0 || err == nil {
		return nil, ErrInvalid
	}
	if err != io.EOF {
		return nil, err
	}
	return buf, nil
}

func (d *imageDocument) Render(ctx context.Context, req Request) (*image.RGBA, error) {
	d.mu.RLock()
	defer d.mu.RUnlock()
	page, err := d.page(ctx, req.Page)
	if err != nil {
		return nil, err
	}
	if err := req.validate(); err != nil {
		return nil, err
	}
	var data []byte
	if page.stream != nil {
		data, err = d.seven.extract(ctx, page)
	} else if d.zipRaw != nil && page.open != nil {
		if cached, ok := d.zipRaw.get(req.Page); ok {
			data = cached
		} else {
			data, err = page.read(ctx)
			if err == nil {
				d.zipRaw.put(req.Page, data)
			}
		}
	} else {
		data, err = page.read(ctx)
	}
	if err != nil {
		return nil, err
	}
	var size Size
	if page.open != nil {
		if s := page.size.Load(); s != nil {
			size = *s
		}
	}
	if !size.Valid() {
		size, err = ImageSize(data)
		if err != nil {
			return nil, err
		}
		page.size.Store(&size)
	}
	return decodeSizedImage(ctx, data, size, req)
}

func (d *imageDocument) Close() error {
	d.mu.Lock()
	defer d.mu.Unlock()
	if d.closed {
		return nil
	}
	d.closed = true
	// Keep the immutable page count, but release archive records, decoder
	// state and raw entry buffers even if callers keep a closed document.
	for _, p := range d.pages {
		p.cached = nil
		p.open = nil
	}
	d.seven = nil
	if d.zipRaw != nil {
		d.zipRaw.clear()
		d.zipRaw = nil
	}
	if d.archive != nil {
		err := d.archive.Close()
		d.archive = nil
		return err
	}
	return nil
}
