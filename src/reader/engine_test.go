package reader

import (
	"context"
	"errors"
	"image"
	"math"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"
)

// Tiny pages make cache accounting exact, including when a request only
// changes priority or falls into the same width bucket as a previous one.
type engineTestDoc struct {
	cancelable    bool
	render        func(context.Context, Request) (*image.RGBA, error)
	calls, closes atomic.Int32
}

func (*engineTestDoc) Count() int                              { return 64 }
func (*engineTestDoc) Size(context.Context, int) (Size, error) { return Size{1, 1}, nil }
func (d *engineTestDoc) Cancelable() bool                      { return d.cancelable }
func (d *engineTestDoc) Close() error                          { d.closes.Add(1); return nil }
func (d *engineTestDoc) Render(ctx context.Context, r Request) (*image.RGBA, error) {
	d.calls.Add(1)
	if d.render != nil {
		return d.render(ctx, r)
	}
	return image.NewRGBA(image.Rect(0, 0, 1, 1)), nil
}

func engineForTest(t *testing.T, d *engineTestDoc, budget int64) *Engine {
	t.Helper()
	e, err := New(d, Options{Workers: 1, CacheBytes: budget})
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		if err := e.Close(); err != nil {
			t.Error(err)
		}
	})
	return e
}

type engineCall struct {
	Request
	ctx     context.Context
	release chan struct{}
}

// Behind a single worker, each test controls exactly when the next request
// may start. A late backend can also simulate a native call finishing after
// its consumer has moved on.
func stalledEngine(t *testing.T, cancelable, late bool) (*Engine, <-chan engineCall) {
	t.Helper()
	start := make(chan engineCall, 16)
	d := &engineTestDoc{cancelable: cancelable}
	d.render = func(ctx context.Context, r Request) (*image.RGBA, error) {
		gate := make(chan struct{})
		start <- engineCall{r, ctx, gate}
		done := ctx.Done()
		if late {
			done = nil
		}
		select {
		case <-gate:
			return image.NewRGBA(image.Rect(0, 0, 1, 1)), nil
		case <-done:
			return nil, ctx.Err()
		case <-t.Context().Done():
			return nil, context.Canceled
		}
	}
	return engineForTest(t, d, 64), start
}

func engineWait[T any](t *testing.T, c <-chan T) T {
	t.Helper()
	select {
	case v := <-c:
		return v
	case <-time.After(3 * time.Second):
		t.Fatal("scheduler did not make progress")
		var zero T
		return zero
	}
}

type engineAnswer struct {
	img *image.RGBA
	err error
}

func submitEngine(ctx context.Context, e *Engine, r Request) <-chan engineAnswer {
	done := make(chan engineAnswer, 1)
	go func() { img, err := e.Render(ctx, r); done <- engineAnswer{img, err} }()
	// The worker and any coalesced callers must reach their channel waits
	// before the test changes priority, cancels, or releases the worker.
	synctest.Wait()
	return done
}

func expectEngine(t *testing.T, c <-chan engineAnswer, want error) *image.RGBA {
	t.Helper()
	got := engineWait(t, c)
	if !errors.Is(got.err, want) || (got.err == nil) != (got.img != nil) {
		t.Fatalf("render returned image=%t, err=%v, want %v", got.img != nil, got.err, want)
	}
	return got.img
}

func enginePage(index int, p Priority) Request {
	r := FullPage(index, 200)
	r.Priority = p
	return r
}

