package online

import (
	"bytes"
	"container/list"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"image"
	"image/png"
	"maps"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"time"

	"paperleap/reader"
)

const maxPageBytes = 32 << 20

type Store struct {
	dir    string
	budget int64
	// A chapter already caches the original bytes in RAM. Only share disk
	// entries and in-flight requests here, including cross-chapter prefetch.
	mu                 sync.Mutex
	pending            map[string]chan struct{}
	rejected           map[string][sha256.Size]byte
	slots, background  chan struct{}
	standard, prefetch pacer
	diskMu             sync.Mutex
	disk               map[string]*list.Element
	lru                list.List
	used               int64
}

func NewStore(root string) *Store {
	return &Store{
		dir: filepath.Join(root, "online-cache"), budget: 1 << 30,
		pending: make(map[string]chan struct{}), rejected: make(map[string][sha256.Size]byte), slots: make(chan struct{}, 6), background: make(chan struct{}, 4),
		standard: pacer{interval: 350 * time.Millisecond}, prefetch: pacer{interval: 80 * time.Millisecond},
	}
}

func imageKey(source string, p Page) string {
	var b strings.Builder
	b.WriteString(source + "\n" + p.URL + "\n")
	keys := slices.Sorted(maps.Keys(p.Headers))
	slices.SortStableFunc(keys, func(x, y string) int { return strings.Compare(strings.ToUpper(x), strings.ToUpper(y)) })
	for i, k := range keys {
		if i > 0 {
			b.WriteByte('\n')
		}
		b.WriteString(k + ":" + p.Headers[k])
	}
	if p.Encryption != nil {
		b.WriteString("\n" + p.Encryption.KeyHex + ":" + p.Encryption.IVHex)
	}
	return hashText(b.String()) + ".image"
}

type diskEntry struct {
	name    string
	touched time.Time
	size    int64
}

func (s *Store) loadDisk() {
	s.disk = make(map[string]*list.Element)
	files, _ := os.ReadDir(s.dir)
	entries := make([]diskEntry, 0, len(files))
	for _, file := range files {
		if file.IsDir() || !strings.HasSuffix(file.Name(), ".image") || !validKey(strings.TrimSuffix(file.Name(), ".image")) {
			continue
		}
		info, err := file.Info()
		if err == nil {
			entries = append(entries, diskEntry{file.Name(), info.ModTime(), info.Size()})
		}
	}
	slices.SortFunc(entries, func(a, b diskEntry) int { return a.touched.Compare(b.touched) })
	for _, e := range entries {
		s.disk[e.name] = s.lru.PushFront(e)
		s.used += e.size
	}
}

func (s *Store) touch(name string, size int64, write bool) {
	s.diskMu.Lock()
	defer s.diskMu.Unlock()
	if s.disk == nil {
		s.loadDisk()
	}
	now := time.Now()
	e := diskEntry{name, now, size}
	if old := s.disk[name]; old != nil {
		previous := s.lru.Remove(old).(diskEntry)
		s.used -= previous.size
		if !write {
			if now.Sub(previous.touched) > time.Minute {
				_ = os.Chtimes(filepath.Join(s.dir, name), now, now)
			} else {
				e.touched = previous.touched
			}
		}
	}
	s.disk[name] = s.lru.PushFront(e)
	s.used += size
	for s.used > s.budget && s.lru.Len() > 0 {
		victim := s.lru.Remove(s.lru.Back()).(diskEntry)
		delete(s.disk, victim.name)
		s.used -= victim.size
		_ = os.Remove(filepath.Join(s.dir, victim.name))
	}
}

type pacer struct {
	mu       sync.Mutex
	next     time.Time
	interval time.Duration
}

func (p *pacer) wait(ctx context.Context) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	if delay := time.Until(p.next); delay > 0 {
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-time.After(delay):
		}
	}
	p.next = time.Now().Add(p.interval)
	return nil
}

func (s *Store) acquire(ctx context.Context, key string) (func(), error) {
	for {
		s.mu.Lock()
		pending, exists := s.pending[key]
		if !exists {
			pending = make(chan struct{})
			s.pending[key] = pending
			s.mu.Unlock()
			return func() {
				s.mu.Lock()
				delete(s.pending, key)
				close(pending)
				s.mu.Unlock()
			}, nil
		}
		s.mu.Unlock()
		select {
		case <-ctx.Done():
			return nil, ctx.Err()
		case <-pending:
		}
	}
}

func validKey(key string) bool {
	if len(key) != 64 {
		return false
	}
	_, err := hex.DecodeString(key)
	return err == nil
}
func (s *Store) offline(p Page) string {
	if !validKey(p.OfflineKey) {
		return ""
	}
	return filepath.Join(s.dir, "offline", p.OfflineKey+".image")
}
func validImageFile(path string) bool {
	if path == "" {
		return false
	}
	f, err := os.Stat(path)
	return err == nil && f.Mode().IsRegular() && f.Size() > 0 && f.Size() <= maxPageBytes
}
func readImageFile(path string) []byte {
	if validImageFile(path) {
		if data, err := os.ReadFile(path); err == nil {
			if _, err := reader.ImageSize(data); err == nil {
				return data
			}
		}
	}
	return nil
}

