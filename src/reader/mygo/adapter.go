// Package mygo bridges the headless reader to MyGo native UI. It never opens
// a window or starts an application loop.
package mygo

import (
	"context"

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
	if s == nil || post == nil || publish == nil {
		return reader.ErrInvalid
	}
	t, err := s.Navigate(ctx, index, layout, backward)
	if err != nil {
		return err
	}
	go func() {
		for update := range t.Updates {
			if !s.Current(t) {
				return
			}
			f := update.Frame
			result := Surface{Anchor: f.Anchor, Gap: float32(f.Gap), Preview: update.Preview, CacheHits: f.CacheHits}
			for _, slot := range f.Slots {
				result.Pages = append(result.Pages, Page{
					Number: slot.Request.Page, Width: float32(slot.Width), Height: float32(slot.Height),
					Bitmap: ui.NewBitmap(slot.Image),
				})
			}
			post(func() {
				if s.Current(t) {
					publish(result, update.Err)
				}
			})
		}
	}()
	return nil
}
