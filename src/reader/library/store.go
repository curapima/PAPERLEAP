// Package library manages PAPERLEAP's local books and user profile.
package library

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"time"
)

const (
	rootsFile    = "libraries.json"
	historyFile  = "reading-history.json"
	settingsFile = "preferences.json"
)

func DataDir() string {
	if dir := os.Getenv("PAPERLEAP_DATA_DIR"); dir != "" {
		return dir
	}
	dir, err := os.UserCacheDir()
	if err != nil {
		return filepath.Join(os.Getenv("USERPROFILE"), "AppData", "Local", "PAPERLEAP")
	}
	return filepath.Join(dir, "PAPERLEAP")
}

type Progress struct {
	Path                 string
	PageIndex, PageCount int
	UpdatedAt            time.Time
}

func (p Progress) Percent() float64 {
	if p.PageCount <= 0 {
		return 0
	}
	return float64(min(p.PageCount-1, max(-1, p.PageIndex))+1) * 100 / float64(p.PageCount)
}

type Store struct {
	dir    string
	covers coverCache

	mu            sync.RWMutex
	roots         []string
	history       map[string]Progress
	prefs         Preferences
	savedSettings map[string]json.RawMessage
	dirty         map[string]bool
	timer         *time.Timer
	writer        sync.Mutex
	readOnly      map[string]error
}

// Open returns a usable store even when part of the profile is unreadable.
// A bad file never causes another file to be discarded or reset.
func Open(dir string) (*Store, error) {
	s := &Store{
		dir: dir, history: make(map[string]Progress),
		dirty: make(map[string]bool), readOnly: make(map[string]error),
	}
	err := migrate(dir)
	load := func(name string, target any) bool {
		path := filepath.Join(dir, name)
		raw, e := os.ReadFile(path)
		if errors.Is(e, os.ErrNotExist) {
			return false
		}
		if e == nil {
			raw = bytes.TrimPrefix(raw, []byte{0xef, 0xbb, 0xbf})
			e = json.Unmarshal(raw, target)
			if e == nil {
				if name == settingsFile {
					e = json.Unmarshal(raw, &s.savedSettings)
				}
				if e == nil {
					return true
				}
			}
			// Allow recovery on the next change only after preserving the
			// original. Never silently replace files we could not read.
			if backup := backupCorrupt(path); backup == nil {
				err = errors.Join(err, fmt.Errorf("%s 已保留损坏的原文件: %w", name, e))
				return false
			} else {
				e = errors.Join(e, backup)
			}
		}
		s.readOnly[name] = e
		err = errors.Join(err, e)
		return false
	}
	var roots []string
	if load(rootsFile, &roots) {
		for _, path := range roots {
			if full := absolute(path); full != "" && !containsPath(s.roots, full) {
				s.roots = append(s.roots, full)
			}
		}
	}
	var recent []Progress
	if load(historyFile, &recent) {
		for _, p := range recent {
			if p.Path = absolute(p.Path); p.Path != "" && p.PageCount > 0 && p.PageIndex >= 0 {
				p.PageIndex = min(p.PageIndex, p.PageCount-1)
				key := strings.ToUpper(p.Path)
				if old, ok := s.history[key]; !ok || p.UpdatedAt.After(old.UpdatedAt) {
					s.history[key] = p
				}
			}
		}
	}
	initial := settings{RightToLeft: true, KeepCoverSingle: true}
	if !load(settingsFile, &initial) {
		initial = settings{RightToLeft: true, KeepCoverSingle: true, ComicHd: true}
	}
	s.prefs = initial.preferences()
	return s, err
}

func absolute(path string) string {
	if strings.TrimSpace(path) == "" || strings.ContainsRune(path, 0) {
		return ""
	}
	full, err := filepath.Abs(path)
	if err != nil {
		return ""
	}
	return full
}

func containsPath(paths []string, full string) bool {
	return slices.ContainsFunc(paths, func(p string) bool { return strings.EqualFold(full, p) })
}

