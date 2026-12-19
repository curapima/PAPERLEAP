package online

import (
	"bytes"
	"cmp"
	"fmt"
	"net/url"
	"regexp"
	"strconv"
	"strings"

	"github.com/andybalholm/cascadia"
	"golang.org/x/net/html"
)

type webSource struct{ connection }

type node = html.Node

func find(n *node, selector string) *node {
	if n == nil {
		return nil
	}
	return cascadia.Query(n, cascadia.MustCompile(selector))
}
func findAll(n *node, selector string) []*node {
	if n == nil {
		return nil
	}
	return cascadia.QueryAll(n, cascadia.MustCompile(selector))
}
func attr(n *node, key string) string {
	if n != nil {
		for _, a := range n.Attr {
			if a.Key == key {
				return strings.TrimSpace(a.Val)
			}
		}
	}
	return ""
}
func content(n *node) string {
	if n == nil {
		return ""
	}
	var b strings.Builder
	for child := range n.Descendants() {
		if child.Type == html.TextNode {
			b.WriteString(child.Data)
		}
	}
	return strings.Join(strings.Fields(b.String()), " ")
}
func (w webSource) document(path string, headers map[string]string) (*node, response, error) {
	res, err := w.request(path, headers, nil, nil)
	if err != nil {
		return nil, response{}, err
	}
	doc, err := html.Parse(bytes.NewReader(res.data))
	return doc, res, err
}
func (w webSource) relative(href string) string {
	u, err := webURL(absolute(w.APIBaseURL, href))
	if err != nil {
		return ""
	}
	root, _ := url.Parse(w.APIBaseURL)
	if !sameOrigin(u, root) {
		return ""
	}
	return u.RequestURI()
}

var bgCover = regexp.MustCompile(`url\(['"]?([^)'"]+)`)
var seriesPath = regexp.MustCompile(`/series/([^/?#]+)`)
var titleNum = regexp.MustCompile(`title_?[Nn]o=(\d+)`)

func matchGroup(pattern *regexp.Regexp, text string) string {
	parts := pattern.FindStringSubmatch(text)
	if len(parts) > 1 {
		return parts[1]
	}
	return ""
}

func (w webSource) cover(card *node) string {
	img := find(card, "img, amp-img")
	src := cmp.Or(attr(img, "data-src"), attr(img, "src"))
	if src == "" {
		src = matchGroup(bgCover, attr(find(card, ".mh-cover"), "style"))
	}
	if src == "" {
		src = attr(find(card, "picture source"), "srcset")
	}
	return absolute(w.APIBaseURL, src)
}

func (w webSource) search(q string, offset, limit int) ([]Comic, bool, error) {
	return sliceComics(offset, limit, func(page int) ([]Comic, bool, error) {
		if w.ID == "rawkuma" {
			return w.rawkumaSearch(q, page)
		}
		path, cards, links := w.cardSelectors(q, page)
		if path == "" {
			return nil, false, errFormat
		}
		doc, _, err := w.document(path, nil)
		if err != nil {
			return nil, false, err
		}
		var list []Comic
		for _, card := range findAll(doc, cards) {
			link := find(card, links)
			if link == nil {
				continue
			}
			href := attr(link, "href")
			id, title := w.relative(href), content(link)
			switch w.ID {
			case "baozimh":
				title = cmp.Or(content(find(card, ".comics-card__title")), attr(link, "title"))
				if strings.Contains(title, "{{") {
					continue
				}
			case "manhuagui":
				title = cmp.Or(attr(link, "title"), title)
			case "manhuaren":
				id, _, _ = strings.Cut(id, "?")
				title = cmp.Or(content(find(link, ".book-list-info-title")), title)
			case "godamh":
				title = cmp.Or(content(find(card, "h3")), attr(link, "title"), title)
			case "dongmanmanhua":
				id = matchGroup(titleNum, href)
				title = cmp.Or(content(find(card, ".subj")), attr(link, "title"))
			case "weebcentral":
				id = matchGroup(seriesPath, href)
				title = cmp.Or(content(find(card, "a.link[href*='/series/']")), strings.TrimSuffix(attr(find(card, "img"), "alt"), " cover"))
			}
			if id != "" && title != "" {
				list = append(list, Comic{id, title, w.cover(card)})
			}
		}
		if len(list) == 0 && page == 1 && q == "" {
			return nil, false, fmt.Errorf("%s 书目结构已变化或当前线路不可用", w.Name)
		}
		return list, w.hasMore(doc, q, page, len(list)), nil
	})
}

