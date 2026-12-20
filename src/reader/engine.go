package reader

import (
	"container/list"
	"context"
	"fmt"
	"image"
	"runtime"
	"sync"
)

type Options struct {
	Workers    int   // zero selects 1..3 workers
	CacheBytes int64 // zero selects 256 MiB
	AI         *AI   // optional, owned by the caller; close after the last engine
}

type job struct {
	key       Request
	encoded   []byte
	priority  Priority
	ctx       context.Context
	cancel    context.CancelFunc
	done      chan struct{}
	queued    *list.Element
	consumers int
	img       *image.RGBA
	err       error
}

// Engine owns one Document. Its cache, lookups and priority changes share
// a short lock; no backend or pixel processing runs under that lock.
type Engine struct {
	doc                           Document
	count                         int
	ai                            *AI
	life                          context.Context
	cancel                        context.CancelFunc
	mu                            sync.Mutex
	work                          *sync.Cond
	workers                       sync.WaitGroup
	speculative, speculativeLimit int
	closed                        bool
	closeOnce                     sync.Once
	closeErr                      error
	queues                        [4]list.List
	jobs                          map[Request]*job
	cache                         pageCache
}

func New(doc Document, opts Options) (*Engine, error) {
	if doc == nil || doc.Count() < 1 || opts.CacheBytes < 0 || opts.Workers < 0 || opts.Workers > 32 {
		return nil, ErrInvalid
	}
	if opts.Workers == 0 {
		opts.Workers = min(3, runtime.GOMAXPROCS(0))
	}
	if opts.CacheBytes == 0 {
		opts.CacheBytes = 256 << 20
	}
	e := &Engine{doc: doc, count: doc.Count(), ai: opts.AI, jobs: make(map[Request]*job)}
	// Leave a lane free for a visible page even when several neighbors
	// are waiting for serialized native rendering or inference.
	e.speculativeLimit = max(1, opts.Workers-1)
	e.life, e.cancel = context.WithCancel(context.Background())
	e.work = sync.NewCond(&e.mu)
	e.cache.entries = make(map[Request]*list.Element)
	e.cache.stats.Budget = opts.CacheBytes
	for range opts.Workers {
		e.workers.Go(e.worker)
	}
	return e, nil
}

func (e *Engine) Count() int { return e.count }
func (e *Engine) Stats() Statistics {
	e.mu.Lock()
	defer e.mu.Unlock()
	s := e.cache.stats
	s.Pages = len(e.cache.entries)
	s.Pending = len(e.jobs)
	return s
}

func cacheKey(r Request) Request {
	r.Priority = Background
	return r
}

// Resolve both sides under the same lock so eviction cannot split a hit.
func (e *Engine) cachedFrame(f *Frame, priority Priority) bool {
	e.mu.Lock()
	defer e.mu.Unlock()
	if e.closed {
		return false
	}
	var keys [2]Request
	for i, slot := range f.Slots {
		keys[i] = cacheKey(slot.Request.normalized())
		if e.cache.entries[keys[i]] == nil {
			return false
		}
	}
	for i := range f.Slots {
		f.Slots[i].Image = e.cache.lookup(keys[i], priority)
	}
	f.CacheHits = len(f.Slots)
	return true
}

// Cached is safe on the UI thread. The returned image is shared and read-only.
func (e *Engine) Cached(r Request) (*image.RGBA, bool) {
	if r.validate() != nil || r.Page >= e.count {
		return nil, false
	}
	e.mu.Lock()
	defer e.mu.Unlock()
	if e.closed {
		return nil, false
	}
	img := e.cache.lookup(cacheKey(r.normalized()), r.Priority)
	return img, img != nil
}

// Render coalesces requests at the same resolution regardless of priority.
// The image remains valid after eviction and must be treated as read-only.
func (e *Engine) Render(ctx context.Context, r Request) (*image.RGBA, error) {
	return e.render(ctx, r, nil)
}

func (e *Engine) render(ctx context.Context, r Request, encoded []byte) (*image.RGBA, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if err := r.validate(); err != nil {
		return nil, err
	}
	if r.Page >= e.count {
		return nil, ErrPage
	}
	r = r.normalized()
	key := cacheKey(r)
	e.mu.Lock()
	if e.closed {
		e.mu.Unlock()
		return nil, ErrClosed
	}
	if img := e.cache.lookup(key, r.Priority); img != nil {
		e.mu.Unlock()
		return img, nil
	}
	e.cache.stats.Misses++
	j := e.jobs[key]
	if j == nil {
		jc, cancel := context.WithCancel(e.life)
		j = &job{key: key, priority: r.Priority, ctx: jc, cancel: cancel, done: make(chan struct{}), encoded: encoded}
		j.queued = e.queues[r.Priority].PushBack(j)
		e.jobs[key] = j
		e.work.Signal()
	} else if r.Priority > j.priority {
		if j.queued != nil {
			e.queues[j.priority].Remove(j.queued)
			j.queued = e.queues[r.Priority].PushBack(j)
			e.work.Signal()
		}
		j.priority = r.Priority
	}
	j.consumers++
	e.mu.Unlock()

	select {
	case <-j.done:
		if err := ctx.Err(); err != nil {
			return nil, err
		}
		return j.img, j.err
	case <-ctx.Done():
		e.abandon(j)
		return nil, ctx.Err()
	}
}

