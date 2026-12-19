package reader

import (
	"container/list"
	"image"
)

type Statistics struct {
	Bytes, Budget           int64
	Pages, Pending          int
	Hits, Misses, Evictions uint64
}

// The scheduler lock covers both the cache and the in-flight map. A consumer
// can never fall into a gap between a completed job and its cached result.
type pageCache struct {
	entries   map[Request]*list.Element
	queues    [3]list.List
	protected int64
	stats     Statistics
}
type cachedPage struct {
	key   Request
	img   *image.RGBA
	tier  Priority
	bytes int64
}

func (c *pageCache) touch(el *list.Element, priority Priority) {
	e := el.Value.(*cachedPage)
	tier := min(Visible, priority)
	if e.tier >= tier {
		c.queues[e.tier].MoveToFront(el)
		return
	}
	c.queues[e.tier].Remove(el)
	e.tier = tier
	c.insert(e)
}
func (c *pageCache) insert(e *cachedPage) {
	q := &c.queues[e.tier]
	c.entries[e.key] = q.PushFront(e)
	if e.tier != Visible {
		return
	}
	c.protected += e.bytes
	// Age out older visible pages so speculative work still has space.
	for c.protected > c.stats.Budget-c.stats.Budget/4 && q.Len() > 1 {
		old := q.Remove(q.Back()).(*cachedPage)
		c.protected -= old.bytes
		old.tier = Prefetch
		c.entries[old.key] = c.queues[Prefetch].PushFront(old)
	}
}
func (c *pageCache) lookup(key Request, p Priority) *image.RGBA {
	el := c.entries[key]
	if el == nil {
		return nil
	}
	c.touch(el, p)
	c.stats.Hits++
	return el.Value.(*cachedPage).img
}
func (c *pageCache) put(key Request, p Priority, img *image.RGBA) {
	size := int64(cap(img.Pix))
	if size > c.stats.Budget {
		return
	}
	c.insert(&cachedPage{key, img, min(Visible, p), size})
	c.stats.Bytes += size
	for i := range c.queues {
		q := &c.queues[i]
		for c.stats.Bytes > c.stats.Budget && q.Len() > 0 {
			old := q.Remove(q.Back()).(*cachedPage)
			delete(c.entries, old.key)
			c.stats.Bytes -= old.bytes
			if old.tier == Visible {
				c.protected -= old.bytes
			}
			c.stats.Evictions++
		}
	}
}