func TestEngineCoalescesAndPromotesQueuedJobAheadOfVisibleFIFO(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		e, start := stalledEngine(t, false, false)
		ctx := t.Context()
		first := submitEngine(ctx, e, FullPage(0, 200))
		busy := engineWait(t, start)
		var results []<-chan engineAnswer
		for i, p := range []Priority{Background, Background, Visible, Prefetch, Visible} {
			results = append(results, submitEngine(ctx, e, enginePage(i+1, p)))
		}
		urgent := enginePage(2, Immediate)
		urgent.Width = 251
		promoted := submitEngine(ctx, e, urgent)
		if s := e.Stats(); s.Pending != 6 {
			t.Fatal(s)
		}
		close(busy.release)
		expectEngine(t, first, nil)
		for _, page := range []int{2, 3, 5, 4, 1} {
			call := engineWait(t, start)
			if call.Page != page || call.Width != 256 || (page == 2 && call.Priority != Immediate) {
				t.Fatalf("expected page %d, got %+v", page, call.Request)
			}
			close(call.release)
			img := expectEngine(t, results[page-1], nil)
			if page == 2 {
				if img != expectEngine(t, promoted, nil) {
					t.Fatal("coalesced requests returned different images")
				}
				if cached, ok := e.Cached(FullPage(2, 129)); !ok || cached != img {
					t.Fatal("missing cached result")
				}
			}
		}
		if s := e.Stats(); s.Pending != 0 || s.Pages != 6 || s.Bytes != 24 || s.Hits != 1 {
			t.Fatal(s)
		}
	})
}

func TestEngineQueuedCancellationAndRetry(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		e, start := stalledEngine(t, false, false)
		first := submitEngine(t.Context(), e, FullPage(0, 200))
		busy := engineWait(t, start)
		ctx, cancel := context.WithCancel(t.Context())
		old := submitEngine(ctx, e, enginePage(1, Immediate))
		cancel()
		expectEngine(t, old, context.Canceled)
		if s := e.Stats(); s.Pending != 1 {
			t.Fatal(s)
		}
		marker := submitEngine(t.Context(), e, enginePage(2, Visible))
		retry := submitEngine(t.Context(), e, enginePage(1, Background))
		close(busy.release)
		expectEngine(t, first, nil)
		for i, result := range []<-chan engineAnswer{marker, retry} {
			call := engineWait(t, start)
			if call.Page != 2-i {
				t.Fatalf("cancelled queue entry survived: %+v", call.Request)
			}
			close(call.release)
			expectEngine(t, result, nil)
		}
	})
}

func TestEngineRunningLocalDecodeSurvivesNavigation(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		e, start := stalledEngine(t, false, false)
		ctx, cancel := context.WithCancel(t.Context())
		old := submitEngine(ctx, e, enginePage(0, Background))
		call := engineWait(t, start)
		cancel()
		expectEngine(t, old, context.Canceled)
		if call.ctx.Err() != nil || e.Stats().Pending != 1 {
			t.Fatal("discarded native work in progress")
		}
		again := submitEngine(t.Context(), e, enginePage(0, Immediate))
		close(call.release)
		img := expectEngine(t, again, nil)
		if hit, ok := e.Cached(FullPage(0, 200)); !ok || hit != img {
			t.Fatal("missing shared page")
		}
	})
}

func TestEngineLastConsumerReleasesNetworkAndAIWorker(t *testing.T) {
	for _, network := range []bool{true, false} {
		synctest.Test(t, func(t *testing.T) {
			e, start := stalledEngine(t, network, false)
			r := FullPage(0, 200)
			if !network {
				r.Flags |= ComicHD
			}
			ctxA, cancelA := context.WithCancel(t.Context())
			ctxB, cancelB := context.WithCancel(t.Context())
			a := submitEngine(ctxA, e, r)
			call := engineWait(t, start)
			b := submitEngine(ctxB, e, r)
			cancelA()
			expectEngine(t, a, context.Canceled)
			if call.ctx.Err() != nil {
				t.Fatal("second consumer lost shared render")
			}
			cancelB()
			expectEngine(t, b, context.Canceled)
			engineWait(t, call.ctx.Done())
			// No release for the abandoned request. The sole worker must
			// still be available to handle a retry for the same key.
			retry := submitEngine(t.Context(), e, r)
			next := engineWait(t, start)
			close(next.release)
			expectEngine(t, retry, nil)
			if s := e.Stats(); s.Pending != 0 || s.Pages != 1 {
				t.Fatal(s)
			}
		})
	}
}

