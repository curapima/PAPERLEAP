// Package online implements the built-in sources. Each operation captures a
// connection snapshot so that pagination never mixes two accounts.
package online

import (
	"context"
	"errors"
	"fmt"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"time"
)

type Comic struct {
	ID       string `json:"Id"`
	Title    string
	CoverURL string `json:"CoverUrl"`
}
type Chapter struct {
	ID           string `json:"Id"`
	Title, Group string
}
type ImageEncryption struct {
	KeyHex string
	IVHex  string `json:"IvHex"`
}
type Page struct {
	ID            string `json:"Id"`
	URL           string `json:"Url"`
	Width, Height int
	Headers       map[string]string
	OfflineKey    string
	Encryption    *ImageEncryption
}
type Settings struct {
	APIBaseURL    string `json:"ApiBaseUrl"`
	Authorization string
}
type Quota struct{ Limit, Usage, ResetInSeconds int }

type Source struct {
	ID, Name, Website, Scheme  string
	Default                    Settings
	Account, Metered, External bool
	LoadError                  error
	root                       string
	client                     *http.Client
	mu                         sync.Mutex
	settings                   Settings
	cooldown                   map[string]time.Time
	plugin                     *sourcePlugin
}

// Sources reads connection settings under the application data directory.
// An empty root gives transient sources with no access to saved credentials.
func Sources(root string) []*Source {
	client := sourceClient()
	var list []*Source
	add := func(id, name, site, api, scheme string) {
		if api == "" {
			api = site
		}
		account := scheme == "Cookie"
		s := &Source{
			ID: id, Name: name, Website: "https://" + site + "/", Default: Settings{APIBaseURL: "https://" + api + "/"},
			Account: account, Metered: account, Scheme: scheme, root: root, client: client, cooldown: map[string]time.Time{},
		}
		s.settings = s.Default
		if root != "" {
			s.LoadError = s.loadSettings()
		}
		list = append(list, s)
	}
	add("komiic-cn", "Komiic（中国区）", "komiic.cc", "", "Cookie")
	add("komiic", "Komiic", "komiic.com", "", "Cookie")
	add("copymanga", "拷贝漫画", "www.mangacopy.com", "api.2024manga.com/api/v3", "Token")
	add("zaimanhua", "再漫画", "www.zaimanhua.com", "m.zaimanhua.com/api/app/v1", "Bearer")
	add("baozimh", "包子漫画", "cn.twmanga.com", "", "Bearer")
	add("godamh", "GoDa 漫画", "godamh.com", "", "Bearer")
	add("mkzhan", "漫客栈", "www.mkzhan.com", "comic.mkzcdn.com", "Bearer")
	add("dongmanmanhua", "咚漫漫画", "www.dongmanmanhua.cn", "", "Bearer")
	add("manhuagui", "漫画柜", "www.manhuagui.com", "", "Bearer")
	add("mangabz", "MangaBZ", "mangabz.com", "", "Bearer")
	add("manhuaren", "漫画人", "www.manhuaren.com", "", "Bearer")
	add("dm5", "DM5 动漫屋", "www.dm5.com", "", "Bearer")
	add("creativecomic", "CCC 追漫台", "www.creative-comic.tw", "api.creative-comic.tw", "Bearer")
	add("mangadex", "MangaDex", "mangadex.org", "api.mangadex.org", "Bearer")
	add("weebcentral", "WeebCentral", "weebcentral.com", "", "Bearer")
	add("rawkuma", "Rawkuma（日文生肉）", "rawkuma.net", "", "Bearer")
	if root != "" {
		list = discoverPlugins(root, list, client)
	}
	return list
}

type provider interface {
	search(string, int, int) ([]Comic, bool, error)
	chapters(string) ([]Chapter, error)
	pages(string, string) ([]Page, error)
}

type connection struct {
	*Source
	Settings
	ctx context.Context
}

func (s *Source) provider(ctx context.Context) provider {
	c := connection{s, s.Settings(), ctx}
	if s.External {
		return externalSource{c}
	}
	switch s.ID {
	case "komiic", "komiic-cn":
		return komiic{c}
	case "copymanga":
		return copyManga{c}
	case "zaimanhua":
		return zai{c}
	case "mangadex":
		return dex{c}
	case "creativecomic":
		return ccc{c}
	case "mkzhan":
		return mkzhan{c}
	default:
		return webSource{c}
	}
}

func (s *Source) Search(ctx context.Context, keyword string, offset, limit int) ([]Comic, bool, error) {
	if offset < 0 || offset > 1_000_000 {
		return nil, false, errors.New("无效分页位置")
	}
	if err := ctx.Err(); err != nil {
		return nil, false, err
	}
	return s.provider(ctx).search(strings.TrimSpace(keyword), offset, min(50, max(limit, 1)))
}

func (s *Source) Chapters(ctx context.Context, comicID string) ([]Chapter, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	chapters, err := s.provider(ctx).chapters(comicID)
	if err != nil {
		return nil, err
	}
	if len(chapters) == 0 {
		return nil, fmt.Errorf("%s 未找到可读目录，请确认作品状态或阅读权限", s.Name)
	}
	for _, ch := range chapters {
		if ch.ID == "" {
			return nil, errFormat
		}
	}
	return chapters, nil
}
func (s *Source) Pages(ctx context.Context, comicID, chapterID string) ([]Page, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	pages, err := s.provider(ctx).pages(comicID, chapterID)
	if err != nil {
		return nil, err
	}
	if len(pages) == 0 {
		return nil, fmt.Errorf("%s 没有可读取的图片，请确认登录或购买权限", s.Name)
	}
	for _, p := range pages {
		if _, err := webURL(p.URL); err != nil {
			return nil, err
		}
	}
	return pages, nil
}

var errFormat = errors.New("漫画源返回的数据不完整，请确认访问权限或更新图源")

func pageList(urls []string, referer string) []Page {
	headers := map[string]string{"Referer": referer, "User-Agent": userAgent}
	pages := make([]Page, len(urls))
	for i, u := range urls {
		pages[i] = Page{ID: strconv.Itoa(i), URL: u, Headers: headers}
	}
	return pages
}

func escape(v string) string {
	return strings.ReplaceAll(url.QueryEscape(v), "+", "%20")
}

func sliceComics(offset, limit int, fetch func(int) ([]Comic, bool, error)) ([]Comic, bool, error) {
	var result []Comic
	seen := map[string]bool{}
	for page := 1; page <= 200; page++ {
		list, more, err := fetch(page)
		if err != nil {
			return nil, false, err
		}
		before := len(seen)
		for _, c := range list {
			if seen[c.ID] || c.ID == "" || c.Title == "" {
				continue
			}
			seen[c.ID] = true
			if offset > 0 {
				offset--
				continue
			}
			if len(result) == limit {
				return result, true, nil
			}
			result = append(result, c)
		}
		if !more || before == len(seen) {
			return result, false, nil
		}
		if len(result) == limit {
			return result, true, nil
		}
	}
	return nil, false, errors.New("分页超出支持范围，请缩小搜索范围")
}
