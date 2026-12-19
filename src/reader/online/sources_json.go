package online

import (
	"bytes"
	"cmp"
	"encoding/json"
	"errors"
	"fmt"
	"math"
	"slices"
	"strconv"
	"strings"
)

// API identifiers are sometimes numbers and sometimes strings. UseNumber keeps
// the original decimal representation, including values beyond float64.
type obj map[string]any

func parseJSON(data []byte, dest any) error {
	dec := json.NewDecoder(bytes.NewReader(data))
	dec.UseNumber()
	if err := dec.Decode(dest); err != nil {
		return errFormat
	}
	return nil
}

func (o obj) str(k string) string {
	switch v := o[k].(type) {
	case string:
		return v
	case json.Number:
		return v.String()
	}
	return ""
}
func (o obj) num(k string, def int) int {
	n, err := strconv.Atoi(o.str(k))
	if err != nil {
		return def
	}
	return n
}
func (o obj) object(k string) obj {
	v, _ := o[k].(map[string]any)
	return v
}
func (o obj) items(k string) []obj {
	a, _ := o[k].([]any)
	if a == nil {
		return nil
	}
	result := make([]obj, 0, len(a))
	for _, item := range a {
		if v, ok := item.(map[string]any); ok {
			result = append(result, v)
		}
	}
	return result
}
func (o obj) strings(k string) []string {
	a, _ := o[k].([]any)
	var result []string
	for _, v := range a {
		if s, ok := v.(string); ok {
			result = append(result, s)
		}
	}
	return result
}

func (c connection) getJSON(path string, headers map[string]string, body []byte) (obj, error) {
	res, err := c.request(path, headers, body, nil)
	if err != nil {
		return nil, err
	}
	var result obj
	if parseJSON(res.data, &result) != nil || result == nil {
		return nil, errFormat
	}
	return result, nil
}

func comicsFrom(list []obj, id, title, cover string) []Comic {
	result := make([]Comic, 0, len(list))
	for _, item := range list {
		result = append(result, Comic{item.str(id), cmp.Or(item.str(title), item.str("name")), item.str(cover)})
	}
	return result
}

type komiic struct{ connection }

func (k komiic) query(op, query string, vars obj) (obj, error) {
	body, err := json.Marshal(obj{"operationName": op, "query": query, "variables": vars})
	if err != nil {
		return nil, err
	}
	doc, err := k.getJSON("api/query", nil, body)
	if err != nil {
		return nil, err
	}
	if list := doc.items("errors"); len(list) > 0 {
		return nil, fmt.Errorf("Komiic：%s", list[0].str("message"))
	}
	data := doc.object("data")
	if data == nil {
		return nil, errFormat
	}
	return data, nil
}

func (k komiic) search(q string, offset, limit int) ([]Comic, bool, error) {
	if q == "" {
		data, err := k.query("hotComics", "query hotComics($pagination: Pagination!) { hotComics(pagination: $pagination) { id title imageUrl } }",
			obj{"pagination": obj{"offset": offset, "limit": limit, "orderBy": "MONTH_VIEWS", "asc": false}})
		if err != nil {
			return nil, false, err
		}
		list := comicsFrom(data.items("hotComics"), "id", "title", "imageUrl")
		return list, len(list) == limit, nil
	}
	data, err := k.query("searchComicAndAuthorQuery", "query searchComicAndAuthorQuery($keyword: String!) { searchComicsAndAuthors(keyword: $keyword) { comics { id title imageUrl } } }", obj{"keyword": q})
	if err != nil {
		return nil, false, err
	}
	list := data.object("searchComicsAndAuthors").items("comics")
	return comicsFrom(list[min(len(list), offset):min(len(list), offset+limit)], "id", "title", "imageUrl"), len(list) > offset+limit, nil
}

