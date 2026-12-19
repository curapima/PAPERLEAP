package reader

import (
	"context"
	"errors"
	"image"
	"sync"
	"sync/atomic"
	"testing"
	"testing/synctest"
)

func testNavigate(t *testing.T, s *Session, page int, l Layout, backward bool) *Turn {
	t.Helper()
	turn, err := s.Navigate(t.Context(), page, l, backward)
	if err != nil {
		t.Fatal(err)
	}
	return turn
}
func completed(t *testing.T, turn *Turn) Frame {
	t.Helper()
	update := engineWait(t, turn.Updates)
	if update.Err != nil || update.Preview || len(update.Frame.Slots) == 0 {
		t.Fatalf("unexpected frame: %+v", update)
	}
	return update.Frame
}

func TestAIPreviewThenExactImageAndSynchronousCacheHit(t *testing.T) {
	data := imageFixture(t, 90, 100, "png")
	c, err := NewChapter([]Size{{}}, func(context.Context, int, Priority) ([]byte, error) { return data, nil }, ChapterOptions{})
	if err != nil {
		t.Fatal(err)
	}
	ai, _ := NewAI("", nil, nil)
	defer ai.Close()
	s, err := NewSession(c, Options{AI: ai})
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	l := Layout{Width: 1600, Height: 1400, Filters: ComicHD}
	turn := testNavigate(t, s, 0, l, false)
	preview := engineWait(t, turn.Updates)
	if !preview.Preview || preview.Err != nil || preview.Frame.Slots[0].Image.Rect.Dx() != 1024 {
		t.Fatal(preview)
	}
	final := completed(t, turn).Slots[0]
	if !final.Request.HD() || final.Image.Rect.Dx() != 1260 || final.Image.Rect.Dy() != 1400 {
		t.Fatal(final)
	}
	next := testNavigate(t, s, 0, l, false)
	hit := completed(t, next).Slots[0]
	if hit.Image != final.Image || s.Current(turn) || !s.Current(next) {
		t.Fatal("missed final frame cache or accepted stale turn")
	}
}

func TestSessionPrefetchUsesBothNaturalSizesAndReusesTransfers(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		left, right := imageFixture(t, 80, 100, "png"), imageFixture(t, 50, 100, "png")
		var calls [17]atomic.Int32
		c, err := NewChapter(make([]Size, len(calls)), func(_ context.Context, i int, p Priority) ([]byte, error) {
			calls[i].Add(1)
			if i%2 == 0 {
				return left, nil
			}
			return right, nil
		}, ChapterOptions{})
		if err != nil {
			t.Fatal(err)
		}
		if size, _ := c.Size(t.Context(), 0); size != (Size{1000, 1400}) || calls[0].Load() != 0 {
			t.Fatal(size)
		}
		s, err := NewSession(c, Options{Workers: 2})
		if err != nil {
			t.Fatal(err)
		}
		defer s.Close()
		l := Layout{Width: 674, Height: 600, Order: ReadingOrder{Double: true, RTL: true, CoverSingle: true}, DPI: 1.25}
		cover := completed(t, testNavigate(t, s, 0, l, false))
		if cover.Slots[0].Image.Rect.Dx() != 600 {
			t.Fatal(cover)
		}
		synctest.Wait()
		for i := range calls {
			want := int32(1)
			if i > 12 {
				want = 0
			}
			if got := calls[i].Load(); got != want {
				t.Fatal(i, got, want)
			}
		}
		f, _ := l.Plan(l.Order.Spread(1, c.Count()), []Size{{80, 100}, {50, 100}})
		cached, ok := s.Engine().Cached(f.Slots[0].Request)
		if !ok || cached.Rect.Dx() != 500 {
			t.Fatal("prefetch used wrong width")
		}
		pair := completed(t, testNavigate(t, s, 1, l, false))
		if pair.Slots[0].Image != cached || pair.Slots[1].Image.Rect.Dx() != 312 {
			t.Fatal(pair)
		}
		synctest.Wait()
		for i := range calls {
			if calls[i].Load() > 1 {
				t.Fatalf("duplicate page %d", i)
			}
		}
	})
}

