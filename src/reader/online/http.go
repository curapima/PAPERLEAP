package online

import (
	"bytes"
	"context"
	"crypto/tls"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"time"
)

const userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/139.0.0.0 Safari/537.36"
const maxDocument = 8 << 20
const maxImage = 32 << 20

func sourceClient() *http.Client {
	tr := http.DefaultTransport.(*http.Transport).Clone()
	tr.MaxConnsPerHost = 16
	tr.MaxIdleConnsPerHost = 8
	tr.DialContext = (&net.Dialer{Timeout: 15 * time.Second, KeepAlive: 30 * time.Second}).DialContext
	tr.Proxy = sourceProxy()
	return &http.Client{
		Transport: tr, Timeout: 25 * time.Second,
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
	}
}

func webURL(raw string) (*url.URL, error) {
	u, err := url.Parse(raw)
	if err != nil || (u.Scheme != "http" && u.Scheme != "https") || u.Hostname() == "" || u.User != nil {
		return nil, errors.New("图源地址无效")
	}
	return u, nil
}

func absolute(base, path string) string {
	if path == "" {
		return ""
	}
	u, err := webURL(base)
	if err != nil {
		return ""
	}
	dest, err := u.Parse(path)
	if err != nil {
		return ""
	}
	return dest.String()
}

func sameOrigin(a, b *url.URL) bool {
	return a.Scheme == b.Scheme && strings.EqualFold(a.Host, b.Host)
}

func (c connection) allowedSite(base, u *url.URL) bool {
	if sameOrigin(base, u) {
		return true
	}
	if u.Scheme != "https" {
		return false
	}
	var sites []string
	switch c.ID {
	case "baozimh":
		sites = []string{"baozimh.com", "twmanga.com", "twbzmg.com", "czmanga.com", "webmota.com", "kukuc.co", "dinnerku.com"}
	case "dongmanmanhua":
		sites = []string{"dongmanmanhua.cn"}
	case "godamh":
		sites = []string{"godamh.com", "g-mh.org", "baozimh.org", "v2.apikk.top"}
	}
	host := strings.ToLower(u.Hostname())
	for _, site := range sites {
		if host == site || strings.HasSuffix(host, "."+site) {
			return true
		}
	}
	return false
}

func (s *Source) cooldownUntil(host string) time.Time {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.cooldown[host]
}

func (s *Source) status(res *http.Response, host string) error {
	status := res.StatusCode
	switch status {
	case 401, 403:
		return fmt.Errorf("%s 拒绝访问，请确认登录信息和阅读权限（HTTP %d）", s.Name, status)
	case 402:
		if s.Account && (host == "komiic.com" || host == "komiic.cc") {
			return errors.New("Komiic 图片额度已用完，请在源设置查询重置时间")
		}
	case 429:
		header := res.Header.Get("Retry-After")
		until, err := http.ParseTime(header)
		if err != nil {
			sec, err := strconv.Atoi(header)
			if err != nil || sec < 0 || sec > 31_536_000 {
				sec = 60
			}
			until = time.Now().Add(time.Duration(sec) * time.Second)
		}
		s.mu.Lock()
		if until.After(s.cooldown[host]) {
			s.cooldown[host] = until
		}
		s.mu.Unlock()
		return fmt.Errorf("%s 请求过于频繁（HTTP 429），请在 %s 后重试", s.Name, until.Local().Format("15:04:05"))
	}
	if status < 200 || status >= 300 {
		return fmt.Errorf("%s 请求失败（HTTP %d）", s.Name, status)
	}
	return nil
}

func pause(ctx context.Context, d time.Duration) error {
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-time.After(d):
		return nil
	}
}

type response struct {
	data    []byte
	uri     *url.URL
	cookies []*http.Cookie
}

func (c connection) request(path string, headers map[string]string, body []byte, image *Page) (response, error) {
	raw := path
	root := c.APIBaseURL
	if c.External {
		root = c.Website
	}
	origin, err := webURL(root)
	if err != nil {
		return response{}, err
	}
	if image == nil {
		raw = absolute(c.APIBaseURL, path)
	}
	start, err := webURL(raw)
	if err != nil {
		return response{}, err
	}
	attempts := 1
	if image != nil || (c.Account && path == "api/query") {
		attempts = 3
	}
	for i := 0; i < attempts; i++ {
		if i > 0 {
			if err = pause(c.ctx, time.Duration(i)*500*time.Millisecond); err != nil {
				return response{}, err
			}
		}
		if until := c.cooldownUntil(start.Host); until.After(time.Now()) {
			return response{}, fmt.Errorf("已限流，请在 %s 后重试（HTTP 429）", until.Local().Format("15:04:05"))
		}
		var result response
		var retry bool
		result, retry, err = c.attempt(start, origin, headers, body, image)
		if c.ctx.Err() != nil {
			return response{}, c.ctx.Err()
		}
		if !retry {
			return result, err
		}
	}
	return response{}, err
}

