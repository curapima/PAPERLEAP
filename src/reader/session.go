package reader

import (
	"context"
	"math"
	"slices"
	"sync"
)

// Turn is an asynchronous navigation. The stream contains an optional fast
// preview followed by the final result, then closes. A newer turn supersedes
// this one; check Current again when dispatching to the UI thread.
type Turn struct {
	Updates <-chan Update
	ctx     context.Context
	cancel  context.CancelFunc
}
type Update struct {
	Frame   Frame
	Preview bool
	Err     error
}

type aheadKey struct {
	layout Layout
	anchor int
	decode bool
}

// Session coordinates a single viewport. The low-level Engine can also render
// thumbnails and zoom tiles independently of the current turn.
type Session struct {
	engine  *Engine
	mu      sync.Mutex
	current *Turn
	ahead   map[aheadKey]context.CancelFunc
	tasks   sync.WaitGroup
	closed  bool
}

func NewSession(doc Document, opts Options) (*Session, error) {
	e, err := New(doc, opts)
	if err != nil {
		return nil, err
	}
	return &Session{engine: e, ahead: make(map[aheadKey]context.CancelFunc)}, nil
}

func (s *Session) Engine() *Engine { return s.engine }

func (s *Session) Current(t *Turn) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	return t != nil && s.current == t && t.ctx.Err() == nil
}

// Navigate never blocks on decoding, file I/O, or network. Page numbers are
// clamped for saved positions from books whose length changed.
func (s *Session) Navigate(ctx context.Context, page int, l Layout, backward bool) (*Turn, error) {
	l, err := l.normalized()
	if err != nil {
		return nil, err
	}
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	spread := l.Order.Spread(page, s.engine.count)
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.closed {
		return nil, ErrClosed
	}
	if s.current != nil {
		s.current.cancel()
	}
	out := make(chan Update, 2)
	tc, cancel := context.WithCancel(ctx)
	t := &Turn{Updates: out, ctx: tc}
	// The window survives a normal page turn so overlapping work can be
	// reused, but cancellation by the host must release even metered transfers.
	stop := context.AfterFunc(ctx, func() {
		s.mu.Lock()
		defer s.mu.Unlock()
		if s.current == t {
			s.stopLocked()
		}
	})
	t.cancel = func() { stop(); cancel() }
	s.current = t
	window := s.window(spread, l, backward)
	for key, stop := range s.ahead {
		// Keep a promoted transfer alive while the visible consumer attaches.
		if key.layout == l && (key.anchor == spread.Anchor || slices.Contains(window, key) ||
			!key.decode && slices.Contains(window, aheadKey{l, key.anchor, true})) {
			continue
		}
		stop()
		delete(s.ahead, key)
	}
	s.tasks.Go(func() {
		defer close(out)
		frame, err := s.show(t, spread, l, window, out)
		if err == nil {
			err = t.ctx.Err()
		}
		if err != nil {
			frame = Frame{}
		}
		out <- Update{Frame: frame, Err: err}
	})
	return t, nil
}

func (s *Session) window(current Spread, l Layout, backward bool) []aheadKey {
	count := s.engine.count
	n := 3
	if chapter, ok := s.engine.doc.(*Chapter); ok {
		n = 6
		if chapter.metered {
			n = 2
		}
	}
	keys := make([]aheadKey, 0, n+1)
	anchor := current.Anchor
	for distance := 1; distance <= n; distance++ {
		next := l.Order.Step(anchor, count, backward)
		if next == anchor {
			break
		}
		keys = append(keys, aheadKey{l, next, distance <= 3})
		anchor = next
	}
	if prev := l.Order.Step(current.Anchor, count, !backward); prev != current.Anchor {
		keys = slices.Insert(keys, min(2, len(keys)), aheadKey{l, prev, true})
	}
	return keys
}

func (s *Session) startWindow(t *Turn, window []aheadKey) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.current != t || t.ctx.Err() != nil {
		return
	}
	for i, k := range window {
		if s.ahead[k] != nil {
			continue
		}
		ctx, cancel := context.WithCancel(s.engine.life)
		s.ahead[k] = cancel
		s.tasks.Go(func() {
			spread := k.layout.Order.Spread(k.anchor, s.engine.count)
			frame, err := s.prepare(ctx, spread, k.layout, Prefetch)
			if err != nil || !k.decode || ctx.Err() != nil {
				return
			}
			priority := Prefetch
			if _, online := s.engine.doc.(*Chapter); !online && i > 0 {
				priority = Background
			}
			// A failed speculative page never fails the visible turn. A subsequent
			// visible request can retry it without inheriting a failed cache entry.
			_ = s.renderSpread(ctx, &frame, k.layout, priority)
		})
	}
}

