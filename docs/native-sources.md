# MyGo 原生漫画源

主程序直接调用 `src/reader/online` 中的 16 个内置图源，包括 Komiic 的两个地区入口。外部图源通过标准输入和输出交换 JSON。任何能编译成 Windows 可执行程序的语言都可以实现这个协议。主程序不直接加载 .NET DLL。实现了旧版 `IComicSource` 的可信插件，可以用[可选的适配工具](../tools/SourceAdapter/README.md)生成独立插件。适配后的进程需要 .NET 8，内置图源不依赖它。

## 安装和信任

在「在线书库」打开「插件目录」，为每个图源新建一个子目录。以 `example` 为例，文件布局如下。

```text
%LOCALAPPDATA%\PAPERLEAP\plugins\example\
    example.Source.json
    example.Source.exe
```

`example.Source.json` 使用 UTF-8 编码，大小上限为 16 KiB。

```json
{
  "version": 1,
  "id": "example",
  "name": "示例书库",
  "website": "https://example.org/",
  "metered": false
}
```

- 目录、文件名前缀和 `id` 必须一致。ID 以小写英文字母开头，其余字符可用小写字母、数字、下划线或连字符，最长 64 个字符。ID 用于书架、进度和缓存，升级时保持不变。内置 ID 保留。
- `website` 必须使用 HTTPS。按图片计费或限制每日额度的图源可设置 `metered` 为 `true`，减少向前预取。
- 重启后，程序只读取清单和文件信息。无效清单、缺少 EXE、同名内置源和符号链接会被跳过。列表中外部图源带有「[插件]」标记。
- 首次使用时，确认窗口会显示可执行文件路径。确认后本次会话中的搜索、章节切换、预取和下载可以启动这个程序。插件拥有当前 Windows 用户的文件和网络权限，独立进程没有沙箱隔离。请只安装和运行可信程序。
- 更新时先关闭 PAPERLEAP，替换文件后重启。移除插件只需将对应目录移出 `plugins`。宿主不会将内置图源的密码或令牌传入插件请求，插件自行管理所需账号。

## 通信协议 v1

每次调用启动一个进程，工作目录为插件目录，无命令行参数。宿主向标准输入写入一行 UTF-8 JSON 后关闭输入，插件向标准输出写入一个 JSON 对象并以状态码 0 退出。可以把调试信息写到标准错误流。每次请求上限 64 KiB，响应上限 8 MiB，超时 30 秒。用户取消时进程可能被终止。多个请求可以并发。

请求包含 `version`、`action`、`keyword`、`offset`、`limit`、`comicId` 和 `chapterId`。未使用的字段取空字符串或 0。三个操作的响应格式如下。

### 搜索和热门书目

`action` 为 `search`。`keyword` 为空时返回默认书目。`offset` 从 0 开始计数，`limit` 为 1 至 50。每项须有稳定的字符串 ID 和标题，封面地址可省略。没有结果时返回空数组。

```json
{"comics":[{"id":"book1","title":"第一本书","coverUrl":"https://example.org/cover.jpg"}],"hasMore":false}
```

### 章节目录

`action` 为 `chapters`，使用 `comicId`。章节按阅读顺序返回，`group` 缺省时为「章节」。自动连读只在同一组内进行。

```json
{"chapters":[{"id":"chapter1","title":"第一话","group":"连载"}]}
```

### 页面索引

`action` 为 `pages`，使用 `comicId` 和 `chapterId`。按实际页序返回 HTTP 或 HTTPS 图片地址。宽高未知时可省略。可选的 `headers` 仅支持 `Referer`、`User-Agent`、`Accept` 和 `Origin`。由宿主负责图片下载、缓存和离线阅读。不要填入 `offlineKey` 或 `encryption`。

```json
{"pages":[{"id":"1","url":"https://example.org/1.jpg","width":900,"height":1280,"headers":{"Referer":"https://example.org/"}}]}
```

任一操作都可返回 `{"error":"请先在原站确认阅读权限"}`。错误文字会显示给读者，请避免包含访问令牌、签名 URL 等敏感信息。

## 最小 Go 示例

以下示例只演示协议。请把 `example.org` 的占位地址换为自己提供的图片地址，再验证阅读和下载。在空目录保存为 `main.go`，使用 `go build -o example.Source.exe main.go` 编译，然后按上面的目录结构安装清单和程序。

```go
package main

import (
    "encoding/json"
    "os"
)

func main() {
    var req struct {
        Version int
        Action, Keyword, ComicID, ChapterID string
        Offset, Limit int
    }
    if json.NewDecoder(os.Stdin).Decode(&req) != nil || req.Version != 1 {
        os.Exit(1)
    }
    out := json.NewEncoder(os.Stdout)
    switch req.Action {
    case "search":
        books := []map[string]string{}
        if req.Offset == 0 && (req.Keyword == "" || req.Keyword == "示例") {
            books = append(books, map[string]string{"id":"b1", "title":"示例"})
        }
        out.Encode(map[string]any{"comics":books, "hasMore":false})
    case "chapters":
        out.Encode(map[string]any{"chapters":[]map[string]string{
            {"id":"ch1", "title":"第一话", "group":"连载"},
        }})
    case "pages":
        out.Encode(map[string]any{"pages":[]map[string]string{
            {"id":"1", "url":"https://example.org/page.jpg"},
        }})
    default:
        out.Encode(map[string]string{"error":"不支持的操作"})
    }
}
```

在 `src/reader` 下运行 `go test ./online` 可验证本机的图源、索引、下载和进程协议。测试使用模拟 HTTP 和临时测试程序，不依赖原站可用性。
