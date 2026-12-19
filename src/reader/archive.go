package reader

import (
	"archive/zip"
	"container/list"
	"context"
	"hash/crc32"
	"io"

	"github.com/bodgit/sevenzip"
)

// Entries are opened in place. Their names are never resolved on disk.
func (d *imageDocument) addMember(name string, size uint64, open func() (io.ReadCloser, error), stream *solidStream) error {
	if size > maxImageBytes || len(d.pages) >= maxImagePages {
		return ErrTooLarge
	}
	p := &imagePage{name: name, open: open, length: size, stream: stream}
	if stream != nil {
		p.offset = len(stream.members)
		stream.members = append(stream.members, p)
	}
	d.pages = append(d.pages, p)
	return nil
}

func (d *imageDocument) indexZip(path string) error {
	r, err := zip.OpenReader(path)
	if err != nil {
		if r != nil {
			r.Close()
		}
		return err
	}
	d.archive = r
	for _, f := range r.File {
		if f.Mode().IsRegular() && IsImage(f.Name) {
			if err := d.addMember(f.Name, f.UncompressedSize64, f.Open, nil); err != nil {
				return err
			}
		}
	}
	return nil
}

// sevenzip reuses a decoder if the previous entry in its compressed stream
// was closed. Traverse each stream in physical order, independently of the
// natural page ordering, so reverse-sorted archives need only a single pass
// while their extracted images fit the cache.
type solidStream struct {
	members []*imagePage
	next    int
}

type sevenCache struct {
	gate   chan struct{}
	budget int
	used   int
	recent list.List
}

type cachedMember struct {
	page *imagePage
	data []byte
}

func (d *imageDocument) indexSeven(path string) error {
	r, err := sevenzip.OpenReader(path)
	if err != nil {
		return err
	}
	d.archive = r
	d.seven = &sevenCache{gate: make(chan struct{}, 1), budget: 256 << 20}
	streams := make(map[int]*solidStream)
	for _, f := range r.File {
		if !f.Mode().IsRegular() || !IsImage(f.Name) {
			continue
		}
		s := streams[f.Stream]
		if s == nil {
			s = new(solidStream)
			streams[f.Stream] = s
		}
		if err := d.addMember(f.Name, f.UncompressedSize, f.Open, s); err != nil {
			return err
		}
		s.members[len(s.members)-1].crc = f.CRC32
	}
	return nil
}

func (c *sevenCache) extract(ctx context.Context, p *imagePage) ([]byte, error) {
	select {
	case <-ctx.Done():
		return nil, ctx.Err()
	case c.gate <- struct{}{}:
	}
	defer func() { <-c.gate }()
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if p.cached != nil {
		c.recent.MoveToFront(p.cached)
		return p.cached.Value.(cachedMember).data, nil
	}
	stream := p.stream
	if stream.next > p.offset {
		// A backwards seek to an evicted member starts a new sequential pass.
		stream.next = 0
	}
	for {
		page := stream.members[stream.next]
		data, err := page.read(ctx)
		if err != nil {
			return nil, err
		}
		stream.next++
		// 7z headers may omit a member checksum. When present, verify the
		// decoded bytes before exposing them to the cache or image codecs.
		if page.crc != 0 && crc32.ChecksumIEEE(data) != page.crc {
			if page == p {
				return nil, zip.ErrChecksum
			}
			continue
		}
		if page.cached == nil && len(data) <= c.budget {
			for c.used+len(data) > c.budget {
				old := c.recent.Remove(c.recent.Back()).(cachedMember)
				old.page.cached = nil
				c.used -= len(old.data)
			}
			page.cached = c.recent.PushFront(cachedMember{page, data})
			c.used += len(data)
		}
		if page == p {
			return data, nil
		}
		if page.size.Load() == nil {
			if size, err := ImageSize(data); err == nil {
				page.size.Store(&size)
			}
		}
	}
}