func (s *Session) show(t *Turn, spread Spread, l Layout, window []aheadKey, out chan<- Update) (Frame, error) {
	ctx := t.ctx
	_, online := s.engine.doc.(*Chapter)
	if online {
		s.startWindow(t, window)
	}
	frame, err := s.prepare(ctx, spread, l, Visible)
	if err != nil {
		return Frame{}, err
	}
	allCached := true
	for i, slot := range frame.Slots {
		if slot.Image != nil {
			frame.CacheHits++
			continue
		}
		img, ok := s.engine.Cached(slot.Request)
		if !ok {
			allCached = false
		} else {
			frame.CacheHits++
		}
		frame.Slots[i].Image = img
	}
	if !allCached {
		if l.Filters&(AIDenoise|ComicHD) != 0 {
			quick := frame
			quick.Slots = slices.Clone(frame.Slots)
			for i := range quick.Slots {
				slot := &quick.Slots[i]
				if slot.Image != nil {
					continue
				}
				slot.Request.Flags = Annotations
				if slot.Request.Width > 1024 {
					slot.Request.Width = 1024
					slot.Request.Height = 0
				}
			}
			if err := s.fill(ctx, quick, Immediate); err != nil {
				return Frame{}, err
			}
			if ctx.Err() == nil {
				out <- Update{Frame: quick.Frame, Preview: true}
			}
		}
		if err := s.renderSpread(ctx, &frame, l, Visible); err != nil {
			return Frame{}, err
		}
	}
	if !online {
		s.startWindow(t, window)
	}
	return frame.Frame, nil
}

// Hold each transfer through the decode even for an oversized page that
// bypasses the byte cache. Published Frames never retain these buffers.
type preparedFrame struct {
	Frame
	encoded [2][]byte
	sizes   [2]Size
}

// Resolve online geometry before consuming a render worker, so an unrelated
// stalled download cannot occupy the image decoder.
func (s *Session) prepare(ctx context.Context, spread Spread, l Layout, p Priority) (preparedFrame, error) {
	var result preparedFrame
	sizes := result.sizes[:len(spread.Pages)]
	chapter, online := s.engine.doc.(*Chapter)
	err := together(ctx, len(sizes), func(ctx context.Context, i int) error {
		index := spread.Pages[i]
		if online && !chapter.known(index) {
			b, err := chapter.load(ctx, index, p)
			if err != nil {
				return err
			}
			result.encoded[i] = b
		}
		size, err := s.engine.doc.Size(ctx, index)
		sizes[i] = size
		return err
	})
	if err != nil {
		return preparedFrame{}, err
	}
	result.Frame, err = l.Plan(spread, sizes)
	if err != nil || !online {
		return result, err
	}
	err = together(ctx, len(sizes), func(ctx context.Context, i int) error {
		if result.encoded[i] != nil {
			return nil
		}
		r := result.Slots[i].Request
		r.Priority = p
		if img, ok := s.engine.Cached(r); ok {
			result.Slots[i].Image = img
			return nil
		}
		b, err := chapter.load(ctx, r.Page, p)
		result.encoded[i] = b
		return err
	})
	return result, err
}

// Backends may replace provisional metadata during a decode. Correct both
// pages together at most once. Never turn a rounded preview into metadata.
func (s *Session) renderSpread(ctx context.Context, f *preparedFrame, l Layout, p Priority) error {
	if err := s.fill(ctx, *f, p); err != nil {
		return err
	}
	changed := false
	for i, slot := range f.Slots {
		actual, err := s.engine.doc.Size(ctx, slot.Request.Page)
		if err != nil {
			return err
		}
		if !actual.Valid() {
			return ErrInvalid
		}
		before := f.sizes[i]
		changed = changed || math.Abs(actual.Width/actual.Height-before.Width/before.Height) > 0.005 ||
			l.Fit == ActualSize && before.Height != actual.Height
		f.sizes[i] = actual
	}
	if !changed {
		return nil
	}
	spread := l.Order.Spread(f.Anchor, s.engine.count)
	corrected, err := l.Plan(spread, f.sizes[:len(f.Slots)])
	if err != nil {
		return err
	}
	f.Frame = corrected
	return s.fill(ctx, *f, p)
}

func (s *Session) fill(ctx context.Context, f preparedFrame, p Priority) error {
	return together(ctx, len(f.Slots), func(ctx context.Context, i int) error {
		slot := &f.Slots[i]
		if slot.Image != nil {
			return nil
		}
		slot.Request.Priority = p
		img, err := s.engine.render(ctx, slot.Request, f.encoded[i])
		slot.Image = img
		return err
	})
}

// A spread has at most two pages. Stop the sibling on the first error.
func together(ctx context.Context, n int, fn func(context.Context, int) error) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	if n == 1 {
		return fn(ctx, 0)
	}
	ctx, cancel := context.WithCancelCause(ctx)
	defer cancel(nil)
	var wg sync.WaitGroup
	for i := range n {
		wg.Go(func() {
			if err := fn(ctx, i); err != nil {
				cancel(err)
			}
		})
	}
	wg.Wait()
	return context.Cause(ctx)
}

// Suspend stops in-flight navigation and speculative downloads without
// discarding previously decoded pages. Navigate can be used to resume.
func (s *Session) Suspend() {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.stopLocked()
}
func (s *Session) stopLocked() {
	if s.current != nil {
		s.current.cancel()
		s.current = nil
	}
	for _, stop := range s.ahead {
		stop()
	}
	clear(s.ahead)
}

func (s *Session) Close() error {
	s.mu.Lock()
	s.closed = true
	s.stopLocked()
	s.mu.Unlock()
	s.tasks.Wait()
	return s.engine.Close()
}
