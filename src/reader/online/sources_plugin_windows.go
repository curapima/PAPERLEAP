package online

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strings"
	"sync/atomic"
	"syscall"
	"time"
	"unicode"

	"golang.org/x/sys/windows"
)

// An external source runs only after a user explicitly accepts the program
// for this process. Scanning the directory reads metadata, never executable
// code, and cannot replace a built-in source or read its settings.
type sourcePlugin struct {
	path    string
	info    os.FileInfo
	trusted atomic.Bool
}

type pluginManifest struct {
	Version int
	ID      string
	Name    string
	Website string
	Metered bool
}

var pluginID = regexp.MustCompile(`^[a-z][a-z0-9_-]{0,63}$`)

const maxManifest = 16 << 10

func pluginFile(path string) (os.FileInfo, bool) {
	info, err := os.Lstat(path)
	return info, err == nil && info.Mode().IsRegular()
}

func discoverPlugins(root string, list []*Source, client *http.Client) []*Source {
	dir, err := filepath.Abs(filepath.Join(root, "plugins"))
	if err != nil {
		return list
	}
	if info, err := os.Lstat(dir); err != nil || !info.IsDir() || info.Mode()&os.ModeSymlink != 0 {
		return list
	}
	entries, err := os.ReadDir(dir)
	if err != nil {
		return list
	}
	used := map[string]bool{}
	for _, s := range list {
		used[s.ID] = true
	}
	for _, folder := range entries {
		id := folder.Name()
		if !folder.IsDir() || folder.Type()&os.ModeSymlink != 0 || !pluginID.MatchString(id) || used[id] {
			continue
		}
		prefix := filepath.Join(dir, id, id+".Source")
		info, ok := pluginFile(prefix + ".json")
		if !ok || info.Size() > maxManifest {
			continue
		}
		file, err := os.Open(prefix + ".json")
		if err != nil {
			continue
		}
		data, err := io.ReadAll(io.LimitReader(file, maxManifest+1))
		file.Close()
		var m pluginManifest
		if err != nil || len(data) > maxManifest || json.Unmarshal(data, &m) != nil || m.Version != 1 || m.ID != id {
			continue
		}
		m.Name = strings.TrimSpace(m.Name)
		if m.Name == "" || len(m.Name) > 128 || strings.IndexFunc(m.Name, unicode.IsControl) >= 0 {
			continue
		}
		site, err := webURL(m.Website)
		if err != nil || site.Scheme != "https" || site.RawQuery != "" || site.Fragment != "" {
			continue
		}
		exe := prefix + ".exe"
		info, ok = pluginFile(exe)
		if !ok {
			continue
		}
		list = append(list, &Source{
			ID: id, Name: "[插件] " + m.Name, Website: site.String(), Metered: m.Metered,
			External: true, client: client, cooldown: map[string]time.Time{}, plugin: &sourcePlugin{path: exe, info: info},
		})
		used[id] = true
	}
	return list
}

// ConfirmPlugin is called by the UI before a source search or a shelf resume.
// A worker cannot ask for consent or launch a plugin without that action.
func (s *Source) ConfirmPlugin() bool {
	if !s.External || s.plugin.trusted.Load() {
		return true
	}
	prompt, _ := windows.UTF16PtrFromString("是否在本次使用期间运行此漫画源程序？\n\n" + s.plugin.path +
		"\n\n它能以当前 Windows 用户身份访问文件和网络。请仅允许运行你信任的程序。")
	title, _ := windows.UTF16PtrFromString("PAPERLEAP · 运行外部图源")
	const idYes = 6
	choice, err := windows.MessageBox(0, prompt, title, windows.MB_TASKMODAL|windows.MB_YESNO|windows.MB_ICONWARNING|windows.MB_DEFBUTTON2)
	if err != nil || choice != idYes {
		return false
	}
	s.plugin.trusted.Store(true)
	return true
}

type externalSource struct{ connection }

type pluginRequest struct {
	Version   int    `json:"version"`
	Action    string `json:"action"`
	Keyword   string `json:"keyword"`
	Offset    int    `json:"offset"`
	Limit     int    `json:"limit"`
	ComicID   string `json:"comicId"`
	ChapterID string `json:"chapterId"`
}
type pluginResponse struct {
	Comics   []Comic
	HasMore  bool
	Chapters []Chapter
	Pages    []Page
	Error    string
}

