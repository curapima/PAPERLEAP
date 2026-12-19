package online

import (
	"fmt"
	"io"
	"net/http"
	"strings"
	"testing"
)

func TestHTMLSourcesReadCatalogInOrder(t *testing.T) {
	cases := []struct {
		id, search, chapters, pages string
		book, first, group, image   string
	}{
		{"manhuagui", `<ul id="contList"><li><a class="bcover" href="/comic/x/" title="X"></a></li></ul>`,
			`<h3>单行本</h3><div id="chapter-list-1"><ul><li><a class="status0" href="/c2">2</a></li><li><a class="status0" href="/c1">1</a></li></ul></div>`,
			`SMH.imgData({"path":"/book/","files":["2.jpg","1.jpg"],"sl":{"e":123,"m":"a+b"}});`,
			"/comic/x/", "/c1", "单行本", "https://i.hamreus.com/book/2.jpg?e=123&m=a%2Bb"},
		{"manhuaren", `<ul class="manga-list-2"><li><p class="manga-list-2-title"><a href="/book/?source=1">X</a></p></li></ul>`,
			`<div class="detail-list-select" id="list-2"><a class="chapteritem" href="/m2/">2</a><a class="chapteritem" href="/m1/">1</a></div>`,
			`var newImgs=['https://cdn.test/2.jpg','https://cdn.test/1.jpg'];`,
			"/book/", "/m1/", "单行本", "https://cdn.test/2.jpg"},
		{"weebcentral", `<article class="bg-base-300"><a class="link" href="/series/ABC/x">X</a></article>`,
			`<a href="/chapters/CH2">2</a><a href="/chapters/CH1">1</a>`,
			`<img src="/static/icon.png"><img src="https://cdn.test/3.jpg">`,
			"ABC", "CH1", "章节", "https://cdn.test/3.jpg"},
		{"rawkuma", `[{"id":55,"title":{"rendered":"X &amp; Y"}}]`,
			`<div id="chapter-list"><a href="/b/2/">2</a><a href="/b/1/">1</a></div>`,
			`<section data-image-data="1"><img src="https://cdn.test/1.jpg"></section>`,
			"55", "/b/1/", "章节", "https://cdn.test/1.jpg"},
		{"dongmanmanhua", `<ul><li><a href="/book?title_no=99"><p class="subj">X</p></a></li></ul>`,
			`<li data-href="/v?title_no=99&amp;episode_no=2">2</li><li data-href="/v?title_no=99&amp;episode_no=1">1</li>`,
			`<div id="_imageList"><img data-url="https://cdn.test/1.jpg" src="bg_transparency.png"><img src="bg_transparency.png"></div>`,
			"99", "/v?title_no=99&episode_no=1", "连载", "https://cdn.test/1.jpg"},
		{"mangadex", `{"total":1,"data":[{"id":"A","attributes":{"title":{"zh":"X"}}}]}`,
			`{"total":1,"data":[{"id":"1","attributes":{"pages":3,"chapter":"1","translatedLanguage":"zh"},"relationships":[{"type":"scanlation_group","attributes":{"name":"Group"}}]}]}`,
			`{"baseUrl":"https://node.test","chapter":{"hash":"hash","data":["2.png","1.png"]}}`,
			"A", "1", "zh · Group", "https://node.test/data/hash/2.png"},
		{"mkzhan", `{"code":200,"data":{"count":1,"list":[{"comic_id":"10","title":"X"}]}}`,
			`{"code":200,"data":[{"chapter_id":"1","title":"第一话","is_vip":"0"}]}`,
			`{"code":200,"data":{"page":[{"image":"https://cdn.test/1.jpg"}]}}`,
			"10", "1", "章节", "https://cdn.test/1.jpg"},
	}
	for _, c := range cases {
		t.Run(c.id, func(t *testing.T) {
			responses := []string{c.search, c.chapters, c.pages}
			s := stubSource(t, c.id, func(r *http.Request) *http.Response {
				if len(responses) == 0 {
					t.Fatal("unexpected request", r.URL)
				}
				res := contentResponse(responses[0])
				responses = responses[1:]
				return res
			})
			books, _, err := s.Search(t.Context(), "", 0, 1)
			if err != nil || len(books) != 1 || books[0].ID != c.book {
				t.Fatal(books, err)
			}
			chapters, err := s.Chapters(t.Context(), c.book)
			if err != nil || len(chapters) == 0 || chapters[0].ID != c.first || chapters[0].Group != c.group {
				t.Fatal(chapters, err)
			}
			pages, err := s.Pages(t.Context(), c.book, c.first)
			if err != nil || len(pages) == 0 || pages[0].URL != c.image {
				t.Fatal(pages, err)
			}
		})
	}
}