func (k komiic) chapters(id string) ([]Chapter, error) {
	data, err := k.query("chapterByComicId", "query chapterByComicId($comicId: ID!) { chaptersByComicId(comicId: $comicId) { id serial type } }", obj{"comicId": id})
	if err != nil {
		return nil, err
	}
	list := data.items("chaptersByComicId")
	rank := func(o obj) int {
		if o.str("type") == "chapter" {
			return 0
		}
		return 1
	}
	serial := func(o obj) float64 {
		n, err := strconv.ParseFloat(o.str("serial"), 64)
		if err != nil {
			return math.Inf(1)
		}
		return n
	}
	slices.SortStableFunc(list, func(a, b obj) int {
		return cmp.Or(cmp.Compare(rank(a), rank(b)), cmp.Compare(serial(a), serial(b)), cmp.Compare(a.str("serial"), b.str("serial")))
	})
	chapters := make([]Chapter, 0, len(list))
	for _, v := range list {
		unit := "话"
		if v.str("type") == "book" {
			unit = "卷"
		}
		chapters = append(chapters, Chapter{v.str("id"), "第 " + v.str("serial") + " " + unit, v.str("type")})
	}
	return chapters, nil
}
func (k komiic) pages(comic, id string) ([]Page, error) {
	data, err := k.query("imagesByChapterId", "query imagesByChapterId($chapterId: ID!) { imagesByChapterId(chapterId: $chapterId) { id kid width height } }", obj{"chapterId": id})
	if err != nil {
		return nil, err
	}
	headers := map[string]string{"Referer": k.Website + "comic/" + escape(comic) + "/chapter/" + escape(id)}
	if k.Authorization != "" {
		headers["Cookie"] = tokenCookie + k.Authorization
	}
	var pages []Page
	for _, v := range data.items("imagesByChapterId") {
		if v.str("kid") == "" {
			return nil, errFormat
		}
		pages = append(pages, Page{ID: v.str("id"), URL: k.Website + "api/image/" + escape(v.str("kid")), Width: v.num("width", 0), Height: v.num("height", 0), Headers: headers})
	}
	return pages, nil
}

type copyManga struct{ connection }

func (c copyManga) query(path string) (obj, error) {
	root, err := c.getJSON(path, map[string]string{"version": "2024.04.28", "webp": "1", "platform": "3", "X-Requested-With": "com.manga2020.app", "Accept": "application/json"}, nil)
	if err != nil {
		return nil, err
	}
	if root.num("code", 0) != 200 {
		return nil, fmt.Errorf("拷贝漫画请求失败（%s），请检查源设置及阅读权限", root.str("code"))
	}
	if root.object("results") == nil {
		return nil, errFormat
	}
	return root.object("results"), nil
}
func (c copyManga) search(q string, offset, limit int) ([]Comic, bool, error) {
	path := "comics?ordering=-popular&free_type=1"
	if q != "" {
		path = "search/comic?q=" + escape(q)
	}
	result, err := c.query(fmt.Sprintf("%s&limit=%d&offset=%d&platform=3", path, limit, offset))
	if err != nil {
		return nil, false, err
	}
	if result.items("list") == nil {
		return nil, false, errFormat
	}
	list := comicsFrom(result.items("list"), "path_word", "name", "cover")
	total := result.num("total", -1)
	return list, len(list) > 0 && (total >= 0 && offset+len(list) < total || total < 0 && len(list) == limit), nil
}
func (c copyManga) chapters(id string) ([]Chapter, error) {
	data, err := c.query("comic2/" + escape(id) + "?format=json&platform=3")
	if err != nil {
		return nil, err
	}
	groups := data.object("groups")
	keys := make([]string, 0, len(groups))
	for key := range groups {
		keys = append(keys, key)
	}
	slices.Sort(keys)
	if i := slices.Index(keys, "default"); i > 0 {
		copy(keys[1:i+1], keys[:i])
		keys[0] = "default"
	}
	var chapters []Chapter
	for _, key := range keys {
		group := groups.object(key)
		groupID := cmp.Or(group.str("path_word"), key)
		name := cmp.Or(group.str("name"), groupID)
		if groupID == "default" {
			name = "连载章节"
		}
		seen := map[string]bool{}
		var entries []obj
		for offset := 0; ; {
			if offset > 100000 {
				return nil, errFormat
			}
			page, err := c.query(fmt.Sprintf("comic/%s/group/%s/chapters?limit=500&offset=%d&_update=true&format=json&platform=3", escape(id), escape(groupID), offset))
			if err != nil {
				return nil, err
			}
			items := page.items("list")
			total := page.num("total", -1)
			if items == nil {
				return nil, errFormat
			}
			if len(items) == 0 {
				if total > offset {
					return nil, errors.New("拷贝漫画章节分页提前结束，请重试")
				}
				break
			}
			before := len(seen)
			for _, item := range items {
				cid := item.str("uuid")
				if cid == "" {
					return nil, errFormat
				}
				if !seen[cid] {
					entries = append(entries, item)
					seen[cid] = true
				}
			}
			if len(seen) == before {
				return nil, errors.New("拷贝漫画重复返回同一页目录，请重试")
			}
			offset += len(items)
			if total >= 0 && offset >= total || total < 0 && len(items) < page.num("limit", 500) {
				break
			}
		}
		sortObjects(entries, "ordered")
		for _, item := range entries {
			chapters = append(chapters, Chapter{item.str("uuid"), item.str("name"), name})
		}
	}
	return chapters, nil
}
func sortObjects(entries []obj, key string) {
	slices.SortStableFunc(entries, func(a, b obj) int { return cmp.Compare(a.num(key, math.MaxInt), b.num(key, math.MaxInt)) })
}