// exec.Cmd uses a separate goroutine to copy stdout. Stop the process when
// the limit is hit instead of buffering output or blocking on a full pipe.
type pluginOutput struct {
	buffer   bytes.Buffer
	cancel   context.CancelFunc
	overflow bool
}

func (out *pluginOutput) Write(p []byte) (int, error) {
	if len(p) > maxDocument-out.buffer.Len() {
		out.overflow = true
		out.cancel()
		return 0, io.ErrShortWrite
	}
	return out.buffer.Write(p)
}

func (e externalSource) call(req pluginRequest) (pluginResponse, error) {
	var result pluginResponse
	p := e.plugin
	if p == nil || !p.trusted.Load() {
		return result, errors.New("请先在在线书库确认运行此图源程序")
	}
	info, ok := pluginFile(p.path)
	if !ok || !os.SameFile(p.info, info) || p.info.Size() != info.Size() || !p.info.ModTime().Equal(info.ModTime()) {
		return result, errors.New("外部图源文件已变更，请检查文件并重启程序")
	}
	req.Version = 1
	payload, err := json.Marshal(req)
	if err != nil || len(payload)+1 > 64<<10 {
		return result, errors.New("图源请求过长")
	}
	ctx, cancel := context.WithTimeout(e.ctx, 30*time.Second)
	defer cancel()
	output := &pluginOutput{cancel: cancel}
	cmd := exec.CommandContext(ctx, p.path)
	cmd.Dir = filepath.Dir(p.path)
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true, CreationFlags: windows.CREATE_NO_WINDOW}
	cmd.WaitDelay = time.Second
	cmd.Stdin = bytes.NewReader(append(payload, '\n'))
	cmd.Stdout = output
	err = cmd.Run()
	if output.overflow {
		return result, errors.New("图源响应超过 8 MiB")
	}
	if e.ctx.Err() != nil {
		return result, e.ctx.Err()
	}
	if ctx.Err() != nil {
		return result, errors.New("图源请求超时")
	}
	if err != nil {
		return result, fmt.Errorf("运行图源 %s 失败：%w", e.ID, err)
	}
	if json.Unmarshal(output.buffer.Bytes(), &result) != nil {
		return result, errFormat
	}
	if result.Error != "" {
		return result, fmt.Errorf("%s：%.512s", e.ID, result.Error)
	}
	return result, nil
}

func (e externalSource) search(q string, offset, limit int) ([]Comic, bool, error) {
	r, err := e.call(pluginRequest{Action: "search", Keyword: q, Offset: offset, Limit: limit})
	if err != nil {
		return nil, false, err
	}
	if r.Comics == nil || len(r.Comics) > limit {
		return nil, false, errFormat
	}
	for _, book := range r.Comics {
		if book.ID == "" || book.Title == "" {
			return nil, false, errFormat
		}
		if book.CoverURL != "" {
			if _, err := webURL(book.CoverURL); err != nil {
				return nil, false, err
			}
		}
	}
	return r.Comics, r.HasMore, nil
}

func (e externalSource) chapters(id string) ([]Chapter, error) {
	r, err := e.call(pluginRequest{Action: "chapters", ComicID: id})
	if err != nil {
		return nil, err
	}
	for i, ch := range r.Chapters {
		if ch.Title == "" {
			return nil, errFormat
		}
		if ch.Group == "" {
			r.Chapters[i].Group = "章节"
		}
	}
	return r.Chapters, nil
}

func (e externalSource) pages(comic, id string) ([]Page, error) {
	r, err := e.call(pluginRequest{Action: "pages", ComicID: comic, ChapterID: id})
	if err != nil {
		return nil, err
	}
	for _, page := range r.Pages {
		if page.ID == "" || page.Width < 0 || page.Height < 0 || page.Width > 100000 || page.Height > 100000 ||
			page.OfflineKey != "" || page.Encryption != nil {
			return nil, errFormat
		}
		for k, v := range page.Headers {
			if strings.IndexFunc(v, unicode.IsControl) >= 0 {
				return nil, errFormat
			}
			switch strings.ToLower(k) {
			case "referer", "user-agent", "accept", "origin":
			default:
				return nil, errFormat
			}
		}
	}
	return r.Pages, nil
}
