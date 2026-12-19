package online

import (
	"bytes"
	"context"
	"crypto/aes"
	"crypto/cipher"
	"crypto/sha512"
	"encoding/base64"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"strings"
	"testing"
)

func stubSource(t *testing.T, id string, handler storeTransport) *Source {
	t.Helper()
	for _, s := range Sources("") {
		if s.ID == id {
			s.client.Transport = handler
			return s
		}
	}
	t.Fatalf("missing source %s", id)
	return nil
}

func contentResponse(body string) *http.Response {
	return storeResponse("application/json", []byte(body))
}

func movedTo(path string) *http.Response {
	return &http.Response{Body: http.NoBody, Header: http.Header{"Location": {path}}, StatusCode: 302}
}

func TestCatalogDefaultsAndCancellation(t *testing.T) {
	list := Sources("")
	if len(list) != 16 || list[0].ID != "komiic-cn" {
		t.Fatal("unexpected sources")
	}
	seen := map[string]bool{}
	ctx, cancel := context.WithCancel(t.Context())
	cancel()
	for _, s := range list {
		if seen[s.ID] || !strings.HasPrefix(s.Default.APIBaseURL, "https://") {
			t.Fatal(s.ID)
		}
		seen[s.ID] = true
		s.client.Transport = storeTransport(func(*http.Request) *http.Response { t.Fatal("unexpected request"); return nil })
		if _, _, err := s.Search(ctx, "", 0, 1); !errors.Is(err, context.Canceled) {
			t.Fatal(s.ID, err)
		}
		if _, err := s.Chapters(ctx, "foo"); !errors.Is(err, context.Canceled) {
			t.Fatal(s.ID, err)
		}
		if _, err := s.Pages(ctx, "foo", "bar"); !errors.Is(err, context.Canceled) {
			t.Fatal(s.ID, err)
		}
	}
}

func TestSettingsKeepPreviousValidAccountAndProtectAtRest(t *testing.T) {
	dir := t.TempDir()
	s := Sources(dir)[2]
	if err := s.Configure(Settings{"https://example.test/api", "test-token"}); err != nil {
		t.Fatal(err)
	}
	cfg := s.Settings()
	if cfg != (Settings{"https://example.test/api/", "Token test-token"}) {
		t.Fatal(cfg)
	}
	for _, bad := range []Settings{
		{"http://example.test", ""},
		{"https://user:pass@example.test", ""},
		{"https://example.test/?key=1", ""},
		{"https://example.test/#a", ""},
		{"https://example.test/", "a\r\nAuthorization: test"},
	} {
		if s.Configure(bad) == nil || s.Settings() != cfg {
			t.Fatalf("accepted invalid settings %+v", bad)
		}
	}
	data, err := os.ReadFile(s.settingsPath())
	if err != nil || bytes.Contains(data, []byte("test-token")) {
		t.Fatal("DPAPI missing", err)
	}
	if _, err = Unprotect(data, []byte("zaimanhua")); err == nil {
		t.Fatal("credential shared across sources")
	}
	if fresh := Sources(dir)[2]; fresh.Settings() != cfg || fresh.LoadError != nil {
		t.Fatal("failed to restore", fresh.LoadError)
	}
	if err = s.Configure(s.Default); err != nil {
		t.Fatal(err)
	}
	if Sources(dir)[2].Settings() != s.Default {
		t.Fatal("logout was not persisted")
	}
	if err = os.WriteFile(s.settingsPath(), []byte("broken"), 0600); err != nil {
		t.Fatal(err)
	}
	if fresh := Sources(dir)[2]; fresh.LoadError == nil || fresh.Settings() != s.Default {
		t.Fatal("corrupt credential was accepted")
	}
}