func (s *Store) AddRoot(path string) error {
	full := absolute(path)
	info, err := os.Stat(full)
	if err != nil {
		return err
	}
	if !info.IsDir() {
		return fmt.Errorf("请选择文件夹")
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if !containsPath(s.roots, full) {
		s.roots = append(s.roots, full)
		s.changed(rootsFile)
	}
	return nil
}

func (s *Store) RemoveRoot(path string) {
	full := absolute(path)
	s.mu.Lock()
	defer s.mu.Unlock()
	if containsPath(s.roots, full) {
		s.roots = slices.DeleteFunc(s.roots, func(p string) bool { return strings.EqualFold(p, full) })
		s.changed(rootsFile)
	}
}

func (s *Store) Preferences() Preferences {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return s.prefs.normalized()
}

func (s *Store) SetPreferences(p Preferences) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.prefs = p.normalized()
	s.changed(settingsFile)
}

func (s *Store) Record(path string, page, count int) {
	full := absolute(path)
	if count <= 0 || full == "" {
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	s.history[strings.ToUpper(full)] = Progress{
		Path: full, PageIndex: min(count-1, max(0, page)), PageCount: count, UpdatedAt: time.Now().UTC(),
	}
	s.changed(historyFile)
}

func (s *Store) Find(path string) (Progress, bool) {
	key := strings.ToUpper(absolute(path))
	s.mu.RLock()
	defer s.mu.RUnlock()
	p, ok := s.history[key]
	return p, ok
}

func (s *Store) Forget(path string) {
	key := strings.ToUpper(absolute(path))
	s.mu.Lock()
	defer s.mu.Unlock()
	if _, ok := s.history[key]; ok {
		delete(s.history, key)
		s.changed(historyFile)
	}
}

func (s *Store) ClearHistory() {
	s.mu.Lock()
	defer s.mu.Unlock()
	clear(s.history)
	s.changed(historyFile)
}

func (s *Store) Recent() []Progress {
	s.mu.RLock()
	books := make([]Progress, 0, len(s.history))
	for _, p := range s.history {
		books = append(books, p)
	}
	s.mu.RUnlock()
	slices.SortFunc(books, func(a, b Progress) int {
		if c := b.UpdatedAt.Compare(a.UpdatedAt); c != 0 {
			return c
		}
		return strings.Compare(a.Path, b.Path)
	})
	return books
}

// changed runs under mu. File I/O is delayed until paging slows down.
func (s *Store) changed(name string) {
	s.dirty[name] = true
	const delay = 650 * time.Millisecond
	if s.timer == nil {
		s.timer = time.AfterFunc(delay, func() { _ = s.Flush() })
	} else {
		s.timer.Reset(delay)
	}
}

// Flush waits for outstanding saves then writes any remaining changes.
// Concurrent mutations schedule a new flush even while a save is running.
func (s *Store) Flush() error {
	s.writer.Lock()
	defer s.writer.Unlock()
	s.mu.Lock()
	if s.timer != nil {
		s.timer.Stop()
	}
	dirty := s.dirty
	s.dirty = make(map[string]bool)
	prefs := s.prefs
	roots := append([]string{}, s.roots...)
	s.mu.Unlock()

	var err error
	for name := range dirty {
		var data []byte
		e := s.readOnly[name]
		if e == nil {
			switch name {
			case historyFile:
				data, e = json.Marshal(s.Recent())
			case rootsFile:
				data, e = json.MarshalIndent(roots, "", "  ")
			case settingsFile:
				data, e = s.settingsJSON(prefs)
			}
		}
		if e == nil {
			e = replaceFile(filepath.Join(s.dir, name), func(w io.Writer) error {
				_, e := w.Write(data)
				return e
			})
		}
		if e != nil {
			err = errors.Join(err, fmt.Errorf("%s: %w", name, e))
			s.mu.Lock()
			s.dirty[name] = true
			s.mu.Unlock()
		}
	}
	return err
}

func replaceFile(path string, write func(io.Writer) error) error {
	dir := filepath.Dir(path)
	if err := os.MkdirAll(dir, 0700); err != nil {
		return err
	}
	f, err := os.CreateTemp(dir, ".paperleap-*.tmp")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	err = write(f)
	if closeErr := f.Close(); err != nil || closeErr != nil {
		return errors.Join(err, closeErr)
	}
	return os.Rename(f.Name(), path)
}
