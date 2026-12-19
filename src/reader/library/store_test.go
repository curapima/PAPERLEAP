package library

import (
	"encoding/json"
	"math"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"paperleap/reader"
)

func write(t *testing.T, path, data string) {
	t.Helper()
	if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, []byte(data), 0600); err != nil {
		t.Fatal(err)
	}
}

func read(t *testing.T, path string) string {
	t.Helper()
	b, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	return string(b)
}

func openProfile(t *testing.T, dir string) *Store {
	t.Helper()
	s, err := Open(dir)
	if err != nil {
		t.Fatal(err)
	}
	return s
}

func flush(t *testing.T, s *Store) {
	t.Helper()
	if err := s.Flush(); err != nil {
		t.Fatal(err)
	}
}

func TestPreferencesRoundTripAndLegacyMargins(t *testing.T) {
	dir := t.TempDir()
	defaults := openProfile(t, dir).Preferences()
	if !defaults.Order.Double || !defaults.Order.RTL || !defaults.Order.CoverSingle || defaults.Filters != reader.ComicHD {
		t.Fatalf("fresh profile: %+v", defaults)
	}
	path := filepath.Join(dir, settingsFile)
	write(t, path, `{"ReaderMode":"SinglePage","FitMode":"FitWidth","RightToLeft":false,"KeepCoverSingle":false,
		"ReaderTheme":"Dark","EnhanceMonochrome":true,"AiDenoise":true,
		"ChapterDescending":true,"IsMaximized":true,"WindowLeft":-760,"WindowTop":0,
		"WindowWidth":1440,"WindowHeight":900,"FullScreenMargin":"Standard","FutureOption":{"enabled":true}}`)
	s := openProfile(t, dir)
	p := s.Preferences()
	if p.Order.Double || p.Order.CoverSingle || p.Order.RTL || p.Theme != 2 || p.Fit != reader.FitWidth ||
		p.Filters != reader.AIDenoise || p.Margin != 3 || !p.ChapterDescending || !p.IsMaximized ||
		*p.WindowLeft != -760 || *p.WindowTop != 0 || p.WindowWidth != 1440 || p.WindowHeight != 900 {
		t.Fatalf("legacy: %+v", p)
	}
	p.Margin = 4.31
	p.DisableUpdateCheck = true
	p.Theme = 1
	p.Filters = reader.Monochrome
	s.SetPreferences(p)
	*p.WindowLeft = 55
	if *s.Preferences().WindowLeft != -760 {
		t.Fatal("settings alias caller's memory")
	}
	flush(t, s)
	var fields map[string]json.RawMessage
	if err := json.Unmarshal([]byte(read(t, path)), &fields); err != nil {
		t.Fatal(err)
	}
	if fields["FullScreenMargin"] != nil || fields["FutureOption"] == nil || string(fields["ReaderTheme"]) != `"Sepia"` || string(fields["ComicHd"]) != "false" {
		t.Fatalf("lost legacy compatibility: %s", read(t, path))
	}
	p = openProfile(t, dir).Preferences()
	if p.Margin != 4.5 || p.Filters != reader.Monochrome || *p.WindowLeft != -760 || !p.DisableUpdateCheck {
		t.Fatalf("reloaded: %+v", p)
	}
	p.Fit, p.Theme, p.Margin = 255, 255, 999
	p.WindowHeight, p.WindowWidth, *p.WindowLeft = math.NaN(), 1, math.Inf(1)
	s.SetPreferences(p)
	flush(t, s)
	p = openProfile(t, dir).Preferences()
	if p.Margin != 15 || p.Theme != 0 || p.Fit != reader.FitPage || p.WindowWidth != 0 || p.WindowHeight != 0 || p.WindowLeft != nil {
		t.Fatalf("invalid settings were not normalized: %+v", p)
	}
}

func TestReadingHistoryCompatibilityCaseAndRemoval(t *testing.T) {
	dir := t.TempDir()
	write(t, filepath.Join(dir, historyFile), `[
		{"Path":"book.cbz","PageIndex":4,"PageCount":20,"UpdatedAt":"2025-03-12T05:00:00.1234567+00:00","Percent":25},
		{"Path":"BOOK.CBZ","PageIndex":1,"PageCount":20,"UpdatedAt":"2025-03-08T05:00:00Z"},
		{"Path":"broken.cbz","PageIndex":0,"PageCount":0}]`)
	s := openProfile(t, dir)
	p, ok := s.Find("Book.cbz")
	if !ok || p.Percent() != 25 || len(s.Recent()) != 1 || p.UpdatedAt.Nanosecond() != 123456700 {
		t.Fatalf("legacy progress %+v", s.Recent())
	}
	s.Record("other.pdf", 999, 10)
	s.Record("ignored.7z", 0, 0)
	flush(t, s)
	s = openProfile(t, dir)
	books := s.Recent()
	if len(books) != 2 || books[0].PageIndex != 9 || books[0].Percent() != 100 || books[1].Percent() != 25 {
		t.Fatalf("recent %+v", books)
	}
	s.Forget("BOOK.cbz")
	flush(t, s)
	s = openProfile(t, dir)
	if _, ok := s.Find("book.cbz"); ok || len(s.Recent()) != 1 {
		t.Fatal("forgotten entry returned")
	}
	s.ClearHistory()
	flush(t, s)
	if got := read(t, filepath.Join(dir, historyFile)); got != "[]" {
		t.Fatalf("expected empty history: %s", got)
	}
}