func TestBaoziRedirectPaginationAndCredentials(t *testing.T) {
	s := stubSource(t, "baozimh", func(r *http.Request) *http.Response {
		switch r.URL.Path {
		case "/search":
			if r.URL.Query().Get("q") != "a&b" {
				t.Fatal(r.URL)
			}
			var html strings.Builder
			for i := range 6 {
				fmt.Fprintf(&html, `<div class='comics-card'><a class='comics-card__poster' href='/comic/%d'></a><span class='comics-card__title'>X</span></div>`, i)
			}
			return contentResponse(html.String())
		case "/comic/2":
			return contentResponse(`<div><span class='section-title'>章节目录</span><div class='comics-chapters'><a href='/read?chapter_slot=1'>2</a><a href='/read?chapter_slot=0'>1</a><a href='/read?chapter_slot=0'>1</a></div></div>`)
		case "/read":
			return movedTo("https://cn.twbzmg.com/book/0_1.html")
		}
		if r.Header.Get("Authorization") != "" {
			t.Fatal("redirect forwarded API credentials")
		}
		if r.URL.Path == "/book/0_1.html" {
			return contentResponse(`<div class='comic-contain'><img src='https://s1.bzcdn.net/1.jpg'><img src='https://cdn.test/2.jpg'></div><a href='0_1_2.html'>下一页</a>`)
		}
		return contentResponse(`<div class='comic-contain'><img src='https://cdn.test/2.jpg'><img src='https://cdn.test/3.jpg'></div><a href='0_2.html'>下一话</a>`)
	})
	if err := s.Configure(Settings{s.Website, "secret"}); err != nil {
		t.Fatal(err)
	}
	list, more, err := s.Search(t.Context(), "a&b", 2, 3)
	if err != nil || !more || len(list) != 3 || list[0].ID != "/comic/2" {
		t.Fatal(list, err)
	}
	chapters, err := s.Chapters(t.Context(), list[0].ID)
	if err != nil || len(chapters) != 2 || chapters[0].Title != "1" {
		t.Fatal(chapters, err)
	}
	pages, err := s.Pages(t.Context(), list[0].ID, chapters[0].ID)
	if err != nil || len(pages) != 3 || pages[0].URL != "https://as-rsa1-usla.baozicdn.com/1.jpg" {
		t.Fatal(pages, err)
	}
}

func TestScriptLiteralsAndDMFamily(t *testing.T) {
	got, err := unpackScript(`eval(function(p,a,c,k,e,d){return p;}('0 1=[\'2.3\'];',4,4,'var|files|one|jpg'.split('|'),0,{}))`)
	if err != nil || got != "var files=['one.jpg'];" {
		t.Fatal(got, err)
	}
	if stringLiteral(`'\u4f60\u597d\/'`) != "你好/" {
		t.Fatal("unicode decoding")
	}
	if _, err = lzString("%%%"); err == nil {
		t.Fatal("invalid dictionary")
	}
	for _, id := range []string{"dm5", "mangabz"} {
		s := stubSource(t, id, func(r *http.Request) *http.Response {
			if strings.HasSuffix(r.URL.Path, ".ashx") {
				return contentResponse(`var pix='https://cdn.test';var pvalue=['/1.jpg','/2.jpg'];pvalue[i]=pix+pvalue[i]+'?key=a';`)
			}
			if r.URL.Path == "/book/" {
				return contentResponse(`<div class='detail-list-title'><a class='order'>正序</a><a class='block'>连载（2）</a></div><div id='chapterlistload'><ul><li><a href='/m1/'>1</a></li><li><a href='/m2/'>2<i class='detail-lock'></i></a></li></ul></div>`)
			}
			prefix := strings.ToUpper(id)
			return contentResponse("var " + prefix + "_IMAGE_COUNT=2;var " + prefix + "_CID=42;var DM5_MID=1;var DM5_VIEWSIGN_DT='date';var DM5_VIEWSIGN='sign';")
		})
		chapters, err := s.Chapters(t.Context(), "/book/")
		if err != nil || len(chapters) != 2 || chapters[0].Group != "连载" || !strings.HasPrefix(chapters[1].Title, "🔒") {
			t.Fatal(chapters, err)
		}
		pages, err := s.Pages(t.Context(), "/book/", "/m1/")
		if err != nil || len(pages) != 2 || pages[0].URL != "https://cdn.test/1.jpg?key=a" {
			t.Fatal(id, pages, err)
		}
	}
}

func TestGodaAndKomiicSearch(t *testing.T) {
	s := stubSource(t, "godamh", func(r *http.Request) *http.Response {
		switch r.URL.Path {
		case "/manga":
			return contentResponse(`<div class='pb-2'><a href='/manga/x'><h3>X</h3></a></div>`)
		case "/manga/x":
			return contentResponse(`<div id='mangachapters' data-mid='42'></div>`)
		case "/api/v2/manga/get":
			return contentResponse(`{"data":{"chapters":[{"id":"1","attributes":{"title":"第一话"}}]}}`)
		default:
			return contentResponse(`{"data":{"info":{"images":{"images":[{"url":"/manga/1.jpg"}]}}}}`)
		}
	})
	list, _, err := s.Search(t.Context(), "", 0, 2)
	if err != nil || len(list) != 1 {
		t.Fatal(list, err)
	}
	chapters, err := s.Chapters(t.Context(), list[0].ID)
	if err != nil || len(chapters) != 1 || chapters[0].ID != "42@1" {
		t.Fatal(chapters, err)
	}
	pages, err := s.Pages(t.Context(), list[0].ID, chapters[0].ID)
	if err != nil || len(pages) != 1 || pages[0].URL != "https://c-nd3-1.6wm.top/manga/1.jpg" {
		t.Fatal(pages, err)
	}
	k := stubSource(t, "komiic-cn", func(r *http.Request) *http.Response {
		body, _ := io.ReadAll(r.Body)
		if !strings.Contains(string(body), "searchComicsAndAuthors") {
			t.Fatal("wrong operation")
		}
		return contentResponse(`{"data":{"searchComicsAndAuthors":{"comics":[{"id":1,"title":"A"},{"id":2,"title":"B"}]}}}`)
	})
	list, more, err := k.Search(t.Context(), "A", 1, 1)
	if err != nil || more || len(list) != 1 || list[0].Title != "B" {
		t.Fatal(list, err)
	}
}