func (c connection) attempt(start, origin *url.URL, headers map[string]string, body []byte, image *Page) (response, bool, error) {
	u := start
	method := "GET"
	if body != nil {
		method = "POST"
	}
	for redirects := 0; redirects <= 4; redirects++ {
		if image == nil && !c.allowedSite(origin, u) {
			return response{}, false, fmt.Errorf("%s 返回了其他站点的链接，请检查源地址", c.Name)
		}
		req, err := http.NewRequestWithContext(c.ctx, method, u.String(), bytes.NewReader(body))
		if err != nil {
			return response{}, false, errFormat
		}
		req.Header.Set("User-Agent", userAgent)
		req.Header.Set("Accept-Language", "zh-TW,zh;q=0.9,en;q=0.5")
		if body != nil {
			req.Header.Set("Content-Type", "application/json")
		}
		if image == nil {
			req.Header.Set("Referer", c.Website)
			if c.Authorization != "" && sameOrigin(origin, u) {
				if c.Account {
					req.Header.Set("Cookie", tokenCookie+c.Authorization)
				} else {
					req.Header.Set("Authorization", c.Authorization)
				}
			}
		}
		for k, v := range headers {
			switch strings.ToLower(k) {
			case "cookie", "authorization":
				if !sameOrigin(u, start) || !sameOrigin(u, origin) {
					continue
				}
				if c.Account && !strings.HasPrefix(u.Path, "/api/image/") {
					continue
				}
			}
			req.Header.Set(k, v)
		}
		res, err := c.client.Do(req)
		if err != nil {
			var verify *tls.CertificateVerificationError
			if errors.As(err, &verify) {
				return response{}, false, fmt.Errorf("与%s的安全连接验证失败，请检查系统时间和代理设置", c.Name)
			}
			return response{}, true, fmt.Errorf("无法连接%s，请检查网络或代理", c.Name)
		}
		if res.StatusCode >= 300 && res.StatusCode < 400 {
			res.Body.Close()
			next, err := res.Location()
			if err != nil || next.User != nil || (next.Scheme != "https" && next.Scheme != "http") || body != nil {
				return response{}, false, fmt.Errorf("%s 接口地址已跳转，请检查源设置", c.Name)
			}
			u = next
			continue
		}
		defer res.Body.Close()
		if err = c.status(res, start.Host); err != nil {
			return response{}, res.StatusCode >= 500, err
		}
		limit := int64(maxDocument)
		if image != nil {
			limit = maxImage
			kind, _, _ := strings.Cut(strings.ToLower(res.Header.Get("Content-Type")), ";")
			if image.Encryption == nil && kind != "" && kind != "application/octet-stream" && !strings.HasPrefix(kind, "image/") {
				return response{}, false, errors.New("漫画源返回了非图片内容，请在原站确认访问状态")
			}
		}
		if res.ContentLength > limit {
			return response{}, false, errors.New("响应内容超过大小限制")
		}
		data, err := io.ReadAll(io.LimitReader(res.Body, limit+1))
		if err != nil {
			return response{}, true, errors.New("网络读取失败，请重试")
		}
		if int64(len(data)) > limit {
			return response{}, false, errors.New("响应内容超过大小限制")
		}
		if image == nil && (bytes.Contains(data, []byte("cf-chl-")) || bytes.Contains(data, []byte("<title>Just a moment"))) {
			return response{}, false, errors.New("原站要求浏览器验证，请访问原站或切换线路")
		}
		return response{data, u, res.Cookies()}, false, nil
	}
	return response{}, false, errors.New("图源重定向次数过多")
}

func (s *Source) Image(ctx context.Context, page Page) ([]byte, error) {
	c := connection{s, s.Settings(), ctx}
	res, err := c.request(page.URL, page.Headers, nil, &page)
	if err != nil {
		return nil, err
	}
	if len(res.data) == 0 {
		return nil, errors.New("漫画源返回了空图片")
	}
	if page.Encryption != nil {
		return decodeCCC(res.data, page.Encryption)
	}
	return res.data, nil
}