func TestConcurrentFlushDoesNotLoseNewerChanges(t *testing.T) {
	dir := t.TempDir()
	s := openProfile(t, dir)
	var group sync.WaitGroup
	for i := range 12 {
		group.Go(func() {
			s.Record(string(rune('a'+i))+".cbz", i, 12)
			if err := s.Flush(); err != nil {
				t.Error(err)
			}
		})
	}
	group.Wait()
	s.Record("a.cbz", 6, 12)
	flush(t, s)
	got := openProfile(t, dir)
	if p, _ := got.Find("a.cbz"); p.PageIndex != 6 || len(got.Recent()) != 12 {
		t.Fatalf("missing progress: %+v", got.Recent())
	}
}

func TestAutosaveAndCorruptFileRecovery(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, settingsFile)
	write(t, path, "{broken")
	s, err := Open(dir)
	if err == nil || !s.Preferences().Order.RTL {
		t.Fatalf("expected warning and defaults: %v", err)
	}
	s.SetPreferences(s.Preferences())
	s.Record("book.pdf", 2, 3)
	deadline := time.Now().Add(5 * time.Second)
	for {
		if _, e := os.Stat(filepath.Join(dir, historyFile)); e == nil {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("history was not saved automatically")
		}
		time.Sleep(20 * time.Millisecond)
	}
	flush(t, s)
	backups, _ := filepath.Glob(path + ".invalid-*")
	if len(backups) != 1 || read(t, backups[0]) != "{broken" || !json.Valid([]byte(read(t, path))) {
		t.Fatalf("bad backup: %v", backups)
	}
}

func TestProfileMigrationImportsOnlyMissingAndValidFilesOnce(t *testing.T) {
	root := t.TempDir()
	dir := filepath.Join(root, "PAPERLEAP")
	old := filepath.Join(root, "ComicAgain")
	openProfile(t, dir)
	if _, err := os.Stat(dir); !os.IsNotExist(err) {
		t.Error("empty profile created unexpected files")
	}
	write(t, filepath.Join(old, rootsFile), `["before"]`)
	write(t, filepath.Join(dir, rootsFile), `["after"]`)
	write(t, filepath.Join(old, "plugins", "old.Source.dll"), "skip")
	write(t, filepath.Join(old, "source-settings", "source.settings"), "test")
	write(t, filepath.Join(old, "shelf-covers", "a", "cover.png"), "cover")
	write(t, filepath.Join(old, "online-shelf.json.bak"), "backup")
	write(t, filepath.Join(old, historyFile), `[]`)
	openProfile(t, dir)
	for _, name := range []string{historyFile, "source-settings/source.settings", "shelf-covers/a/cover.png", "online-shelf.json.bak"} {
		if read(t, filepath.Join(dir, name)) != read(t, filepath.Join(old, name)) {
			t.Errorf("missing %s", name)
		}
	}
	if err := os.Remove(filepath.Join(dir, historyFile)); err != nil {
		t.Fatal(err)
	}
	imageName := "online-cache/" + strings.Repeat("A", 64) + ".image"
	write(t, filepath.Join(old, imageName), "image")
	write(t, filepath.Join(old, "online-cache", "invalid.image"), "skip")
	openProfile(t, dir)
	if read(t, filepath.Join(dir, imageName)) != "image" || read(t, filepath.Join(dir, rootsFile)) != `["after"]` {
		t.Fatal("lost current data or skipped compatible cache")
	}
	if err := os.Remove(filepath.Join(dir, imageName)); err != nil {
		t.Fatal(err)
	}
	openProfile(t, dir)
	for _, name := range []string{historyFile, imageName, "online-cache/invalid.image", "plugins/old.Source.dll"} {
		if _, err := os.Stat(filepath.Join(dir, name)); !os.IsNotExist(err) {
			t.Errorf("unexpected migration of %s", name)
		}
	}
}