func TestKomiicAccountAndImageRedirect(t *testing.T) {
	ctx := t.Context()
	for _, id := range []string{"komiic", "komiic-cn"} {
		s := stubSource(t, id, func(r *http.Request) *http.Response {
			if r.URL.Path == "/api/login" {
				res := contentResponse("{}")
				res.Header["Set-Cookie"] = []string{
					"komiic-access-token=; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT",
					"komiic-access-token=fresh.token; Domain=" + r.URL.Host + "; Path=/; Secure; HttpOnly",
				}
				return res
			}
			if r.URL.Host == "cdn.test" {
				if r.Header.Get("Cookie") != "" || r.Header.Get("Authorization") != "" {
					t.Fatal("CDN received session")
				}
				return storeResponse("image/png", []byte("image"))
			}
			if r.Header.Get("Cookie") != "komiic-access-token=fresh.token" {
				t.Fatal("missing session cookie")
			}
			if r.URL.Path == "/api/image/key" {
				return movedTo("https://cdn.test/a.png")
			}
			data, _ := io.ReadAll(r.Body)
			switch {
			case bytes.Contains(data, []byte("getImageLimit")):
				return contentResponse(`{"data":{"getImageLimit":{"limit":99,"usage":3,"resetInSeconds":"180"}}}`)
			case bytes.Contains(data, []byte("chaptersByComicId")):
				return contentResponse(`{"data":{"chaptersByComicId":[{"id":1,"type":"book","serial":"1"},{"id":2,"type":"chapter","serial":"11"},{"id":3,"type":"chapter","serial":"2.5"}]}}`)
			default:
				return contentResponse(`{"data":{"imagesByChapterId":[{"id":13998239931030927021,"kid":"key","width":100,"height":200}]}}`)
			}
		})
		cfg, err := s.Login(ctx, "example@example.test", "password")
		if err != nil || cfg.Authorization != "fresh.token" || s.Settings().Authorization != "" {
			t.Fatal("login", err)
		}
		q, err := s.Quota(ctx, cfg)
		if err != nil || q != (Quota{99, 3, 180}) {
			t.Fatal("quota", q, err)
		}
		if err = s.Configure(cfg); err != nil {
			t.Fatal(err)
		}
		if s.Configure(Settings{"https://other.test/", "t"}) == nil || s.Configure(Settings{s.Website, "a; other=token"}) == nil {
			t.Fatal("untrusted cookie")
		}
		chapters, err := s.Chapters(ctx, "x")
		if err != nil || len(chapters) != 3 || chapters[0].ID != "3" || chapters[2].Group != "book" {
			t.Fatal(chapters, err)
		}
		pages, err := s.Pages(ctx, "x", "y")
		if err != nil || len(pages) != 1 || pages[0].ID != "13998239931030927021" {
			t.Fatal(pages, err)
		}
		image, err := s.Image(ctx, pages[0])
		if err != nil || string(image) != "image" {
			t.Fatal("load page", err)
		}
	}
}

func TestRateLimitAndForeignRedirect(t *testing.T) {
	calls := 0
	s := stubSource(t, "copymanga", func(r *http.Request) *http.Response {
		calls++
		if r.URL.Host == "cdn.test" {
			return &http.Response{StatusCode: 429, Header: http.Header{"Retry-After": {"60"}}, Body: http.NoBody}
		}
		return movedTo("https://other.test/forbidden")
	})
	for range 2 {
		if _, err := s.Image(t.Context(), Page{URL: "https://cdn.test/image.png"}); err == nil || !strings.Contains(err.Error(), "429") {
			t.Fatal(err)
		}
	}
	if _, _, err := s.Search(t.Context(), "", 0, 1); err == nil || calls != 2 {
		t.Fatal("redirect or cooldown ignored", calls, err)
	}
}