func TestSessionNewTurnAndSuspendCancelObsoleteFetches(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		var started, aborted [21]atomic.Bool
		data := imageFixture(t, 40, 70, "png")
		c, _ := NewChapter(make([]Size, len(started)), func(ctx context.Context, i int, p Priority) ([]byte, error) {
			started[i].Store(true)
			if i == 16 {
				return data, nil
			}
			<-ctx.Done()
			aborted[i].Store(true)
			return nil, ctx.Err()
		}, ChapterOptions{Metered: true})
		s, _ := NewSession(c, Options{Workers: 1})
		defer s.Close()
		l := Layout{Width: 240, Height: 400}
		old := testNavigate(t, s, 0, l, false)
		synctest.Wait()
		latest := testNavigate(t, s, 16, l, true)
		if got := completed(t, latest); got.Anchor != 16 || !s.Current(latest) || s.Current(old) {
			t.Fatal(got)
		}
		if err := engineWait(t, old.Updates).Err; !errors.Is(err, context.Canceled) {
			t.Fatal(err)
		}
		synctest.Wait()
		for _, i := range []int{0, 1, 2} {
			if !aborted[i].Load() {
				t.Fatal("obsolete transfer still active", i)
			}
		}
		if started[3].Load() || started[13].Load() || started[18].Load() {
			t.Fatal("metered window exceeded")
		}
		s.Suspend()
		synctest.Wait()
		for _, i := range []int{14, 15, 17} {
			if !aborted[i].Load() {
				t.Fatal("not suspended", i)
			}
		}
		if s.Current(latest) {
			t.Fatal("suspended turn remains current")
		}
	})
}

func TestSessionNavigationPromotesQueuedFetchAndPreservesRunningFetch(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		data := imageFixture(t, 80, 120, "png")
		var requests [8]atomic.Int32
		blocked := make(chan int, 8)
		release := make(chan struct{})
		chapter, _ := NewChapter(make([]Size, 8), func(ctx context.Context, i int, p Priority) ([]byte, error) {
			requests[i].Add(1)
			if p < Visible {
				blocked <- i
				select {
				case <-ctx.Done():
					return nil, ctx.Err()
				case <-release:
				}
			}
			return data, nil
		}, ChapterOptions{Parallel: 1})
		s, _ := NewSession(chapter, Options{Workers: 1})
		defer s.Close()
		l := Layout{Width: 160, Height: 220}
		completed(t, testNavigate(t, s, 0, l, false))
		synctest.Wait()
		first := engineWait(t, blocked)
		queued := 1
		if first == 1 {
			queued = 2
		}
		completed(t, testNavigate(t, s, queued, l, false))
		synctest.Wait()
		promoted := testNavigate(t, s, first, l, false)
		synctest.Wait()
		if requests[first].Load() != 1 || requests[queued].Load() != 1 {
			t.Fatal("duplicate transfer")
		}
		close(release)
		if completed(t, promoted).Anchor != first || requests[first].Load() != 1 {
			t.Fatal("failed to promote transfer")
		}
	})
}

func TestChapterBadPageRetryAndOverBudgetHandoff(t *testing.T) {
	data := imageFixture(t, 80, 90, "png")
	for _, budget := range []int{1, 1 << 20} {
		var calls atomic.Int32
		c, _ := NewChapter([]Size{{}}, func(_ context.Context, _ int, _ Priority) ([]byte, error) {
			switch calls.Add(1) {
			case 1:
				return []byte("<html>"), nil
			case 2:
				return data[:len(data)/2], nil
			case 3:
				return data, nil
			default:
				return nil, errors.New("unnecessary transfer")
			}
		}, ChapterOptions{ByteBudget: budget})
		s, _ := NewSession(c, Options{})
		l := Layout{Width: 220, Height: 360}
		for range 2 {
			if u := engineWait(t, testNavigate(t, s, 0, l, false).Updates); u.Err == nil {
				t.Fatal("bad page accepted")
			}
		}
		completed(t, testNavigate(t, s, 0, l, false))
		completed(t, testNavigate(t, s, 0, l, false))
		if calls.Load() != 3 {
			t.Fatal(calls.Load())
		}
		if err := s.Close(); err != nil {
			t.Fatal(err)
		}
	}
}

