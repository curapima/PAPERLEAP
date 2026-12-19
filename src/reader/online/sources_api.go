package online

import (
	"cmp"
	"errors"
	"fmt"
	"strings"
)

type dex struct{ connection }

func (d dex) get(path string) (obj, error) {
	return d.getJSON(path, map[string]string{"User-Agent": "PAPERLEAP/0.3 (+https://github.com/paperleap)"}, nil)
}

func (d dex) search(q string, offset, limit int) ([]Comic, bool, error) {
	path := fmt.Sprintf("manga?limit=%d&offset=%d&includes[]=cover_art&contentRating[]=safe&contentRating[]=suggestive&order[followedCount]=desc", limit, offset)
	if q != "" {
		path += "&title=" + escape(q)
	}
	data, err := d.get(path)
	if err != nil {
		return nil, false, err
	}
	if data.items("data") == nil {
		return nil, false, errFormat
	}
	var comics []Comic
	for _, v := range data.items("data") {
		id := v.str("id")
		names := v.object("attributes").object("title")
		title := cmp.Or(names.str("zh"), names.str("zh-hk"), names.str("en"), names.str("ja-ro"))
		if title == "" {
			for k := range names {
				title = names.str(k)
				if title != "" {
					break
				}
			}
		}
		var cover string
		for _, r := range v.items("relationships") {
			if r.str("type") == "cover_art" {
				if file := r.object("attributes").str("fileName"); file != "" {
					cover = "https://uploads.mangadex.org/covers/" + escape(id) + "/" + escape(file) + ".256.jpg"
				}
				break
			}
		}
		comics = append(comics, Comic{id, title, cover})
	}
	return comics, offset+len(comics) < data.num("total", 0), nil
}
func (d dex) chapters(id string) ([]Chapter, error) {
	var chapters []Chapter
	for offset := 0; offset < 10000; offset += 500 {
		result, err := d.get(fmt.Sprintf("manga/%s/feed?limit=500&offset=%d&includes[]=scanlation_group&order[volume]=asc&order[chapter]=asc&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic", escape(id), offset))
		if err != nil {
			return nil, err
		}
		items := result.items("data")
		for _, v := range items {
			attrs := v.object("attributes")
			if attrs.num("pages", 0) == 0 || attrs.str("externalUrl") != "" {
				continue
			}
			var groups []string
			for _, r := range v.items("relationships") {
				if r.str("type") == "scanlation_group" {
					if name := r.object("attributes").str("name"); name != "" {
						groups = append(groups, name)
					}
				}
			}
			title := strings.TrimSpace(attrs.str("chapter") + " " + attrs.str("title"))
			group := attrs.str("translatedLanguage") + " · " + cmp.Or(strings.Join(groups, " / "), "未署名")
			chapters = append(chapters, Chapter{v.str("id"), cmp.Or(title, "未命名章节"), group})
		}
		if len(items) == 0 || offset+len(items) >= result.num("total", 0) {
			return chapters, nil
		}
	}
	return nil, errors.New("MangaDex 目录超过接口分页上限，请在原站按语言筛选")
}
func (d dex) pages(_, id string) ([]Page, error) {
	data, err := d.get("at-home/server/" + escape(id))
	if err != nil {
		return nil, err
	}
	chapter := data.object("chapter")
	prefix := strings.TrimRight(data.str("baseUrl"), "/") + "/data/" + chapter.str("hash") + "/"
	urls := chapter.strings("data")
	for i := range urls {
		urls[i] = prefix + urls[i]
	}
	return pageList(urls, d.Website), nil
}

type mkzhan struct{ connection }

func (m mkzhan) search(q string, offset, limit int) ([]Comic, bool, error) {
	return sliceComics(offset, limit, func(page int) ([]Comic, bool, error) {
		path := fmt.Sprintf("search/filter/?page_num=%d&page_size=24&order=1", page)
		if q != "" {
			path = fmt.Sprintf("search/keyword/?keyword=%s&page_num=%d&page_size=24", escape(q), page)
		}
		root, err := m.getJSON(path, nil, nil)
		if err != nil {
			return nil, false, err
		}
		if q != "" && root.str("code") == "199" {
			return nil, false, nil
		}
		if root.str("code") != "200" {
			return nil, false, fmt.Errorf("漫客栈请求失败（%s）", root.str("message"))
		}
		data := root.object("data")
		list := comicsFrom(data.items("list"), "comic_id", "title", "cover")
		total := data.num("count", -1)
		return list, page*24 < total || total < 0 && len(list) >= 24, nil
	})
}
func (m mkzhan) chapters(id string) ([]Chapter, error) {
	root, err := m.getJSON("chapter/v1/?comic_id="+escape(id), nil, nil)
	if err != nil {
		return nil, err
	}
	if root.str("code") != "200" {
		return nil, fmt.Errorf("漫客栈无法读取目录（%s）", root.str("message"))
	}
	var list []Chapter
	for _, v := range root.items("data") {
		title := cmp.Or(v.str("title"), v.str("chapter_id"))
		if v.str("is_vip") == "1" {
			title = "🔒 " + title
		}
		list = append(list, Chapter{v.str("chapter_id"), title, "章节"})
	}
	return list, nil
}
func (m mkzhan) pages(comic, id string) ([]Page, error) {
	root, err := m.getJSON("chapter/content/v1/?comic_id="+escape(comic)+"&chapter_id="+escape(id)+"&format=1&quality=1&sign=&type=1&uid=", nil, nil)
	if err != nil {
		return nil, err
	}
	if root.str("code") != "200" {
		return nil, fmt.Errorf("漫客栈无法读取本章（%s），付费或会员章节请前往原站阅读", root.str("message"))
	}
	var urls []string
	for _, v := range root.object("data").items("page") {
		if u := v.str("image"); u != "" {
			urls = append(urls, u)
		}
	}
	return pageList(urls, m.Website), nil
}