func TestCopyMangaGroupsPaginationAndAuthorization(t *testing.T) {
	s := stubSource(t, "copymanga", func(r *http.Request) *http.Response {
		if r.URL.Host != "api.test" || r.Header.Get("Authorization") != "Token secret" {
			t.Fatal("bad endpoint")
		}
		switch {
		case strings.Contains(r.URL.Path, "comic2/"):
			return contentResponse(`{"code":200,"results":{"groups":{"book":{"name":"单行本"},"default":{}}}}`)
		case strings.Contains(r.URL.Path, "/book/"):
			return contentResponse(`{"code":200,"results":{"list":[{"uuid":"b","name":"卷1","ordered":1}],"total":1}}`)
		case strings.Contains(r.URL.Path, "/chapter/"):
			return contentResponse(`{"code":200,"results":{"chapter":{"contents":[{"url":"https://cdn.test/1.jpg"}]}}}`)
		case r.URL.Query().Get("offset") == "1":
			return contentResponse(`{"code":200,"results":{"list":[{"uuid":"1","name":"1","ordered":1}],"total":2}}`)
		default:
			return contentResponse(`{"code":200,"results":{"list":[{"uuid":"2","name":"2","ordered":2}],"total":2}}`)
		}
	})
	if err := s.Configure(Settings{"https://api.test/v1/", "secret"}); err != nil {
		t.Fatal(err)
	}
	chapters, err := s.Chapters(t.Context(), "comic")
	if err != nil || len(chapters) != 3 || chapters[0].ID != "1" || chapters[2].Group != "单行本" {
		t.Fatal(chapters, err)
	}
	pages, err := s.Pages(t.Context(), "comic", "1")
	if err != nil || len(pages) != 1 || pages[0].Headers["Authorization"] != "" {
		t.Fatal(pages, err)
	}
	s.client.Transport = storeTransport(func(r *http.Request) *http.Response {
		if strings.Contains(r.URL.Path, "comic2/") {
			return contentResponse(`{"code":200,"results":{"groups":{"default":{}}}}`)
		}
		return contentResponse(`{"code":200,"results":{"list":[{"uuid":"1"}],"total":600}}`)
	})
	if _, err = s.Chapters(t.Context(), "comic"); err == nil || !strings.Contains(err.Error(), "重复") {
		t.Fatal("repeated page", err)
	}
}

func TestZaiOffsetsAndDenial(t *testing.T) {
	s := stubSource(t, "zaimanhua", func(r *http.Request) *http.Response {
		switch r.URL.Query().Get("page") {
		case "1":
			return contentResponse(`{"errno":0,"data":{"list":[{"id":1,"title":"a"},{"id":2,"title":"b"}],"total":4}}`)
		case "2":
			return contentResponse(`{"errno":0,"data":{"list":[{"id":3,"title":"c"},{"id":4,"title":"d"}],"total":4}}`)
		default:
			return contentResponse(`{"errno":0,"data":{"data":{"canRead":false,"page_url":["https://cdn.test/1.jpg"]}}}`)
		}
	})
	list, more, err := s.Search(t.Context(), "test", 1, 2)
	if err != nil || !more || len(list) != 2 || list[0].ID != "2" || list[1].ID != "3" {
		t.Fatal(list, more, err)
	}
	if _, err = s.Pages(t.Context(), "book", "1"); err == nil {
		t.Fatal("denied chapter opened")
	}
}

func TestCccAuthenticatedWireFormat(t *testing.T) {
	encode := func(key, iv, plain []byte) []byte {
		padding := aes.BlockSize - len(plain)%aes.BlockSize
		data := append(plain, bytes.Repeat([]byte{byte(padding)}, padding)...)
		block, err := aes.NewCipher(key)
		if err != nil {
			t.Fatal(err)
		}
		cipher.NewCBCEncrypter(block, iv).CryptBlocks(data, data)
		return data
	}
	digest := sha512.Sum512([]byte("test-token"))
	key := bytes.Repeat([]byte{1}, 32)
	iv := bytes.Repeat([]byte{2}, 16)
	wrapped := encode(digest[:32], digest[15:31], []byte(fmt.Sprintf("%X:%X", key, iv)))
	image := encode(key, iv, []byte("data:image/png;base64,dGVzdA=="))
	s := stubSource(t, "creativecomic", func(r *http.Request) *http.Response {
		if r.URL.Host == "storage.googleapis.com" {
			if r.Header.Get("Authorization") != "" {
				t.Fatal("credential sent to storage")
			}
			return storeResponse("application/octet-stream", image)
		}
		if r.Header.Get("Authorization") != "Bearer test-token" {
			t.Fatal("missing credential")
		}
		if strings.Contains(r.URL.Path, "/image/") {
			return contentResponse(fmt.Sprintf(`{"code":0,"data":{"key":"%s"}}`, base64.StdEncoding.EncodeToString(wrapped)))
		}
		return contentResponse(`{"code":0,"data":{"chapter":{"proportion":[{"id":1}]}}}`)
	})
	if err := s.Configure(Settings{s.Default.APIBaseURL, "test-token"}); err != nil {
		t.Fatal(err)
	}
	pages, err := s.Pages(t.Context(), "book", "ch")
	if err != nil || len(pages) != 1 {
		t.Fatal(err)
	}
	data, err := s.Image(t.Context(), pages[0])
	if err != nil || string(data) != "test" {
		t.Fatal("wire format", err)
	}
}
