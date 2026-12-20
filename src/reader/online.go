package reader

import (
	"container/list"
	"context"
	"fmt"
	"image"
	"sync"
)

// FetchPage supplies the original encoded bytes from a source, download or
// offline cache. Each successful result is immutable. Honor cancellation;
// source-specific auth, retries, persistence and quotas stay outside the decoder.
type FetchPage func(ctx context.Context, index int, priority Priority) ([]byte, error)

type ChapterOptions struct {
	Metered    bool
	ByteBudget int // encoded page cache, default 64 MiB
	Parallel   int // speculative downloads, default 3. Two further slots reserved for visible pages.
	// InvalidPage lets a persistent cache bypass a corrupt image on retry.
	// The callback may run concurrently and receives the original read-only bytes.
	InvalidPage func(index int, data []byte)
}
type transfer struct {
	index          int
	done, promoted chan struct{}
	visible        bool
	consumers      int
	ctx            context.Context
	cancel         context.CancelFunc
	data           []byte
	err            error
}

type Chapter struct {
	fetch               FetchPage
	invalidPage         func(int, []byte)
	metered             bool
	visible, background chan struct{}
	mu                  sync.Mutex
	closed              bool
	pending             map[int]*transfer
	transfers           sync.WaitGroup
	sizes               []Size
	resolved            []bool
	hot                 map[int]*list.Element
	recent              list.List
	budget, used        int
}

// NewChapter performs no network I/O. Unknown dimensions are resolved before
// spread fitting; an optional size hint is used only for synchronous metadata.
func NewChapter(sizes []Size, fetch FetchPage, opts ChapterOptions) (*Chapter, error) {
	if len(sizes) == 0 || len(sizes) > 10000 || fetch == nil || opts.ByteBudget < 0 || opts.Parallel < 0 || opts.Parallel > 32 {
		return nil, ErrInvalid
	}
	if opts.Parallel == 0 {
		opts.Parallel = 3
	}
	if opts.ByteBudget == 0 {
		opts.ByteBudget = 64 << 20
	}
	c := &Chapter{
		resolved: make([]bool, len(sizes)),
		fetch:    fetch, invalidPage: opts.InvalidPage, metered: opts.Metered, budget: opts.ByteBudget,
		visible: make(chan struct{}, 2), background: make(chan struct{}, opts.Parallel),
		hot: make(map[int]*list.Element), pending: make(map[int]*transfer), sizes: append([]Size(nil), sizes...),
	}
	for i, s := range c.sizes {
		if !s.Valid() {
			c.sizes[i] = Size{1000, 1400}
		}
	}
	return c, nil
}
func (c *Chapter) Count() int       { return len(c.sizes) }
func (c *Chapter) Cancelable() bool { return true }
func (c *Chapter) known(index int) bool {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.resolved[index]
}

func (c *Chapter) knownSize(index int) (Size, bool) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.closed || index < 0 || index >= len(c.sizes) || !c.resolved[index] {
		return Size{}, false
	}
	return c.sizes[index], true
}

func (c *Chapter) Size(ctx context.Context, index int) (Size, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.closed {
		return Size{}, ErrClosed
	}
	if index < 0 || index >= c.Count() {
		return Size{}, ErrPage
	}
	return c.sizes[index], ctx.Err()
}

func (c *Chapter) load(ctx context.Context, index int, p Priority) ([]byte, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if index < 0 || index >= c.Count() {
		return nil, ErrPage
	}
	c.mu.Lock()
	if c.closed {
		c.mu.Unlock()
		return nil, ErrClosed
	}
	if el := c.hot[index]; el != nil {
		c.recent.MoveToFront(el)
		data := el.Value.(*transfer).data
		c.mu.Unlock()
		return data, nil
	}
	t := c.pending[index]
	if t == nil {
		tc, cancel := context.WithCancel(context.Background())
		t = &transfer{index: index, done: make(chan struct{}), promoted: make(chan struct{}), ctx: tc, cancel: cancel, visible: p >= Visible}
		c.pending[index] = t
		c.transfers.Go(func() { c.download(t, p) })
	} else if p >= Visible && !t.visible {
		t.visible = true
		close(t.promoted)
	}
	t.consumers++
	c.mu.Unlock()

	select {
	case <-t.done:
		return t.data, t.err
	case <-ctx.Done():
		c.mu.Lock()
		t.consumers--
		if t.consumers == 0 && c.pending[index] == t {
			delete(c.pending, index)
			t.cancel()
		}
		c.mu.Unlock()
		return nil, ctx.Err()
	}
}

func (c *Chapter) fetchBytes(t *transfer, p Priority) (data []byte, err error) {
	defer func() {
		if v := recover(); v != nil {
			data = nil
			err = fmt.Errorf("fetch page %d: %v: %w", t.index, v, ErrInvalid)
		}
	}()
	if p < Visible {
		select {
		case <-t.ctx.Done():
			return nil, t.ctx.Err()
		case <-t.promoted:
			p = Visible
		case c.background <- struct{}{}:
			defer func() { <-c.background }()
		}
	}
	if p >= Visible {
		select {
		case <-t.ctx.Done():
			return nil, t.ctx.Err()
		case c.visible <- struct{}{}:
			defer func() { <-c.visible }()
		}
	}
	if err := t.ctx.Err(); err != nil {
		return nil, err
	}
	return c.fetch(t.ctx, t.index, p)
}

func (c *Chapter) download(t *transfer, p Priority) {
	defer t.cancel()
	data, err := c.fetchBytes(t, p)
	var size Size
	if err == nil {
		size, err = ImageSize(data)
	}
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.closed {
		err = ErrClosed
	}
	if c.pending[t.index] == t {
		delete(c.pending, t.index)
		if err == nil {
			c.sizes[t.index] = size
			c.resolved[t.index] = true
			if cap(data) <= c.budget {
				for c.used+cap(data) > c.budget {
					old := c.recent.Remove(c.recent.Back()).(*transfer)
					delete(c.hot, old.index)
					c.used -= cap(old.data)
				}
				c.used += cap(data)
				c.hot[t.index] = c.recent.PushFront(t)
			}
		}
	}
	t.data, t.err = data, err
	close(t.done)
}

func (c *Chapter) Render(ctx context.Context, r Request) (*image.RGBA, error) {
	if err := r.validate(); err != nil {
		return nil, err
	}
	data, err := c.load(ctx, r.Page, r.Priority)
	if err != nil {
		return nil, err
	}
	return c.decode(ctx, r, data)
}

func (c *Chapter) decode(ctx context.Context, r Request, data []byte) (*image.RGBA, error) {
	img, err := DecodeImage(ctx, data, r)
	// A valid header can still hide a truncated image. Allow a fresh retry,
	// but never invalidate a newer transfer or evict on navigation cancellation.
	if err != nil && ctx.Err() == nil {
		c.mu.Lock()
		if el := c.hot[r.Page]; el != nil && len(data) > 0 && &el.Value.(*transfer).data[0] == &data[0] {
			c.recent.Remove(el)
			c.used -= cap(data)
			delete(c.hot, r.Page)
			c.resolved[r.Page] = false
		}
		c.mu.Unlock()
		if c.invalidPage != nil && err != ErrInvalid && err != ErrTooLarge {
			c.invalidPage(r.Page, data)
		}
	}
	return img, err
}

func (c *Chapter) Close() error {
	c.mu.Lock()
	c.closed = true
	for _, t := range c.pending {
		t.cancel()
	}
	c.hot = nil
	c.recent.Init()
	c.used = 0
	c.mu.Unlock()
	c.transfers.Wait()
	return nil
}
