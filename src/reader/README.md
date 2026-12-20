# PAPERLEAP 原生桌面程序与阅读内核

`paperleap/reader` 是 Windows x64 的正式应用模块，使用 Go 1.27.3 或更高版本和 MyGo v1.0.0-beta.14。默认使用纯 Go 构建，PDFium、WIC、DirectML 通过 Windows 原生接口调用。书架和阅读器共用一个 MyGo Native UI 窗口。

## 运行与试读

在本目录执行 `go run ./cmd/paperleap`，也可以追加文件或图片目录作为参数。直接开发运行时，程序从可执行文件同目录查找原生 DLL 和模型。需要完整 PDF 与 AI 能力时，在仓库根目录运行 `.\package.ps1`，然后启动 `artifacts/latest/PAPERLEAP.exe`。单文件程序自行准备对应版本的原生库。

无参数启动进入书库。测试样书《山海线》位于 `cmd/paperleap/demo`，可作为图片文件夹打开。测试通过临时 CBZ 检查封面、元数据、翻页和恢复进度。可用 `PAPERLEAP_DATA_DIR` 指定专门的测试资料目录。设置此变量时跳过默认资料目录的单实例保护，请为每个测试进程指定独立目录。

- `cmd/paperleap` 包含生命周期、书库网格、图源、阅读交互和 MyGo 离屏交互测试。
- `library` 负责本地目录、封面缓存、偏好、进度和旧数据导入。
- `online` 包含图源、账号、加密索引、书架、下载和[外部插件](../../docs/native-sources.md)。
- `gamepad` 封装 Windows 手柄采样与按键映射。窗口只在前台处理输入。
- `cmd/bundle` 仅在打包时写入和校验 Windows 资源。

1. 选「双页」，在「阅读设置」勾选「双页时单独显示封面」，向下滚动一格应显示第 2、3 页。按 R 切换阅读方向后左右页调换，左方向键前进。Page Down 始终前进。
2. 快速来回拖动进度条，或连续按 Home、End，确认停下后页码和实际画面一致。第 5 页可对比线条，第 7 页可对比网点。切换原图、黑白增强、AI 降噪 2× 和漫画高清，等待增强预览结束。AI 降噪会跳过彩页。
3. 按住 Ctrl 滚动缩放，按住左键平移，按 0 重置缩放，按 F 更换适配方式。F11 切换全屏，Esc 退出全屏。打开或出图失败后可按 F5 重试。

底栏显示出图页数、出图耗时、解码缓存大小和命中情况。出图耗时从提交翻页或重绘请求算到窗口收到位图，含排队和缓存读取，不含显示器刷新时间。缓存占用只统计内核缓存中的位图。模型不可用时底栏会提示降级。

## 打开文档

在后台调用 `reader.Open(path, pdfiumDLL)`。它支持图片、图片目录、ZIP、CBZ、7Z 和 PDF。目录只包含直接子级，压缩包可包含子目录。图片支持 JPEG、PNG、WebP、BMP、TIFF 和 GIF 首帧。

PDF 使用原生 PDFium。传入可信 DLL 的绝对路径，或留空以从 EXE 同目录加载 `pdfium.dll`。带密码的 PDF 用 `reader.OpenPDFWithPassword`。其他本地格式无须 PDFium。

在线章节通过 `reader.NewChapter(sizes, fetch, opts)` 接入。每页在 sizes 中占一个位置，未知尺寸填 `reader.Size{}`。fetch 根据从零开始的页码和优先级返回只读图片字节，必须支持并发并响应上下文取消。可从离线文件或源服务读取。登录、HTTP 策略、下载持久化和外部 .Source.exe 插件由上层负责。启用 `ChapterOptions.Metered` 可将向前取图限制为两屏。

## 接入 MyGo

`reader.NewSession(doc, reader.Options{AI: ai})` 成功后，Session 接管文档。若创建失败，调用方应关闭 doc。每个阅读视口使用一个 Session。以下调用中的 win 是 MyGo 窗口，publish 在主线程更新当前画面。

```go
layout := reader.Layout{
    Width: 1280, Height: 900, DPI: 1.25, Zoom: 1,
    Order: reader.ReadingOrder{Double: true, RTL: true, CoverSingle: true},
    Fit: reader.FitPage,
}
err := mygo.Navigate(ctx, session, page, layout, backward, win.Update, publish)
```

