// Package mygo bridges the headless reader to MyGo native UI. It never opens
// a window or starts an application loop.
package mygo

import (
	"context"
	"image"
	"weak"

	"github.com/egoist/mygo/ui"
	"paperleap/reader"
)

// Surface is ready for ui.Image. Pages are in visual left-to-right order.
// Treat bitmaps as immutable: MyGo may share pixels with the render cache.
type Surface struct {
	Anchor    int
	CacheHits int
	Gap       float32
	Pages     []Page
	Preview   bool
}
type Page struct {
	Number        int
	Width, Height float32
	Bitmap        *ui.Bitmap
}

// Navigate starts a turn without waiting for any I/O. Pass window.Update
// as post and set the view's signal from publish. Recheck the active turn
// inside the event queue, since another navigation can supersede a posted frame.
func Navigate(ctx context.Context, s *reader.Session, index int, layout reader.Layout, backward bool, post func(func()), publish func(Surface, error)) error {
	return navigate(nil, ctx, s, index, layout, backward, post, publish)
}

// Presenter is owned by one UI thread. Reusing a live bitmap preserves
// MyGo's texture ID across back/forward turns. Weak references leave both
// pixel lifetime and eviction to the reader and the active views.
type Presenter struct {
	recent [8]struct {
		image  weak.Pointer[image.RGBA]
		bitmap weak.Pointer[ui.Bitmap]
	}
	next int
}

// Navigate may call publish inline for a ready spread. Call it from the
// window thread. Cold pages and any required pixel copies stay asynchronous.
func (p *Presenter) Navigate(ctx context.Context, s *reader.Session, index int, layout reader.Layout, backward bool, post func(func()), publish func(Surface, error)) error {
	return navigate(p, ctx, s, index, layout, backward, post, publish)
}

func (p *Presenter) surface(u reader.Update) Surface {
	f := u.Frame
	result := Surface{Anchor: f.Anchor, Gap: float32(f.Gap), Preview: u.Preview, CacheHits: f.CacheHits, Pages: make([]Page, len(f.Slots))}
	for i, slot := range f.Slots {
		var bitmap *ui.Bitmap
		if p != nil {
			for _, entry := range p.recent {
				if entry.image.Value() == slot.Image {
					bitmap = entry.bitmap.Value()
					if bitmap != nil {
						break
					}
				}
			}
		}
		if bitmap == nil {
			bitmap = ui.NewBitmap(slot.Image)
			if p != nil {
				entry := &p.recent[p.next]
				entry.image, entry.bitmap = weak.Make(slot.Image), weak.Make(bitmap)
				p.next = (p.next + 1) % len(p.recent)
			}
		}
		result.Pages[i] = Page{Number: slot.Request.Page, Width: float32(slot.Width), Height: float32(slot.Height), Bitmap: bitmap}
	}
	return result
}

func navigate(p *Presenter, ctx context.Context, s *reader.Session, index int, layout reader.Layout, backward bool, post func(func()), publish func(Surface, error)) error {
	if s == nil || post == nil || publish == nil {
		return reader.ErrInvalid
	}
	t, err := s.Navigate(ctx, index, layout, backward)
	if err != nil {
		return err
	}
	if p != nil && t.Ready {
		u := <-t.Updates
		if !s.Current(t) {
			return nil
		}
		if canWrap(u.Frame) {
			publish(p.surface(u), u.Err)
		} else {
			go postConverted(s, t, u, post, publish)
		}
		return nil
	}
	go func() {
		for u := range t.Updates {
			if !s.Current(t) {
				return
			}
			// Custom backends can return padded subimages. Convert those
			// on this worker. Only contiguous built-in pages can be Ready.
			if p == nil || !canWrap(u.Frame) {
				postConverted(s, t, u, post, publish)
				continue
			}
			post(func() {
				if s.Current(t) {
					publish(p.surface(u), u.Err)
				}
			})
		}
	}()
	return nil
}

func canWrap(f reader.Frame) bool {
	for _, slot := range f.Slots {
		img := slot.Image
		if img.Rect.Min != (image.Point{}) || img.Stride != 4*img.Rect.Dx() {
			return false
		}
	}
	return true
}

func postConverted(s *reader.Session, t *reader.Turn, u reader.Update, post func(func()), publish func(Surface, error)) {
	sf := (*Presenter)(nil).surface(u)
	post(func() {
		if s.Current(t) {
			publish(sf, u.Err)
		}
	})
}