func TestEngineAbandonedLateResultDoesNotOverwriteReplacement(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		e, start := stalledEngine(t, true, true)
		ctx, cancel := context.WithCancel(t.Context())
		r := FullPage(0, 200)
		old := submitEngine(ctx, e, r)
		stale := engineWait(t, start)
		cancel()
		expectEngine(t, old, context.Canceled)
		next := submitEngine(t.Context(), e, r)
		close(stale.release)
		active := engineWait(t, start)
		if _, ok := e.Cached(r); ok || e.Stats().Pending != 1 {
			t.Fatal("stale completion replaced retry")
		}
		close(active.release)
		img := expectEngine(t, next, nil)
		if cached, ok := e.Cached(r); !ok || cached != img {
			t.Fatal("retry did not populate cache")
		}
	})
}

func TestEngineCloseDrainsWorkersBeforeDocument(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		e, start := stalledEngine(t, false, true)
		d := e.doc.(*engineTestDoc)
		r := FullPage(0, 200)
		running := submitEngine(t.Context(), e, r)
		active := engineWait(t, start)
		queued := submitEngine(t.Context(), e, FullPage(1, 200))
		done := make(chan error, 8)
		for range cap(done) {
			go func() { done <- e.Close() }()
		}
		engineWait(t, active.ctx.Done())
		expectEngine(t, queued, ErrClosed)
		if d.closes.Load() != 0 {
			t.Fatal("document closed during native render")
		}
		close(active.release)
		expectEngine(t, running, ErrClosed)
		for range cap(done) {
			if err := engineWait(t, done); err != nil {
				t.Fatal(err)
			}
		}
		if d.closes.Load() != 1 || d.calls.Load() != 1 {
			t.Fatal("extra close or queued work started")
		}
		if _, err := e.Render(t.Context(), r); !errors.Is(err, ErrClosed) {
			t.Fatal(err)
		}
		if _, hit := e.Cached(r); hit || e.Stats().Pending != 0 {
			t.Fatal("work survived shutdown")
		}
	})
}

func TestEngineFailureDoesNotPoisonCacheOrWorker(t *testing.T) {
	d := new(engineTestDoc)
	failure := errors.New("backend error")
	d.render = func(context.Context, Request) (*image.RGBA, error) {
		switch d.calls.Load() {
		case 1:
			panic("bad decoder")
		case 2:
			return nil, failure
		case 3:
			return nil, nil
		case 4:
			return &image.RGBA{Rect: image.Rect(0, 0, 4, 2), Stride: 16, Pix: make([]byte, 31)}, nil
		case 5:
			return &image.RGBA{Rect: image.Rect(0, 0, 4, 2), Stride: 15, Pix: make([]byte, 32)}, nil
		case 6:
			return &image.RGBA{Rect: image.Rect(0, 0, 4, 4), Stride: math.MaxInt, Pix: make([]byte, 64)}, nil
		default:
			return image.NewRGBA(image.Rect(0, 0, 1, 1)), nil
		}
	}
	e := engineForTest(t, d, 64)
	r := FullPage(0, 200)
	for _, want := range []error{ErrInvalid, failure, ErrInvalid, ErrInvalid, ErrInvalid, ErrInvalid, nil} {
		if _, err := e.Render(t.Context(), r); !errors.Is(err, want) {
			t.Fatalf("attempt %d: %v, want %v", d.calls.Load(), err, want)
		}
	}
	if s := e.Stats(); s.Pages != 1 || s.Pending != 0 || s.Bytes != 4 {
		t.Fatal(s)
	}
}

func TestEngineRejectsInvalidRequestsBeforeScheduling(t *testing.T) {
	d := new(engineTestDoc)
	for _, invalid := range []Options{{Workers: -1}, {Workers: 33}, {CacheBytes: -1}} {
		if e, err := New(d, invalid); !errors.Is(err, ErrInvalid) || e != nil {
			t.Fatalf("accepted options %+v", invalid)
		}
	}
	e := engineForTest(t, d, 64)
	for _, index := range []int{-1, d.Count()} {
		if _, err := e.Render(t.Context(), FullPage(index, 128)); !errors.Is(err, ErrPage) {
			t.Fatalf("invalid page %d: %v", index, err)
		}
	}
	badRegion := FullPage(0, 128)
	badRegion.Region.Width = math.NaN()
	for _, r := range []Request{badRegion, FullPage(0, 0), enginePage(0, Priority(4))} {
		if _, err := e.Render(t.Context(), r); !errors.Is(err, ErrInvalid) {
			t.Fatalf("invalid request %+v: %v", r, err)
		}
	}
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	if _, err := e.Render(ctx, FullPage(0, 128)); !errors.Is(err, context.Canceled) {
		t.Fatal(err)
	}
	if d.calls.Load() != 0 || e.Stats().Misses != 0 {
		t.Fatal("invalid request reached queue")
	}
}

