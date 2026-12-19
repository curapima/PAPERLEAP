package online

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"unicode/utf16"

	"paperleap/reader"
)

// Keep System.Text.Json's default escaping in cache identities, including
// non-ASCII comic IDs and '+' in base64 credentials.
func scopeString(value string) string {
	var b strings.Builder
	b.WriteByte('"')
	for _, r := range value {
		switch {
		case r == '\\':
			b.WriteString("\\\\")
		case r == '\t':
			b.WriteString("\\t")
		case r == '\r':
			b.WriteString("\\r")
		case r == '\n':
			b.WriteString("\\n")
		case r == '\b':
			b.WriteString("\\b")
		case r == '\f':
			b.WriteString("\\f")
		case r < 32 || r >= 127 || strings.ContainsRune("\"&'+<>`", r):
			for _, u := range utf16.Encode([]rune{r}) {
				fmt.Fprintf(&b, "\\u%04X", u)
			}
		default:
			b.WriteRune(r)
		}
	}
	b.WriteByte('"')
	return b.String()
}

func scopeID(id, comic string, settings Settings) string {
	conn := "null"
	if settings.APIBaseURL != "" {
		conn = "{\"ApiBaseUrl\":" + scopeString(settings.APIBaseURL) + ",\"Authorization\":" + scopeString(settings.Authorization) + "}"
	}
	return hashText("{\"Id\":" + scopeString(id) + ",\"comicId\":" + scopeString(comic) + ",\"connection\":" + conn + "}")
}

func (s *Store) readIndex(key string, out any) bool {
	data, err := os.ReadFile(filepath.Join(s.dir, "indexes", key))
	if err != nil {
		return false
	}
	plain, err := Unprotect(data, []byte(key))
	if err != nil {
		return false
	}
	defer clear(plain)
	return json.Unmarshal(plain, out) == nil
}
func (s *Store) writeIndex(ctx context.Context, key string, value any) error {
	plain, err := json.Marshal(value)
	if err != nil {
		return err
	}
	defer clear(plain)
	data, err := Protect(plain, []byte(key))
	if err != nil {
		return err
	}
	if err = ctx.Err(); err != nil {
		return err
	}
	return writeAtomic(filepath.Join(s.dir, "indexes", key), data)
}

func (s *Store) Chapters(ctx context.Context, src *Source, comic string, refresh bool) ([]Chapter, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	cfg := src.Settings()
	key := scopeID(src.ID, comic, cfg) + ".chapters"
	var saved []Chapter
	if !refresh && s.readIndex(key, &saved) && len(saved) > 0 {
		return saved, nil
	}
	chapters, err := src.Chapters(ctx, comic)
	if err != nil {
		return nil, err
	}
	if len(chapters) == 0 {
		return nil, errors.New("暂无可读章节，请稍后更新目录")
	}
	if src.Settings() != cfg {
		return nil, context.Canceled
	}
	return chapters, s.writeIndex(ctx, key, chapters)
}

func pagesKey(source, comic, chapter string, cfg Settings) string {
	return hashText(scopeID(source, comic, cfg)+"\n"+chapter) + ".pages"
}
func (s *Store) CachedPages(src *Source, comic, chapter string) []Page {
	var saved []Page
	if !s.readIndex(pagesKey(src.ID, comic, chapter, src.Settings()), &saved) {
		return nil
	}
	return saved
}
func (s *Store) Pages(ctx context.Context, src *Source, comic, chapter string, refresh bool) ([]Page, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	cfg := src.Settings()
	key := pagesKey(src.ID, comic, chapter, cfg)
	var saved []Page
	if !refresh && s.readIndex(key, &saved) && len(saved) > 0 {
		return saved, nil
	}
	pages, err := src.Pages(ctx, comic, chapter)
	if err != nil {
		return nil, err
	}
	if len(pages) == 0 {
		return nil, errors.New("这个章节暂时没有可读取的页面")
	}
	if src.Settings() != cfg {
		return nil, context.Canceled
	}
	for i := range pages {
		pages[i].OfflineKey = hashText(key + "\n" + pages[i].ID + "\n" + strconv.Itoa(i))
	}
	return pages, s.writeIndex(ctx, key, pages)
}

// NewDocument defers all page transfers to the reader's priority scheduler.
func (s *Store) NewDocument(src *Source, pages []Page) (*reader.Chapter, error) {
	sizes := make([]reader.Size, len(pages))
	for i, p := range pages {
		sizes[i] = reader.Size{Width: float64(p.Width), Height: float64(p.Height)}
	}
	return reader.NewChapter(sizes, func(ctx context.Context, index int, p reader.Priority) ([]byte, error) {
		return s.Image(ctx, src, pages[index], p)
	}, reader.ChapterOptions{Metered: src.Metered, InvalidPage: func(index int, data []byte) {
		s.rejectImage(src.ID, pages[index], data)
	}})
}
