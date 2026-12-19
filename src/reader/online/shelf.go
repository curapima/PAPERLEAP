package online

import (
	"bytes"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"time"
)

// These records also round-trip the version 1 online-shelf.json file.
type Progress struct {
	ChapterID    string `json:"ChapterId"`
	ChapterTitle string
	Group        string
	PageIndex    int
	PageCount    int
	ReadAt       time.Time
}

type Entry struct {
	SourceID   string `json:"SourceId"`
	SourceName string
	Website    string
	Comic      Comic
	AddedAt    time.Time
	IsOnShelf  bool
	Progress   *Progress
}

func (e Entry) LastRead() time.Time {
	if e.Progress != nil {
		return e.Progress.ReadAt
	}
	return e.AddedAt
}

type shelfFile struct {
	Version int
	Entries []Entry
}

type Shelf struct {
	path     string
	mu       sync.RWMutex
	entries  map[[2]string]Entry
	warning  string
	readOnly bool
	// Coalesce rapid turns and flush the latest snapshot on close.
	dirty      chan struct{}
	done       chan struct{}
	writeError error
}

func hashText(text string) string { return fmt.Sprintf("%X", sha256.Sum256([]byte(text))) }

func writeAtomic(path string, body []byte) error {
	dir := filepath.Dir(path)
	if err := os.MkdirAll(dir, 0700); err != nil {
		return err
	}
	f, err := os.CreateTemp(dir, "paperleap-*.tmp")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	if _, err = f.Write(body); err == nil {
		err = f.Sync()
	}
	if closeErr := f.Close(); err != nil {
		return err
	} else if closeErr != nil {
		return closeErr
	}
	return os.Rename(f.Name(), path)
}

func readShelf(path string) ([]byte, []Entry, error) {
	data, err := os.ReadFile(path)
	if err != nil {
		return nil, nil, err
	}
	var f shelfFile
	if json.Unmarshal(bytes.TrimPrefix(data, []byte{0xef, 0xbb, 0xbf}), &f) != nil || f.Version != 1 || f.Entries == nil {
		return nil, nil, errors.New("无法识别书架文件版本")
	}
	for _, e := range f.Entries {
		if strings.TrimSpace(e.SourceID) == "" || strings.TrimSpace(e.Comic.ID) == "" {
			return nil, nil, errors.New("书架数据不完整")
		}
	}
	return data, f.Entries, nil
}

func OpenShelf(root string) *Shelf {
	s := &Shelf{path: filepath.Join(root, "online-shelf.json"), entries: make(map[[2]string]Entry), dirty: make(chan struct{}, 1), done: make(chan struct{})}
	prev, entries, err := readShelf(s.path)
	if err != nil {
		if _, fallback, bErr := readShelf(s.path + ".bak"); bErr == nil {
			entries = fallback
			s.warning = "已从上一次备份恢复在线书架。"
		} else if !os.IsNotExist(err) || !os.IsNotExist(bErr) {
			s.warning = "在线书架已只读，请恢复 online-shelf.json 或其备份后重启。"
			s.readOnly = true
		}
	}
	for _, e := range entries {
		key := [2]string{e.SourceID, e.Comic.ID}
		if _, exists := s.entries[key]; !exists {
			s.entries[key] = e
		}
	}
	go s.writer(prev)
	return s
}

func (s *Shelf) writer(prev []byte) {
	defer close(s.done)
	for range s.dirty {
		data, err := json.MarshalIndent(shelfFile{1, s.list(false, false)}, "", "  ")
		if err == nil && len(prev) > 0 {
			err = writeAtomic(s.path+".bak", prev)
		}
		if err == nil {
			err = writeAtomic(s.path, data)
		}
		if err == nil {
			prev = data
		}
		s.mu.Lock()
		s.writeError = err
		s.mu.Unlock()
	}
}

func (s *Shelf) Close() error {
	close(s.dirty)
	<-s.done
	return s.writeError
}

func (s *Shelf) Warning() string {
	s.mu.RLock()
	defer s.mu.RUnlock()
	if s.writeError != nil {
		return "在线书架保存失败，无法写入本地目录。"
	}
	return s.warning
}

func (s *Shelf) Find(sourceID, comicID string) Entry {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return s.entries[[2]string{sourceID, comicID}]
}

func (s *Shelf) Recent() []Entry { return s.list(false, true) }
func (s *Shelf) Books() []Entry  { return s.list(true, false) }

func (s *Shelf) list(books, recent bool) []Entry {
	s.mu.RLock()
	entries := make([]Entry, 0, len(s.entries))
	for _, e := range s.entries {
		if books && !e.IsOnShelf || recent && e.Progress == nil {
			continue
		}
		entries = append(entries, e)
	}
	s.mu.RUnlock()
	slices.SortFunc(entries, func(a, b Entry) int {
		if c := b.LastRead().Compare(a.LastRead()); c != 0 {
			return c
		}
		if c := strings.Compare(a.SourceID, b.SourceID); c != 0 {
			return c
		}
		return strings.Compare(a.Comic.ID, b.Comic.ID)
	})
	return entries
}

func (s *Shelf) update(src *Source, book Comic, onShelf *bool, progress *Progress) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.readOnly {
		return errors.New(s.warning)
	}
	if book.ID == "" || src.ID == "" {
		return errors.New("未提供漫画编号")
	}
	key := [2]string{src.ID, book.ID}
	e, ok := s.entries[key]
	if !ok {
		e = Entry{SourceID: src.ID, AddedAt: time.Now().UTC()}
	}
	if progress != nil {
		if e.Progress != nil && e.Progress.ReadAt.After(progress.ReadAt) {
			return nil
		}
		latest := *progress
		latest.PageIndex = min(max(0, latest.PageCount-1), max(0, latest.PageIndex))
		e.Progress = &latest
	}
	if onShelf != nil {
		e.IsOnShelf = *onShelf
	}
	e.Comic, e.SourceName, e.Website = book, src.Name, src.Website
	s.entries[key] = e
	select {
	case s.dirty <- struct{}{}:
	default:
	}
	return nil
}

func (s *Shelf) Set(src *Source, book Comic, present bool) error {
	return s.update(src, book, &present, nil)
}
func (s *Shelf) Record(src *Source, book Comic, p Progress) error {
	return s.update(src, book, nil, &p)
}

func (s *Shelf) CoverPath(sourceID, comicID string) string {
	return filepath.Join(filepath.Dir(s.path), "shelf-covers", hashText(sourceID+"\n"+comicID)+".png")
}

func Resume(chapters []Chapter, p *Progress) (int, int, error) {
	if len(chapters) == 0 {
		return -1, 0, errors.New("暂无可读章节")
	}
	if p == nil {
		return 0, 0, nil
	}
	for i, ch := range chapters {
		if ch.ID == p.ChapterID && ch.Group == p.Group {
			return i, max(0, p.PageIndex), nil
		}
	}
	return -1, 0, errors.New("上次阅读的章节已不在目录中，请重新选择。原进度已保留。")
}
