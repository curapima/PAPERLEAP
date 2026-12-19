package online

import (
	"cmp"
	"encoding/base64"
	"errors"
	"fmt"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"time"
)

func (w webSource) pages(_, id string) ([]Page, error) {
	path := w.relative(id)
	switch w.ID {
	case "baozimh":
		return w.baoziPages(id)
	case "godamh":
		return w.godaPages(id)
	case "weebcentral":
		path = "chapters/" + escape(id) + "/images?is_prev=False&current_page=1&reading_style=long_strip"
	}
	if path == "" {
		return nil, errFormat
	}
	doc, res, err := w.document(path, nil)
	if err != nil {
		return nil, err
	}
	ref := res.uri.String()
	var urls []string
	switch w.ID {
	case "manhuagui":
		script, err := unpackScript(string(res.data))
		if err != nil {
			return nil, err
		}
		_, after, ok := strings.Cut(script, "SMH.imgData")
		pos := strings.IndexByte(after, '{')
		var data obj
		if !ok || pos < 0 || parseJSON([]byte(after[pos:]), &data) != nil {
			return nil, errFormat
		}
		sl := data.object("sl")
		if sl == nil {
			return nil, errFormat
		}
		for _, file := range data.strings("files") {
			urls = append(urls, "https://i.hamreus.com"+data.str("path")+file+"?e="+escape(sl.str("e"))+"&m="+escape(sl.str("m")))
		}
		ref = w.Website
	case "manhuaren":
		script, err := unpackScript(string(res.data))
		if err != nil {
			return nil, err
		}
		urls = scriptArray(script, "newImgs")
	case "dm5", "mangabz":
		for _, img := range findAll(doc, "#barChapter > img.load-src") {
			if u := absolute(w.APIBaseURL, attr(img, "data-src")); u != "" {
				urls = append(urls, u)
			}
		}
		if len(urls) == 0 {
			return w.dmPages(path, string(res.data), ref)
		}
	case "weebcentral":
		ref = w.Website + "chapters/" + escape(id)
		for _, img := range findAll(doc, "img[src]") {
			if u := attr(img, "src"); u != "" && !strings.Contains(u, "/static/") {
				urls = append(urls, absolute(w.APIBaseURL, u))
			}
		}
	case "dongmanmanhua":
		for _, img := range findAll(doc, "#_imageList img") {
			u := cmp.Or(attr(img, "data-url"), attr(img, "src"))
			if u != "" && !strings.Contains(u, "bg_transparency") {
				urls = append(urls, absolute(ref, u))
			}
		}
	case "rawkuma":
		for _, img := range findAll(doc, "[data-image-data] img") {
			if u := cmp.Or(attr(img, "src"), attr(img, "data-src")); u != "" {
				urls = append(urls, absolute(w.APIBaseURL, u))
			}
		}
	}
	return pageList(urls, ref), nil
}

var baoziPart = regexp.MustCompile(`(/\d+_\d+)_\d+\.html$`)

func (w webSource) baoziPages(id string) ([]Page, error) {
	var urls []string
	seen := map[string]bool{}
	visited := map[string]bool{}
	next := absolute(w.APIBaseURL, id)
	for range 100 {
		if visited[next] {
			return nil, errors.New("包子漫画章节分页循环")
		}
		visited[next] = true
		doc, res, err := w.document(next, nil)
		if err != nil {
			return nil, err
		}
		ref := res.uri.String()
		for _, img := range findAll(doc, ".comic-contain amp-img,.comic-contain img,.comic-article img,.chapter-img img,.chapter-img amp-img") {
			path := cmp.Or(attr(img, "data-src"), attr(img, "src"))
			if path == "" || strings.Contains(path, "/cover/") || strings.Contains(path, "loading.gif") {
				continue
			}
			u, err := webURL(absolute(ref, path))
			if err != nil {
				return nil, err
			}
			if u.Hostname() == "s1.bzcdn.net" || u.Hostname() == "s1.baozicdn.com" {
				u.Host = "as-rsa1-usla.baozicdn.com"
			}
			if !seen[u.String()] {
				seen[u.String()] = true
				urls = append(urls, u.String())
			}
		}
		next = ""
		for _, link := range findAll(doc, "a[href]") {
			if label := content(link); label != "下一页" && label != "下一頁" {
				continue
			}
			dest, err := webURL(absolute(ref, attr(link, "href")))
			stem := func(path string) string { return baoziPart.ReplaceAllString(path, "$1.html") }
			if err != nil || !sameOrigin(res.uri, dest) || stem(dest.Path) != stem(res.uri.Path) {
				return nil, errors.New("无法确认是否为本章下一页")
			}
			next = dest.String()
			break
		}
		if next == "" {
			return pageList(urls, ref), nil
		}
	}
	return nil, errFormat
}

