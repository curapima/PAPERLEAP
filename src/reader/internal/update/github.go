// Package update handles the single Windows executable on PAPERLEAP Releases.
package update

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"slices"
	"strconv"
	"strings"
	"time"

	"github.com/egoist/mygo/netproxy"
	"golang.org/x/net/html"
)

const (
	latest    = "https://api.github.com/repos/curapima/PAPERLEAP/releases/latest"
	releases  = "https://github.com/curapima/PAPERLEAP/releases/"
	downloads = releases + "download/"
	assetName = "PAPERLEAP.exe"
)

type Release struct {
	Tag    string
	Notes  string
	Size   int64
	digest []byte
}

func version(tag string) ([]uint64, error) {
	parts := strings.Split(strings.TrimPrefix(tag, "v"), ".")
	v := make([]uint64, 3)
	if len(parts) == len(v) {
		for i, part := range parts {
			n, err := strconv.ParseUint(part, 10, 32)
			if err != nil || part != strconv.FormatUint(n, 10) {
				return nil, errors.New("版本号无效")
			}
			v[i] = n
		}
		return v, nil
	}
	return nil, errors.New("版本号无效")
}

func Client() *http.Client {
	tr := netproxy.Transport().Clone()
	tr.ResponseHeaderTimeout = 20 * time.Second
	return &http.Client{Transport: tr, CheckRedirect: func(req *http.Request, via []*http.Request) error {
		// Metadata is authoritative. Only binary downloads may follow GitHub's CDN redirects.
		if len(via) < 5 && strings.HasPrefix(via[0].URL.String(), downloads) && req.URL.Scheme == "https" && req.URL.User == nil {
			switch req.URL.Host {
			case "release-assets.githubusercontent.com", "objects.githubusercontent.com", "github-releases.githubusercontent.com":
				return nil
			}
		}
		return http.ErrUseLastResponse
	}}
}

var errLimited = errors.New("GitHub 暂时限制了请求，请稍后再试")