func (c copyManga) pages(comic, id string) ([]Page, error) {
	path := "comic/" + escape(comic) + "/chapter/" + escape(id)
	result, err := c.query(path + "?format=json&platform=3")
	if err != nil {
		return nil, err
	}
	var urls []string
	for _, item := range result.object("chapter").items("contents") {
		urls = append(urls, item.str("url"))
	}
	return jsonPages(urls, c.Website+path), nil
}
func jsonPages(urls []string, ref string) []Page {
	pages := pageList(urls, ref)
	if len(pages) > 0 {
		delete(pages[0].Headers, "User-Agent")
	}
	return pages
}

type zai struct{ connection }

func (z zai) query(path string) (obj, error) {
	sep := "?"
	if strings.Contains(path, "?") {
		sep = "&"
	}
	root, err := z.getJSON(path+sep+"_v=15", map[string]string{"Accept": "application/json"}, nil)
	if err != nil {
		return nil, err
	}
	if root.num("errno", -1) != 0 {
		return nil, fmt.Errorf("再漫画请求失败（%s），请检查登录信息或稍后重试", root.str("errno"))
	}
	return root.object("data"), nil
}
func (z zai) search(q string, offset, limit int) ([]Comic, bool, error) {
	path, listKey, totalKey := "comic/filter/list?sortType=2", "comicList", "totalNum"
	if q != "" {
		path, listKey, totalKey = "search/index?source=0&keyword="+escape(q), "list", "total"
	}
	var comics []Comic
	more := false
	for len(comics) < limit {
		data, err := z.query(fmt.Sprintf("%s&page=%d&size=%d", path, offset/limit+1, limit))
		if err != nil {
			return nil, false, err
		}
		list := data.items(listKey)
		if list == nil {
			return nil, false, errFormat
		}
		skip := offset % limit
		if skip >= len(list) {
			return comics, false, nil
		}
		take := min(limit-len(comics), len(list)-skip)
		comics = append(comics, comicsFrom(list[skip:skip+take], "id", "title", "cover")...)
		offset += take
		total := data.num(totalKey, -1)
		more = total >= 0 && offset < total || total < 0 && (skip+take < len(list) || len(list) == limit)
		if !more {
			break
		}
	}
	return comics, more, nil
}
func (z zai) chapters(id string) ([]Chapter, error) {
	root, err := z.query("comic/detail/" + escape(id))
	if err != nil {
		return nil, err
	}
	var chapters []Chapter
	for _, g := range root.object("data").items("chapters") {
		entries := g.items("data")
		slices.Reverse(entries)
		sortObjects(entries, "chapter_order")
		seen := map[string]bool{}
		for _, c := range entries {
			id := c.str("chapter_id")
			if !seen[id] {
				chapters = append(chapters, Chapter{id, c.str("chapter_title"), cmp.Or(g.str("title"), "连载章节")})
				seen[id] = true
			}
		}
	}
	return chapters, nil
}

func (z zai) pages(comic, id string) ([]Page, error) {
	root, err := z.query("comic/chapter/" + escape(comic) + "/" + escape(id))
	if err != nil {
		return nil, err
	}
	data := root.object("data")
	if data["canRead"] == false {
		return nil, errors.New("再漫画：没有本章阅读权限，请确认登录信息或购买状态")
	}
	return jsonPages(data.strings("page_url"), z.Website), nil
}