func TestEngineCacheSeparatesGeometryAndPresentation(t *testing.T) {
	d := new(engineTestDoc)
	e := engineForTest(t, d, 64)
	plain := FullPage(0, 200)
	height, background, flags, tile, thumb := plain, plain, plain, plain, plain
	height.Height = 200
	background.Background = 0xff000000
	flags.Flags &^= Annotations
	tile.Purpose = Tile
	tile.Region.Width = .5
	thumb.Purpose = Thumbnail
	requests := []Request{plain, height, background, flags, tile, thumb}
	var images []*image.RGBA
	for _, r := range requests {
		if _, hit := e.Cached(r); hit {
			t.Fatalf("cache collision on %+v", r)
		}
		img, err := e.Render(t.Context(), r)
		if err != nil {
			t.Fatal(err)
		}
		images = append(images, img)
	}
	for i, r := range requests {
		r.Priority = Immediate
		if r.Purpose != Page {
			r.Flags |= Monochrome | AIDenoise | ComicHD
		}
		if cached, ok := e.Cached(r); !ok || cached != images[i] {
			t.Fatalf("miss for compatible presentation %+v", r)
		}
	}
}

func TestEngineCacheEviction(t *testing.T) {
	for _, tc := range []struct {
		name    string
		order   []Request
		missing int
	}{
		{"LRU", []Request{enginePage(0, Prefetch), enginePage(1, Prefetch), enginePage(0, Prefetch), enginePage(2, Prefetch)}, 1},
		{"lowest tier first", []Request{enginePage(0, Visible), enginePage(1, Background), enginePage(2, Prefetch)}, 1},
		{"promotion", []Request{enginePage(0, Background), enginePage(0, Immediate), enginePage(1, Prefetch), enginePage(2, Prefetch)}, 1},
		{"speculative cannot evict foreground", []Request{enginePage(0, Visible), enginePage(1, Prefetch), enginePage(2, Background)}, 2},
	} {
		t.Run(tc.name, func(t *testing.T) {
			e := engineForTest(t, new(engineTestDoc), 10)
			for _, r := range tc.order {
				if _, err := e.Render(t.Context(), r); err != nil {
					t.Fatal(err)
				}
			}
			for i := range 3 {
				if _, ok := e.Cached(enginePage(i, Background)); ok == (i == tc.missing) {
					t.Fatalf("page %d retained: %t", i, ok)
				}
			}
			if s := e.Stats(); s.Bytes != 8 || s.Budget != 10 || s.Pages != 2 || s.Evictions != 1 {
				t.Fatal(s)
			}
		})
	}
}

func TestEngineCacheAgesReadPagesAndSkipsOversizeAllocations(t *testing.T) {
	d := new(engineTestDoc)
	d.render = func(_ context.Context, r Request) (*image.RGBA, error) {
		img := image.NewRGBA(image.Rect(0, 0, 1, 1))
		if r.Page == 31 {
			img.Pix = make([]byte, 4, 17)
		}
		return img, nil
	}
	e := engineForTest(t, d, 16)
	for page := range 32 {
		r := enginePage(page, Prefetch)
		if _, err := e.Render(t.Context(), r); err != nil {
			t.Fatal(err)
		}
		if page < 30 {
			if _, ok := e.Cached(FullPage(page, 200)); !ok {
				t.Fatalf("lost page %d before reading", page)
			}
		}
	}
	for page := range 32 {
		if _, ok := e.Cached(enginePage(page, Background)); ok != (page >= 27 && page <= 30) {
			t.Fatalf("page %d retained: %t", page, ok)
		}
	}
	if s := e.Stats(); s.Bytes != 16 || s.Pages != 4 || s.Evictions != 27 {
		t.Fatal(s)
	}
}