// Preserve an already running local decode on rapid back/forward navigation.
// Drop queued requests immediately, and release network and AI slots as soon
// as the last interested caller leaves.
func (e *Engine) abandon(j *job) {
	e.mu.Lock()
	defer e.mu.Unlock()
	if e.jobs[j.key] != j {
		return
	}
	j.consumers--
	if j.consumers > 0 {
		return
	}
	if j.queued == nil && !j.key.UsesAI() {
		if d, ok := e.doc.(interface{ Cancelable() bool }); !ok || !d.Cancelable() {
			return
		}
	}
	delete(e.jobs, j.key)
	if j.queued != nil {
		e.queues[j.priority].Remove(j.queued)
	}
	j.cancel()
}

func (e *Engine) next() (*job, Request) {
	e.mu.Lock()
	defer e.mu.Unlock()
	for !e.closed {
		for i := len(e.queues) - 1; i >= 0; i-- {
			if Priority(i) < Visible && e.speculative >= e.speculativeLimit {
				break
			}
			q := &e.queues[i]
			if head := q.Front(); head != nil {
				j := q.Remove(head).(*job)
				j.queued = nil
				r := j.key
				r.Priority = j.priority
				if r.Priority < Visible {
					e.speculative++
				}
				r.nativeInput = r.UsesAI() && e.ai != nil
				return j, r
			}
		}
		e.work.Wait()
	}
	return nil, Request{}
}
func (e *Engine) worker() {
	for {
		j, r := e.next()
		if j == nil {
			return
		}
		img, err := e.decode(j.ctx, r, j.encoded)
		e.mu.Lock()
		if r.Priority < Visible {
			e.speculative--
			e.work.Signal()
		}
		if e.closed {
			img, err = nil, ErrClosed
		}
		if e.jobs[j.key] == j {
			delete(e.jobs, j.key)
			if err == nil {
				e.cache.put(j.key, j.priority, img)
			}
		}
		j.img, j.err = img, err
		close(j.done)
		e.mu.Unlock()
		j.cancel()
	}
}

// Implemented only by the built-in backends. This must never perform I/O.
type knownSizer interface {
	knownSize(index int) (Size, bool)
}

// A full-resolution preview can also be the model input. Never substitute a
// resized preview when the decoder would supply the original source pixels.
func (e *Engine) cachedAIInput(r Request) *image.RGBA {
	doc, ok := e.doc.(knownSizer)
	if !ok || !r.nativeInput || r.Height == 0 {
		return nil
	}
	size, ok := doc.knownSize(r.Page)
	if !ok {
		return nil
	}
	w, h, _, err := r.Dimensions(size)
	if err != nil {
		return nil
	}
	sw, sh := int(size.Width), int(size.Height)
	if (sw != w || sh != h) && r.UseNative(sw, sh, w, h) {
		return nil
	}
	r.nativeInput = false
	r.Flags &= Annotations
	img, _ := e.Cached(r)
	return img
}

func (e *Engine) decode(ctx context.Context, r Request, encoded []byte) (img *image.RGBA, err error) {
	// A malformed page or a failing plugin must not strand the rest of the queue.
	defer func() {
		if v := recover(); v != nil {
			img = nil
			err = fmt.Errorf("render page %d: %v: %w", r.Page, v, ErrInvalid)
		}
	}()
	if r.nativeInput {
		img = e.cachedAIInput(r)
	}
	if img == nil {
		if chapter, ok := e.doc.(*Chapter); ok && encoded != nil {
			img, err = chapter.decode(ctx, r, encoded)
		} else {
			img, err = e.doc.Render(ctx, r)
		}
	}
	if err != nil {
		return nil, err
	}
	if err = ctx.Err(); err != nil {
		return nil, err
	}
	if img == nil || img.Rect.Empty() {
		return nil, ErrInvalid
	}
	w, h := img.Rect.Dx(), img.Rect.Dy()
	if w <= 0 || h <= 0 || w > MaxRenderPixels/h || !validBuffer(img.Pix, img.Stride, w*4, h) {
		return nil, ErrInvalid
	}
	if r.UsesAI() && e.ai != nil {
		img, err = e.ai.Process(ctx, img, r)
	} else if r.Flags&Monochrome != 0 {
		err = EnhanceMonochrome(ctx, img)
	}
	if err != nil {
		return nil, err
	}
	if err = ctx.Err(); err != nil {
		return nil, err
	}
	return img, nil
}

// Close cancels queued work and waits until no worker can use a native handle.
func (e *Engine) Close() error {
	e.closeOnce.Do(func() {
		e.mu.Lock()
		e.closed = true
		e.cancel()
		for key, j := range e.jobs {
			if j.queued != nil {
				j.err = ErrClosed
				close(j.done)
				delete(e.jobs, key)
			}
		}
		for i := range e.queues {
			e.queues[i].Init()
		}
		e.cache = pageCache{}
		e.work.Broadcast()
		e.mu.Unlock()
		e.workers.Wait()
		e.closeErr = e.doc.Close()
	})
	return e.closeErr
}