func (w webSource) godaPages(id string) ([]Page, error) {
	book, ch, ok := strings.Cut(id, "@")
	if !ok || book == "" || ch == "" {
		return nil, errFormat
	}
	data, err := w.getJSON(godaEndpoint+"chapter/getinfo?m="+escape(book)+"&c="+escape(ch), nil, nil)
	if err != nil {
		return nil, err
	}
	images := data.object("data").object("info").object("images")
	items := images.items("images")
	if encoded := images.str("images"); encoded != "" {
		decoded, err := godaData(encoded)
		if err != nil || parseJSON(decoded, &items) != nil {
			return nil, errFormat
		}
	}
	var urls []string
	for _, item := range items {
		if path := item.str("url"); path != "" {
			urls = append(urls, absolute("https://c-nd3-1.6wm.top", path))
		}
	}
	return pageList(urls, w.Website), nil
}

func godaData(input string) ([]byte, error) {
	if len(input) <= 10 || !strings.HasPrefix(input, "J7r") || !strings.HasSuffix(input, "nQ") {
		return nil, errFormat
	}
	body := input[3 : len(input)-2]
	n := len(body) - 5
	a := n / 3
	b := (n - a) / 2
	split := len(body) - a
	if body[b:b+2] != "kD" || body[split-3:split] != "W4s" {
		return nil, errFormat
	}
	raw := []byte(body[split:] + body[:b] + body[b+2:split-3])
	for i := 7; i < len(raw); i += 14 {
		slices.Reverse(raw[i:min(i+7, len(raw))])
	}
	enc := base64.NewEncoding("_-9876543210abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ").WithPadding(base64.NoPadding)
	return enc.DecodeString(string(raw))
}

func (w webSource) dmPages(path, text, ref string) ([]Page, error) {
	prefix := "DM5"
	if w.ID == "mangabz" {
		prefix = "MANGABZ"
	}
	count, err := strconv.Atoi(variable(text, prefix+"_IMAGE_COUNT"))
	cid := escape(variable(text, prefix+"_CID"))
	if err != nil || count <= 0 || count > 2000 || cid == "" {
		return nil, errors.New("章节页数无效或需要购买权限")
	}
	var urls []string
	for len(urls) < count {
		if len(urls) > 0 {
			if err = pause(w.ctx, 220*time.Millisecond); err != nil {
				return nil, err
			}
		}
		page := len(urls) + 1
		endpoint := fmt.Sprintf("chapterimage.ashx?cid=%s&page=%d", cid, page)
		if w.ID == "dm5" {
			endpoint = fmt.Sprintf("chapterfun.ashx?cid=%s&page=%d&key=&language=1&gtk=6&_cid=%s&_mid=%s&_dt=%s&_sign=%s",
				cid, page, cid, escape(variable(text, "DM5_MID")), escape(variable(text, "DM5_VIEWSIGN_DT")), escape(variable(text, "DM5_VIEWSIGN")))
		}
		res, err := w.request(strings.TrimRight(path, "/")+"/"+endpoint, map[string]string{"Referer": ref}, nil, nil)
		if err != nil {
			return nil, err
		}
		script, err := unpackScript(string(res.data))
		if err != nil {
			return nil, err
		}
		host := variable(script, "pix")
		files := scriptArray(script, "pvalue")
		suffix := stringLiteral(matchGroup(dmSuffix, script))
		if len(files) == 0 {
			return nil, errors.New("未返回图片，章节可能需要登录或购买")
		}
		for _, file := range files {
			if len(urls) == count {
				break
			}
			switch {
			case strings.HasPrefix(file, "https://"), strings.HasPrefix(file, "http://"):
			case strings.HasPrefix(file, "//"):
				file = "https:" + file
			default:
				file = host + file + suffix
			}
			urls = append(urls, file)
		}
	}
	return pageList(urls, ref), nil
}
