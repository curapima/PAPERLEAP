package online

import (
	"cmp"
	"errors"
	"fmt"
	"math"
	"net/url"
	"regexp"
	"slices"
	"strconv"
	"strings"
)

const mobileAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1"
const godaEndpoint = "https://v2.apikk.top/api/v2/"

var chapterPath = regexp.MustCompile(`/chapters/([^/?#]+)`)
var dmChapter = regexp.MustCompile(`/m\d+/?`)

func (w webSource) chapters(id string) ([]Chapter, error) {
	path := w.relative(id)
	var headers map[string]string
	switch w.ID {
	case "weebcentral":
		path = "series/" + escape(id) + "/full-chapter-list"
	case "rawkuma":
		path = "wp-admin/admin-ajax.php?manga_id=" + escape(id) + "&page=1&action=chapter_list"
	case "dongmanmanhua":
		path = "https://m.dongmanmanhua.cn/episodeList?titleNo=" + escape(id)
		headers = map[string]string{"User-Agent": mobileAgent}
	}
	if path == "" {
		return nil, errFormat
	}
	doc, _, err := w.document(path, headers)
	if err != nil {
		return nil, err
	}
	var chapters []Chapter
	seen := map[string]bool{}
	add := func(id, title, group string) {
		if id == "" || seen[id] {
			return
		}
		seen[id] = true
		chapters = append(chapters, Chapter{id, cmp.Or(title, id), cmp.Or(group, "章节")})
	}
	switch w.ID {
	case "baozimh":
		section := doc
		for _, title := range findAll(doc, ".section-title") {
			if strings.Contains(content(title), "章节目录") || strings.Contains(content(title), "章節目錄") {
				section = title.Parent
				break
			}
		}
		for _, a := range findAll(section, ".comics-chapters a") {
			add(attr(a, "href"), content(a), "章节")
		}
		sortChapterQuery(chapters, "section_slot", "chapter_slot")
	case "dongmanmanhua":
		for _, item := range findAll(doc, "[data-href*='episode_no='],a[href*='episode_no=']") {
			u, err := url.Parse(cmp.Or(attr(item, "data-href"), attr(item, "href")))
			if err != nil {
				continue
			}
			n, err := strconv.Atoi(u.Query().Get("episode_no"))
			if err != nil {
				continue
			}
			path := fmt.Sprintf("%s?title_no=%s&episode_no=%d", u.EscapedPath(), escape(id), n)
			title := cmp.Or(content(find(item, ".sub_title,.subj")), fmt.Sprintf("第 %d 话", n))
			add(path, title, "连载")
		}
		sortChapterQuery(chapters, "episode_no")
	case "manhuagui":
		for _, section := range findAll(doc, "[id^='chapter-list-']") {
			prev := section.PrevSibling
			for prev != nil && prev.Type != section.Type {
				prev = prev.PrevSibling
			}
			group := content(prev)
			for _, a := range slices.Backward(findAll(section, "li > a.status0")) {
				add(w.relative(attr(a, "href")), cmp.Or(attr(a, "title"), content(a)), group)
			}
		}
	case "manhuaren":
		for _, section := range findAll(doc, ".detail-list-select") {
			parts := strings.Split(attr(section, "id"), "-")
			group := map[string]string{"1": "连载", "2": "单行本", "3": "番外"}[parts[len(parts)-1]]
			for _, a := range slices.Backward(findAll(section, "a.chapteritem")) {
				add(w.relative(attr(a, "href")), content(a), group)
			}
		}
	case "dm5", "mangabz":
		if warning := content(find(doc, ".warning-bar")); warning != "" {
			return nil, errors.New(warning)
		}
		names := findAll(doc, ".detail-list-title > a.block")
		asc := content(find(doc, ".detail-list-title a.order")) == "正序"
		groups := findAll(doc, "#chapterlistload > ul")
		if len(groups) == 0 {
			groups = findAll(doc, "#chapterlistload")
		}
		for i, g := range groups {
			name := "章节"
			if i < len(names) {
				name, _, _ = strings.Cut(content(names[i]), "（")
			}
			links := findAll(g, "a[href]")
			if !asc {
				slices.Reverse(links)
			}
			for _, a := range links {
				href := attr(a, "href")
				if !dmChapter.MatchString(href) {
					continue
				}
				title := cmp.Or(content(find(a, "p.title")), content(a))
				if find(a, ".detail-lock,.view-lock") != nil {
					title = "🔒 " + title
				}
				add(w.relative(href), title, name)
			}
		}
	case "rawkuma":
		for _, a := range slices.Backward(findAll(doc, "#chapter-list a[href]")) {
			title := content(find(a, "span"))
			if num := attr(a.Parent, "data-chapter-number"); title == "" && num != "" {
				title = "Chapter " + num
			}
			add(w.relative(attr(a, "href")), cmp.Or(title, content(a)), "章节")
		}
	case "weebcentral":
		for _, a := range slices.Backward(findAll(doc, "a[href*='/chapters/']")) {
			add(matchGroup(chapterPath, attr(a, "href")), cmp.Or(content(find(a, "span.grow > span")), content(a)), "章节")
		}
	case "godamh":
		mid := attr(find(doc, "#mangachapters"), "data-mid")
		if mid == "" {
			return nil, errFormat
		}
		result, err := w.getJSON(godaEndpoint+"manga/get?mid="+escape(mid)+"&mode=all", nil, nil)
		if err != nil {
			return nil, err
		}
		for _, item := range result.object("data").items("chapters") {
			if cid := item.str("id"); cid != "" {
				add(mid+"@"+cid, cmp.Or(item.object("attributes").str("title"), cid), "章节")
			}
		}
	}
	return chapters, nil
}

func sortChapterQuery(chapters []Chapter, keys ...string) {
	ranks := make(map[string][]int, len(chapters))
	for _, ch := range chapters {
		u, err := url.Parse(ch.ID)
		if err != nil {
			continue
		}
		q := u.Query()
		for _, k := range keys {
			n, err := strconv.Atoi(q.Get(k))
			if err != nil {
				n = math.MaxInt
			}
			ranks[ch.ID] = append(ranks[ch.ID], n)
		}
	}
	slices.SortStableFunc(chapters, func(a, b Chapter) int { return slices.Compare(ranks[a.ID], ranks[b.ID]) })
}
