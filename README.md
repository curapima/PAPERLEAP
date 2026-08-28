# ComicAgain

面向日漫的高性能 Windows PDF 阅读内核原型。当前版本先把阅读体验的关键链路做通：原生 PDFium 渲染、右到左单双页编排、后台渲染、可取消请求、按内存预算淘汰的页面缓存、HiDPI 和无级缩放。

## 运行

要求 Windows 10/11 与 .NET 8 SDK：

```powershell
dotnet restore
dotnet run --project src/ComicAgain/ComicAgain.csproj
```

也可以把 PDF 路径作为启动参数：

```powershell
dotnet run --project src/ComicAgain/ComicAgain.csproj -- "D:\Manga\book.pdf"
```

## 操作

- 将 PDF 拖入窗口，或按 `Ctrl+O`。
- 日漫模式下，`←` / `Space` / `PageDown` 阅读下一页，`→` / `PageUp` 返回上一页。
- `Ctrl + 鼠标滚轮` 或 `+` / `-` 缩放。
- 单页、双页、封面单独显示、LTR/RTL 可即时切换。
- 键盘或两侧按钮翻页时使用 190ms 跨页滑动动画，方向自动跟随 LTR/RTL；动画前会先完成新页面渲染。

## 性能设计

- 打开阶段只读取页数和封面尺寸，先显示首屏；后续页面尺寸按阅读需要优先读取，并在首屏完成后从前往后低优先级渐进加载。
- 固定渲染 worker 使用四级优先级队列；当前视口可以越过排队中的后台/预取任务，相同请求只执行一次。
- 快速翻页、缩放或调整窗口时，无等待者的排队请求会被取消；正在执行的原生调用最多完成当前一页。
- 首次进入书本不等待布局防抖，先渲染最大 768px 的快速预览，再在合并后的单一布局通道中升级到完整 DPI，避免布局重入反复浪费原生渲染。
- 渲染宽度按 128 像素分桶，避免窗口每变动一个像素就重新渲染。
- 页面缓存按可用内存自动分配 512 MB–2 GB；可见页、预取页、后台页使用不同保留等级，并记录命中率和淘汰次数。
- 单张整页位图限制为 3600 万像素，避免极端缩放瞬间吃掉数百 MB；更高倍率将在后续 tile 渲染中解决。
- 内核已支持归一化页面区域渲染，为高倍率 tile 做好请求与缓存键基础。
- `ComicAgain.Core` 不依赖 WPF；`ComicAgain.Pdfium` 是可替换后端，WPF 只负责把 BGRA 结果转换为显示位图。
- PDFium 文档访问被串行化，优先保证稳定性；后续可把 worker 扩展成隔离进程池，实现安全的多页并行。

详细取舍见 [docs/architecture.md](docs/architecture.md)。

## 验证

```powershell
dotnet test
dotnet build -c Release
```