- 示例中的 mygo 为 `paperleap/reader/mygo`。publish 的签名为 `func(mygo.Surface, error)`。页面按从左到右的视觉顺序排列，可直接传给 `ui.Image`。Surface 的宽、高和页间距使用逻辑像素。
- `layout.Order.Step(anchor, session.Engine().Count(), backward)` 计算前后翻页位置。封面单页、奇数尾页、日漫阅读顺序和全屏页间距都由内核计算。调用方从可用宽高里扣除外边距。
- `mygo.Navigate` 保留异步投递语义。桌面窗口使用 `mygo.Presenter.Navigate`，可在完整缓存命中时立即调用 publish。每个窗口使用单独的 Presenter，只从界面线程调用它。
- `Turn.Ready` 表示返回时已缓冲完整的最终帧。只有确认窗口正在显示同一组页面时，才设置 `Layout.SkipPreview` 来省略增强前的预览。
- 无窗口时使用 `session.Navigate` 读取 `Turn.Updates`。开启 AI 时可能先收到预览，再收到最终图像或错误。展示前用 `session.Current(turn)` 检查是否仍是当前请求。取消上下文会撤销这次阅读及其预取。重新调用 Navigate 可重试失败页。
- 放大区域可用 `session.Engine().Render`。从 `reader.FullPage(index, width)` 创建请求，设 Purpose 为 `reader.Tile`，Region 为完整页面上的归一化矩形。width 表示整页虚拟宽度。缩略图使用 `reader.Thumbnail`。缓存返回的 RGBA 和 MyGo 位图只读。
- `session.Suspend()` 取消当前翻页及预取，保留已解码缓存。切换文档时在后台调用 `session.Close()`，等待工作线程结束并释放文件。已进入 PDFium、WIC 或 DirectML 的单次原生操作会先返回。不要从同一会话的 fetch 回调里同步关闭会话。

## 图像增强与预算

普通黑白增强使用 `layout.Filters = reader.Monochrome`。AI 通过 `reader.NewAI(onnxDLL, hdBytes, denoiseBytes)` 创建，分别传入 `comic-hd.onnx` 和 `spanv2-denoise.onnx` 的内容。模型位于相邻项目的 `PAPERLEAP/Assets`。传入可信的 `onnxruntime.dll` 绝对路径，确保同目录有匹配的 DirectML.dll 和 onnxruntime_providers_shared.dll。已验证的版本为 ONNX Runtime DirectML 1.24.4、DirectML 1.15.4、PDFium 153.0.7999。

通过 `Options.AI` 注入后，在 Layout.Filters 中使用 `reader.ComicHD` 或 `reader.AIDenoise`。模型按需初始化，GPU 不可用时回退到传统处理，可用 `ai.Status(hd)` 查看原因。传入空的 Options.AI 会跳过神经网络处理。多个会话可以共用 AI，最后一个会话关闭后由调用方执行 `ai.Close()`。

默认最多三个渲染工作线程。位图缓存默认 256 MiB，可用 `Options.CacheBytes` 调整。在线原始字节缓存默认 64 MiB，ZIP / CBZ 原始条目缓存上限 32 MiB，7Z 原始条目缓存上限 256 MiB。缓存预算按需使用，未包含正在解码的输入、当前画面、DML 工作区和 GPU 纹理。用 `Engine.Stats()` 检查缓存、命中和等待数量。单张源图片上限一亿像素，单次输出上限 3600 万像素。

## 回归验证

在仓库根目录执行下列命令。第一条运行常规测试，第二条要求本地已经有配套原生库并实际执行两个模型。原生库可以来自可信的独立目录，示例复用已有的开发构建依赖。测试不改写发行包。

```powershell
.\src\reader\test.ps1
.\src\reader\test.ps1 -NativeDirectory .\src\PAPERLEAP\bin\Release\net8.0-windows\win-x64
```

可用 `-Go` 指定 go.exe 路径。设置 `PAPERLEAP_TEST_CAPTURE_DIR` 为已有目录后，离屏界面测试会写出使用示例数据的 PNG 截图。竞态检测加 `-Race` 并配置支持 Go 竞态检测的 C 编译器。普通测试未提供原生库时，DirectML 集成测试会跳过，PDF 测试会尝试使用本机 NuGet 缓存。MyGo 测试使用真实的离屏 CPU 绘制，未测量桌面窗口的 GPU 帧率。

## 性能复测

在 `src/reader` 下依次运行，比较同一台机器、相同输入和相同电源状态下的多轮结果。DirectML 测试需要把 `PAPERLEAP_ONNX` 设为匹配版本的 `onnxruntime.dll` 绝对路径，缺省时跳过。模型初始化在计时前完成。

```powershell
go test -run '^$' -bench . -benchmem -benchtime=800ms -count=3 .
go test -run '^$' -bench . -benchmem -benchtime=800ms -count=3 ./cmd/paperleap
```

`BenchmarkViewerCachedTurn` 测量从翻页到位图交付的时间。`BenchmarkRapidTurns` 连续翻四次，每次推进一帧，再记录最后一页停止滑动所需的额外帧数。它测量离屏界面的更新和动画状态，不包含 GPU 呈现和显示器刷新。`allocs/op` 统计每次操作的 Go 堆分配次数，字节数另见 `B/op`。