// A valid header may conceal a truncated scan. Remember only its digest.
// A delayed decoder error must never evict a newer download for the same URL.
func (s *Store) rejectImage(source string, page Page, data []byte) {
	key := imageKey(source, page)
	digest := sha256.Sum256(data)
	s.mu.Lock()
	s.rejected[key] = digest
	s.mu.Unlock()
}

func (s *Store) Image(ctx context.Context, src *Source, p Page, priority reader.Priority) ([]byte, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if priority < reader.Visible {
		select {
		case <-ctx.Done():
			return nil, ctx.Err()
		case s.background <- struct{}{}:
		}
		defer func() { <-s.background }()
	}
	key := imageKey(src.ID, p)
	release, err := s.acquire(ctx, key)
	if err != nil {
		return nil, err
	}
	defer release()
	s.mu.Lock()
	bad, retry := s.rejected[key]
	s.mu.Unlock()
	offline := s.offline(p)
	repair := false
	if data := readImageFile(offline); data != nil {
		if !retry || sha256.Sum256(data) != bad {
			return data, nil
		}
		repair = true
	}
	complete := func(data []byte) ([]byte, error) {
		if !retry {
			return data, nil
		}
		if sha256.Sum256(data) == bad {
			return nil, errors.New("图片内容已损坏，请刷新本章地址")
		}
		if repair {
			// Preserve the offline file until a replacement actually decodes.
			if _, err := reader.DecodeImage(ctx, data, reader.FullPage(0, 128)); err != nil {
				return nil, err
			}
			if existing := readImageFile(offline); existing != nil && sha256.Sum256(existing) == bad {
				if err := writeAtomic(offline, data); err != nil {
					return nil, err
				}
			}
		}
		s.mu.Lock()
		if s.rejected[key] == bad {
			delete(s.rejected, key)
		}
		s.mu.Unlock()
		return data, nil
	}
	path := filepath.Join(s.dir, key)
	if data := readImageFile(path); data != nil && (!retry || sha256.Sum256(data) != bad) {
		s.touch(key, int64(len(data)), false)
		return complete(data)
	}
	if priority == reader.Background {
		err = s.standard.wait(ctx)
	} else if priority == reader.Prefetch {
		err = s.prefetch.wait(ctx)
	}
	if err != nil {
		return nil, err
	}
	select {
	case <-ctx.Done():
		return nil, ctx.Err()
	case s.slots <- struct{}{}:
	}
	data, err := src.Image(ctx, p)
	<-s.slots
	if err != nil {
		return nil, err
	}
	if err = ctx.Err(); err != nil {
		return nil, err
	}
	if len(data) > maxPageBytes {
		return nil, errors.New("图片超过 32 MB 限制")
	}
	if _, err := reader.ImageSize(data); err != nil {
		return nil, err
	}
	if _, err := complete(data); err != nil {
		return nil, err
	}
	if writeAtomic(path, data) == nil {
		s.touch(key, int64(len(data)), true)
	}
	return data, nil
}

func decodeCover(ctx context.Context, data []byte) *image.RGBA {
	if data == nil {
		return nil
	}
	req := reader.FullPage(0, 256)
	req.Purpose = reader.Thumbnail
	img, _ := reader.DecodeImage(ctx, data, req)
	return img
}

func (s *Shelf) SavedCover(ctx context.Context, sourceID, comicID string) *image.RGBA {
	return decodeCover(ctx, readImageFile(s.CoverPath(sourceID, comicID)))
}

// Cover is called off-thread. The small shelf copy has an independent
// lifetime so an evicted temporary image never leaves the shelf empty.
func (s *Store) Cover(ctx context.Context, shelf *Shelf, src *Source, book Comic) *image.RGBA {
	path := shelf.CoverPath(src.ID, book.ID)
	if img := shelf.SavedCover(ctx, src.ID, book.ID); img != nil {
		return img
	}
	if book.CoverURL == "" {
		return nil
	}
	data, err := s.Image(ctx, src, Page{ID: "cover", URL: book.CoverURL, Headers: map[string]string{"Referer": src.Website}}, reader.Prefetch)
	if err != nil {
		return nil
	}
	img := decodeCover(ctx, data)
	if img == nil {
		return nil
	}
	if shelf.Find(src.ID, book.ID).SourceID != "" {
		var buf bytes.Buffer
		if png.Encode(&buf, img) == nil && buf.Len() <= 5<<20 {
			_ = writeAtomic(path, buf.Bytes())
		}
	}
	return img
}
