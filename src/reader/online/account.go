package online

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net/http/cookiejar"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"unicode"

	"golang.org/x/net/publicsuffix"
)

const tokenCookie = "komiic-access-token="

var validToken = regexp.MustCompile(`^[A-Za-z0-9._-]*$`)

func (s *Source) Settings() Settings {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.settings
}

func (s *Source) normalize(cfg Settings) (Settings, error) {
	base, err := webURL(strings.TrimSpace(cfg.APIBaseURL))
	if err != nil || base.Scheme != "https" || base.RawQuery != "" || base.ForceQuery || base.Fragment != "" {
		return Settings{}, errors.New("接口必须使用 HTTPS，不可包含账号、查询参数或锚点")
	}
	base.Host = strings.ToLower(base.Host)
	cfg.APIBaseURL = strings.TrimRight(base.String(), "/") + "/"
	if strings.IndexFunc(cfg.Authorization, unicode.IsControl) >= 0 {
		return Settings{}, errors.New("令牌不能包含换行或控制字符")
	}
	auth := strings.TrimSpace(cfg.Authorization)
	if s.Account {
		if cfg.APIBaseURL != s.Website {
			return Settings{}, errors.New("Komiic 登录仅支持原站地址，请在图源中选择对应地区")
		}
		auth = strings.TrimPrefix(auth, tokenCookie)
		if !validToken.MatchString(auth) {
			return Settings{}, errors.New("请只填写 komiic-access-token 的值")
		}
	} else if auth != "" && !strings.Contains(auth, " ") {
		auth = s.Scheme + " " + auth
	}
	cfg.Authorization = auth
	return cfg, nil
}

func (s *Source) settingsPath() string {
	return filepath.Join(s.root, "source-settings", hashText(s.ID)+".settings")
}
func (s *Source) loadSettings() error {
	blob, err := os.ReadFile(s.settingsPath())
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return err
	}
	plain, err := Unprotect(blob, []byte(s.ID))
	defer clear(plain)
	var cfg Settings
	if err != nil || json.Unmarshal(plain, &cfg) != nil {
		return errors.New("源设置无法读取，请重新填写")
	}
	cfg, err = s.normalize(cfg)
	if err == nil {
		s.settings = cfg
	}
	return err
}
func (s *Source) Configure(cfg Settings) error {
	if s.External {
		return errors.New("外部程序自行管理图源设置")
	}
	cfg, err := s.normalize(cfg)
	if err != nil {
		return err
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.root != "" {
		plain, err := json.Marshal(cfg)
		if err != nil {
			return err
		}
		encrypted, err := Protect(plain, []byte(s.ID))
		clear(plain)
		if err != nil {
			return err
		}
		if err = writeAtomic(s.settingsPath(), encrypted); err != nil {
			return err
		}
	}
	s.settings = cfg
	return nil
}

func (s *Source) Login(ctx context.Context, email, password string) (Settings, error) {
	if !s.Account || strings.TrimSpace(email) == "" || password == "" {
		return Settings{}, errors.New("请输入 Komiic 邮箱和密码")
	}
	body, err := json.Marshal(map[string]string{"email": strings.TrimSpace(email), "password": password})
	if err != nil {
		return Settings{}, err
	}
	defer clear(body)
	c := connection{s, s.Default, ctx}
	res, err := c.request("api/login", nil, body, nil)
	if err != nil {
		return Settings{}, fmt.Errorf("登录失败，请确认邮箱、密码和验证状态。%w", err)
	}
	jar, _ := cookiejar.New(&cookiejar.Options{PublicSuffixList: publicsuffix.List})
	jar.SetCookies(res.uri, res.cookies)
	dest, _ := url.Parse(s.Website + "api/query")
	for _, cookie := range jar.Cookies(dest) {
		if cookie.Name == "komiic-access-token" && cookie.Value != "" {
			return s.normalize(Settings{s.Website, cookie.Value})
		}
	}
	return Settings{}, errors.New("原站未返回有效登录凭据，请从浏览器导入 komiic-access-token")
}

func (s *Source) Quota(ctx context.Context, cfg Settings) (Quota, error) {
	if !s.Account {
		return Quota{}, errors.New("此图源不支持额度查询")
	}
	cfg, err := s.normalize(cfg)
	if err != nil {
		return Quota{}, err
	}
	k := komiic{connection{s, cfg, ctx}}
	data, err := k.query("getImageLimit", "query getImageLimit { getImageLimit { limit usage resetInSeconds } }", obj{})
	if err != nil {
		return Quota{}, err
	}
	q := data.object("getImageLimit")
	quota := Quota{q.num("limit", -1), q.num("usage", -1), q.num("resetInSeconds", -1)}
	if min(quota.Limit, quota.Usage, quota.ResetInSeconds) < 0 {
		return Quota{}, errors.New("无法读取账户额度，请重新登录或在原站查看")
	}
	return quota, nil
}