func fetch(ctx context.Context, client *http.Client, method, url string) (*http.Response, error) {
	req, err := http.NewRequestWithContext(ctx, method, url, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("User-Agent", "PAPERLEAP-Updater")
	resp, err := client.Do(req)
	if err != nil {
		return nil, errors.New("无法连接 GitHub，请检查网络或代理后重试")
	}
	if resp.StatusCode == http.StatusFound && url == releases+"latest" {
		return resp, nil
	}
	if resp.StatusCode != http.StatusOK {
		resp.Body.Close()
		if resp.StatusCode == 429 || resp.StatusCode == 403 {
			return nil, errLimited
		}
		return nil, fmt.Errorf("GitHub 请求失败（HTTP %d），请稍后再试", resp.StatusCode)
	}
	return resp, nil
}

// Check returns nil when the installed version is at least as recent.
func Check(ctx context.Context, client *http.Client, current string) (*Release, error) {
	local, err := version(current)
	if err != nil {
		return nil, err
	}
	ctx, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	resp, err := fetch(ctx, client, http.MethodGet, latest)
	if errors.Is(err, errLimited) {
		return checkReleasePage(ctx, client, local)
	}
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	var meta struct {
		Tag               string `json:"tag_name"`
		Body              string
		Draft, Prerelease bool
		Assets            []struct {
			Name, Digest, State string
			Size                int64
		}
	}
	data, err := io.ReadAll(io.LimitReader(resp.Body, 1<<20))
	if err != nil || len(data) >= 1<<20 || json.Unmarshal(data, &meta) != nil || meta.Draft || meta.Prerelease {
		return nil, errors.New("无法读取正式版发布信息")
	}
	remote, err := version(meta.Tag)
	if err != nil {
		return nil, err
	}
	if slices.Compare(remote, local) <= 0 {
		return nil, nil
	}
	for _, a := range meta.Assets {
		if a.Name != assetName || a.State != "uploaded" {
			continue
		}
		return checkedRelease(meta.Tag, strings.TrimSpace(meta.Body), a.Size, a.Digest)
	}
	return nil, errors.New("正式版尚未提供 PAPERLEAP.exe，请稍后再试")
}

func checkedRelease(tag, notes string, size int64, value string) (*Release, error) {
	hash, ok := strings.CutPrefix(value, "sha256:")
	digest, err := hex.DecodeString(hash)
	if !ok || err != nil || len(digest) != sha256.Size || size <= 0 || size > 512<<20 {
		return nil, errors.New("更新包大小或 SHA-256 校验信息无效")
	}
	return &Release{Tag: tag, Notes: notes, Size: size, digest: digest}, nil
}

// Shared networks can exhaust the anonymous API quota. GitHub also provides
// the latest stable tag and per-asset digests on the public releases page.
func checkReleasePage(ctx context.Context, client *http.Client, local []uint64) (*Release, error) {
	resp, err := fetch(ctx, client, http.MethodHead, releases+"latest")
	if err != nil {
		return nil, err
	}
	resp.Body.Close()
	tag, ok := strings.CutPrefix(resp.Header.Get("Location"), releases+"tag/")
	remote, err := version(tag)
	if !ok || err != nil || resp.StatusCode != http.StatusFound {
		return nil, errLimited
	}
	if slices.Compare(remote, local) <= 0 {
		return nil, nil
	}
	assets, err := fetch(ctx, client, http.MethodGet, releases+"expanded_assets/"+tag)
	if err != nil {
		return nil, err
	}
	defer assets.Body.Close()
	// Only use the copy-digest control for this precise asset. Never follow
	// links or use hashes from free-form release notes or other assets.
	z := html.NewTokenizer(io.LimitReader(assets.Body, 1<<20))
	for {
		switch z.Next() {
		case html.ErrorToken:
			return nil, errors.New("暂时无法验证更新包，请稍后再试")
		case html.StartTagToken:
			token := z.Token()
			if token.Data != "clipboard-copy" {
				continue
			}
			var label, digest string
			for _, attr := range token.Attr {
				switch attr.Key {
				case "aria-label":
					label = attr.Val
				case "value":
					digest = attr.Val
				}
			}
			if label == "Copy to clipboard digest for "+assetName {
				head, err := fetch(ctx, client, http.MethodHead, downloads+tag+"/"+assetName)
				if err != nil {
					return nil, err
				}
				head.Body.Close()
				return checkedRelease(tag, "", head.ContentLength, digest)
			}
		}
	}
}

var errIntegrity = errors.New("更新包校验失败，请重新下载")

// Download stages the verified file beside the executable, on the same volume.
func (r *Release) Download(ctx context.Context, client *http.Client, exe string, progress func(int)) (string, error) {
	f, err := os.CreateTemp(filepath.Dir(exe), ".paperleap-*.tmp")
	if err != nil {
		return "", errors.New("无法写入程序目录，请将程序移至可写文件夹后重试")
	}
	keep := false
	defer func() {
		if !keep {
			f.Close()
			os.Remove(f.Name())
		}
	}()
	ctx, cancel := context.WithTimeout(ctx, 30*time.Minute)
	defer cancel()
	resp, err := fetch(ctx, client, http.MethodGet, downloads+r.Tag+"/"+assetName)
	if err != nil {
		return "", err
	}
	defer resp.Body.Close()
	if resp.ContentLength >= 0 && resp.ContentLength != r.Size {
		return "", errIntegrity
	}
	hash := sha256.New()
	stall := time.AfterFunc(45*time.Second, cancel)
	defer stall.Stop()
	writer := io.MultiWriter(f, hash)
	buf := make([]byte, 128<<10)
	var total int64
	last := 0
	for {
		n, readErr := resp.Body.Read(buf)
		if n > 0 {
			stall.Reset(45 * time.Second)
		}
		total += int64(n)
		if total > r.Size {
			return "", errIntegrity
		}
		if _, err := writer.Write(buf[:n]); err != nil {
			return "", errors.New("写入更新包失败，请检查磁盘空间")
		}
		if p := int(total * 100 / r.Size); p > last {
			last = p
			progress(p)
		}
		if readErr == io.EOF {
			break
		}
		if readErr != nil {
			return "", errors.New("下载中断，请检查网络后重试")
		}
	}
	if total != r.Size || !bytes.Equal(hash.Sum(nil), r.digest) {
		return "", errIntegrity
	}
	if err := errors.Join(f.Sync(), f.Close(), ctx.Err()); err != nil {
		return "", err
	}
	keep = true
	return f.Name(), nil
}