func (w webSource) cardSelectors(q string, page int) (path, cards, links string) {
	num := strconv.Itoa(page)
	switch w.ID {
	case "baozimh":
		path = "classify?page=" + num
		if q != "" {
			path = "search?q=" + escape(q)
		}
		cards, links = ".comics-card", "a.comics-card__poster"
	case "manhuagui":
		path = "list/view_p" + num + ".html"
		if q != "" {
			path = "s/" + escape(q) + "_p" + num + ".html"
		}
		cards, links = "#contList > li, .book-result > ul > li", ".book-detail dt > a, a.bcover"
	case "godamh":
		path = "manga"
		if q != "" {
			path = "s/" + escape(q) + "?page=" + num
		} else if page > 1 {
			path += "/page/" + num
		}
		cards, links = "div.pb-2", "a[href*='/manga/']"
	case "dongmanmanhua":
		cards, links = "li", "a[href*='title_no='], a[href*='titleNo=']"
		path = "top"
		if q != "" {
			path = "search?keyword=" + escape(q) + "&page=" + num
			cards = ".card_lst li"
		} else if page > 1 {
			path = "genres"
		}
	case "weebcentral":
		sort := "Popularity"
		if q != "" {
			sort = "Best+Match&text=" + escape(q)
		}
		path = fmt.Sprintf("search/data?limit=32&offset=%d&sort=%s&order=Descending&display_mode=Full+Display", (page-1)*32, sort)
		cards, links = "article.bg-base-300", "a[href*='/series/']"
	case "dm5", "mangabz", "manhuaren":
		path = "manhua-list-p" + num + "/"
		if w.ID == "mangabz" {
			path = "manga-list-p" + num + "/"
		}
		if q != "" {
			path = "search?title=" + escape(q) + "&language=1&page=" + num
		}
		cards, links = "ul.mh-list > li, .banner_detail_form", "h2 a, .title > a"
		if w.ID == "manhuaren" {
			cards, links = ".manga-list-2 > li, .book-list > li", ".manga-list-2-title > a, .book-list-info > a"
		}
	}
	return
}

func (w webSource) hasMore(doc *node, q string, page, count int) bool {
	next := strconv.Itoa(page + 1)
	selector := ".page-pagination a"
	switch w.ID {
	case "baozimh":
		return q == "" && count >= 36
	case "manhuagui":
		return find(doc, "span.current + a") != nil
	case "manhuaren":
		return count >= 20
	case "weebcentral":
		return find(doc, "button[hx-get*='offset=']") != nil
	case "dongmanmanhua":
		return q == "" && page == 1 || q != "" && find(doc, ".paginate a[href*='page="+next+"']") != nil
	case "godamh":
		if find(doc, "a[href*='/page/"+next+"'],a[href*='page="+next+"']") != nil {
			return true
		}
		selector = "a[href]"
	}
	for _, a := range findAll(doc, selector) {
		switch content(a) {
		case ">", "下一页", "下一頁", "Next":
			return true
		}
	}
	return false
}

func (w webSource) rawkumaSearch(q string, page int) ([]Comic, bool, error) {
	path := "wp-json/wp/v2/manga?page=" + strconv.Itoa(page) + "&per_page=20&_embed"
	if q != "" {
		path += "&search=" + escape(q)
	}
	res, err := w.request(path, nil, nil, nil)
	if err != nil {
		return nil, false, err
	}
	var list []obj
	if parseJSON(res.data, &list) != nil || list == nil {
		return nil, false, errFormat
	}
	var comics []Comic
	for _, v := range list {
		var cover string
		for _, m := range v.object("_embedded").items("wp:featuredmedia") {
			if cover = m.str("source_url"); cover != "" {
				break
			}
		}
		comics = append(comics, Comic{v.str("id"), html.UnescapeString(v.object("title").str("rendered")), cover})
	}
	return comics, len(comics) >= 20, nil
}