func TestSessionRapidNavigationRacingClose(t *testing.T) {
	for range 5 {
		d := &engineTestDoc{}
		s, _ := NewSession(d, Options{Workers: 3, CacheBytes: 64})
		l := Layout{Width: 321, Height: 450}
		var wg sync.WaitGroup
		for i := range 120 {
			wg.Go(func() {
				if i%12 == 0 {
					s.Suspend()
				}
				turn, err := s.Navigate(t.Context(), i%64, l, i%2 == 1)
				if errors.Is(err, ErrClosed) {
					return
				}
				if err != nil {
					t.Error(err)
					return
				}
				for u := range turn.Updates {
					if u.Err == nil && u.Frame.Anchor != i%64 {
						t.Error("wrong frame")
					}
				}
			})
		}
		wg.Go(func() { s.Close() })
		wg.Wait()
		if s.Close() != nil || d.closes.Load() != 1 || s.engine.Stats().Pending != 0 {
			t.Fatal("pending jobs after Close")
		}
	}
}

func TestReservedWorkerAndPromotedRender(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		hold := make(chan struct{})
		d := &engineTestDoc{render: func(ctx context.Context, r Request) (*image.RGBA, error) {
			if r.Priority < Visible {
				select {
				case <-hold:
				case <-ctx.Done():
					return nil, ctx.Err()
				}
			}
			return image.NewRGBA(image.Rect(0, 0, 1, 1)), nil
		}}
		e, _ := New(d, Options{Workers: 2})
		defer e.Close()
		first := submitEngine(t.Context(), e, enginePage(1, Prefetch))
		second := submitEngine(t.Context(), e, enginePage(2, Background))
		promoted := submitEngine(t.Context(), e, enginePage(2, Visible))
		expectEngine(t, promoted, nil)
		expectEngine(t, second, nil)
		close(hold)
		expectEngine(t, first, nil)
	})
}

func TestCancelledViewportReleasesPrefetch(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		payload := imageFixture(t, 120, 90, "png")
		var active atomic.Int32
		c, _ := NewChapter(make([]Size, 9), func(ctx context.Context, page int, p Priority) ([]byte, error) {
			if page == 0 {
				return payload, nil
			}
			active.Add(1)
			defer active.Add(-1)
			<-ctx.Done()
			return nil, ctx.Err()
		}, ChapterOptions{})
		s, _ := NewSession(c, Options{})
		defer s.Close()
		ctx, cancel := context.WithCancel(t.Context())
		turn, err := s.Navigate(ctx, 0, Layout{Width: 320, Height: 320}, false)
		if err != nil {
			t.Fatal(err)
		}
		completed(t, turn)
		synctest.Wait()
		if active.Load() != 3 {
			t.Fatal("unexpected speculative concurrency", active.Load())
		}
		cancel()
		synctest.Wait()
		if active.Load() != 0 || s.Current(turn) {
			t.Fatal("prefetch outlived viewport")
		}
	})
}

type resolvingDoc struct{ engineTestDoc }

func (d *resolvingDoc) Count() int { return 1 }
func (d *resolvingDoc) Size(context.Context, int) (Size, error) {
	if d.calls.Load() == 0 {
		return Size{900, 1200}, nil
	}
	return Size{1200, 800}, nil
}
func TestCorrectedGeometrySettlesAndIsCached(t *testing.T) {
	d := new(resolvingDoc)
	s, _ := NewSession(d, Options{})
	defer s.Close()
	l := Layout{Width: 900, Height: 600}
	for range 2 {
		f := completed(t, testNavigate(t, s, 0, l, false))
		if f.Slots[0].Width != 900 || d.calls.Load() != 2 {
			t.Fatal(f, d.calls.Load())
		}
	}
}

func TestMalformedFilterBuffersReturnErrors(t *testing.T) {
	for _, stride := range []int{0, 2, 128} {
		rect := image.Rect(0, 0, 8, 8)
		rgba := &image.RGBA{Pix: make([]byte, 64), Rect: rect, Stride: stride}
		gray := &image.Gray{Pix: make([]byte, 64), Rect: rect, Stride: stride}
		if !errors.Is(EnhanceMonochrome(t.Context(), rgba), ErrInvalid) || !errors.Is(EnhanceGray(t.Context(), gray), ErrInvalid) {
			t.Fatal("invalid stride", stride)
		}
	}
}
