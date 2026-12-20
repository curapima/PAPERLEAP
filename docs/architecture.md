# PAPERLEAP 原生架构

## 正式入口

`src/reader/cmd/paperleap` 直接创建 MyGo 窗口并挂载 `ui.View`。本地书库、在线书库和阅读是同一个窗口中的三个页面。所有界面状态归主线程，文件打开、缩略图、解码、模型和 HTTP 请求在后台执行。后台工作通过 `Window.Update` 返回，窗口关闭后丢弃迟到的结果。

| 层 | 实现与边界 |
| --- | --- |
| 主窗口 | `cmd/paperleap` 负责导航、快捷键、目录、全屏工具栏、手势以及后台任务生命周期。 |
| 更新 | `internal/update` 从固定的 GitHub Releases 接口查询正式版，接口限流时使用同一仓库的发布页和资产摘要。打包时从 `Directory.Build.props` 注入版本，开发构建关闭更新。用户确认后下载同目录临时文件，按发布资产大小和 SHA-256 校验。确认重启且数据保存成功后再次校验，备份旧程序并替换。若创建新进程失败则尝试恢复旧版，新进程进入就绪状态后清理备份。 |
| 本地 | `library` 按自然顺序枚举直接子项，图片目录独立成书。只为可见卡片请求封面。写入采用临时文件替换，退出前完成待保存的偏好与进度。 |
| 在线 | `online` 实现 16 个内置图源、DPAPI 凭据和页面索引、磁盘缓存、离线下载、外部插件及版本 1 书架数据。 |
| 阅读 | 本地文档和 `reader.NewChapter` 统一交给 `reader.Session`。布局、预取和可见页共用 `Layout.Plan`。单个会话的默认解码缓存为 256 MiB，在线原始页面另有 64 MiB 内存预算。ZIP / CBZ 另缓存最多 32 MiB 校验过的图片字节，供缩放、滤镜切换和重复阅读使用。 |
| 显示 | 窗口独占一个 `mygo.Presenter`。整组页面的元数据与位图均已命中时直接提交，冷页在后台完成后通过事件队列更新。最近位图只以弱引用保留，既可复用纹理标识，也不阻止缓存回收。显示前复核当前请求。 |
| 输入 | `gamepad` 在后台轮询 XInput 和兼容蓝牙设备。前台窗口处理离散按键和摇杆位移，界面切换时等待控制器回中。 |

## 翻页与图像处理

- 会话只在内存中检查本地图片、PDF 和在线章节已确认的页面尺寸。同一跨页需要两张位图同时命中，命中后仍会更新预取范围。尺寸未知、缓存不完整或外部文档进入异步流程。
- Windows 上较大的 JPEG、PNG 优先经 WIC 解码，格式不支持时交给 Go 解码器。每行 BGR 像素在原缓冲区内反向展开为 RGBA。缩放和黑白增强按行分区，锐化前保存相邻分区共享的原始行。
- AI 首次出图可以先显示原图预览。缩放或切换滤镜时，窗口已显示同一组页面就保留现有画面，直接请求最终图。模型需要原始尺寸时不会把缩放过的预览作为模型输入。
- 两个 DirectML 模型按需加载。模型计算交给 GPU，ONNX Runtime 的算子内 CPU 线程数设为 1。每个已加载的模型复用一对固定大小的输入输出张量，约占 758 KiB。在推理锁内把结果复制到页面，关闭模型时释放张量。
- 连续快速翻页、非相邻跳页和拖动进度条不重启动画。拖动中页码立即变化，停顿 55 毫秒或松开时请求目标页。惯性平移使用 MyGo 画面时间计算位移，在边界停止。

## 生命周期

默认资料目录使用 MyGo 单实例锁。再次打开漫画时，已有窗口按发起进程的工作目录解析路径。测试用的 `PAPERLEAP_DATA_DIR` 可隔离资料目录。旧版 ComicAgain 导入按书架资料和图片缓存分别记录完成标记。

打开新书成功后才替换当前会话。打开请求和翻页请求各有序号，取消的会话在后台回收。进度随成功展示的页面写入，失败或过期的请求不会生成进度。返回书库时暂停当前会话的预取，保留当前文档、页码与章节队列。「回到阅读」会恢复这个会话。关闭应用时等待文档、缓存和书架任务结束，再释放共享 AI 实例。

## 界面与交互

主窗口沿用原版的 52 DIP 标题栏、46 DIP 阅读工具栏和 42 DIP 状态栏。`glyphs.go` 复用了 `App.xaml` 中的几何路径。`artwork.go` 根据封面生成唱片纹背景。`dialogs.go` 负责阅读设置、跳页和快捷键提示。`dialog_drawer.go` 使用打开时的书卷或章节队列，浏览其他目录时保留原有阅读位置。

旧版 .NET 扩展可通过[可选适配工具](../tools/SourceAdapter/README.md)作为独立进程运行。主程序和内置图源始终使用 Go。

## 发布

仓库根目录的 `package.ps1` 读取 NuGet 缓存或下载固定版本的原生依赖，检查 SHA-256，执行 `src/reader/test.ps1`，使用 `CGO_ENABLED=0` 编译 Windows x64 GUI。构建工具 `cmd/bundle` 把 DLL、模型、图标、清单与许可声明嵌入 EXE，再逐项回读核对。唯一交付物为 `artifacts/latest/PAPERLEAP.exe`。

启动时使用内置文件内容哈希选择 `runtime` 子目录。校验已展开的文件，缺失或损坏时重新写入。程序从该目录加载 PDFium 和 ONNX Runtime DirectML。详细接口和集成测试见[模块说明](../src/reader/README.md)。

---

# 历史实现记录（.NET 8 / WPF）

以下内容保留用于理解旧工程和迁移前的设计取舍。正式程序的入口、缓存预算与打包方式以上文为准。

## 结论

首版采用 `.NET 8 + WPF + PDFiumCore/PDFium`，先服务 Windows 桌面端。PDFium 提供成熟的 PDF 兼容性和原生渲染性能，Windows WIC 与原生 SkiaSharp（libwebp / libjpeg-turbo）协作解码图片文件、图片目录、在线章节与 ZIP/CBZ/7Z 中的页面；两类后端统一支持按需 BGRA 输出，同时对 WPF 前端提供零拷贝冻结 `BitmapSource` 快路径。核心领域模型与 WPF 控件分离，未来可复用到 Avalonia、WinUI 或其他前端。

## 为什么不是另外两条路线

### MuPDF

MuPDF 很快，显示列表和多线程渲染设计也很适合阅读器。但其开源版本是 AGPL，闭源产品通常需要商业授权。当前产品形态和商业方式尚未确定，不宜一开始就形成许可依赖。

### PDF.js / Electron

PDF.js 的开发效率和跨平台能力很好，Apache-2.0 也友好。但漫画 PDF 常由高分辨率整页图片组成；在大图解码、超高倍率缩放、Canvas 内存和桌面输入延迟方面，原生 PDFium 的性能上限更高。PDF.js 官方也明确建议只渲染可见页面，而不是持有整本书的高分辨率 Canvas。

### Qt PDF

Qt PDF 本身是 PDFium 包装，并自带异步渲染队列和 Qt Quick 组件，是成熟可借鉴方案。对当前空仓库而言，Qt/C++ 工具链、发布和 LGPL 合规成本高于 .NET/WPF，而底层渲染能力并不会因此超过 PDFium。

## 分层

```text
WPF Shell / 未来其他前端
  └─ 显示适配器（BGRA → BitmapSource/纹理）
      └─ PAPERLEAP.Core
          ├─ RenderRequest（整页或区域、用途、优先级、渲染参数）
          ├─ PageRenderService（调度、合并、取消、缓存）
          ├─ DocumentSnapshot（可直接读取、后台逐条替换的页面元数据）
          └─ IPagedDocument
              ├─ PAPERLEAP.Pdfium
              ├─ PAPERLEAP.Images（图片目录、ZIP/CBZ/7Z）
              └─ 未来 worker 后端
```

`PAPERLEAP.Core` 目标框架为普通 `net8.0`，不引用 WPF。`IPagedDocument` 是后端扩展点，PDFium 与图片后端共用调度、缓存和阅读布局；其他引擎或测试后端可以在不改调度器和前端的情况下替换。

## 当前并发与性能模型

- **多核并行渲染与零拷贝位图**：图片文件夹无锁并行解码；ZIP/CBZ 使用 `ArrayPool<byte>` 仅在读取条目字节时短暂持锁，图像解码在锁外并行；在线后端优先走原生 Windows WIC（支持 JPEG DCT 直接降采样），WebP 与兜底格式走原生 SkiaSharp（libwebp / AVX2）。解码结果直接产出冻结 `BitmapSource`，通过 `RenderedPage.FromNative` 延迟提取 BGRA 像素数组，常规阅读不分配 LOH 像素副本。
- **7Z 固实压缩包单趟流式解压**：针对固实 7Z 维护单向前进的顺序解压游标与有界条目缓存，顺序阅读复杂度从 $O(N^2)$ 降至 $O(N)$，并在流式经过时顺带解析页面尺寸元数据。
- **页面预取**。本地漫画预取后续 3 屏和前 1 屏。在线阅读由 `OnlineReadingPrefetch` 按翻页方向维护窗口，通常提前取 6 屏图片，最近 3 屏和反方向 1 屏按当前布局预解码。提供图片额度查询的源提前取 2 屏。预取先在渲染队列外取图并解析图片头，再按同屏各页的实际尺寸计算渲染宽度。某一屏的下载阻塞不会阻止其他已就绪的屏幕进入渲染队列。
- **连续翻页**。翻页动画开始前，`PageRenderService.TryGetCached` 和 `WpfBitmapAdapter.TryGetCached` 命中即可直接绑定。命中与未命中均推进预取窗口，保留重叠请求。已阅读页面占用超过位图缓存预算的四分之三时，较早阅读的页面转入普通 LRU，最近一页仍受保护。
- **即时缩放与虚拟化书库**：缩放时立即更新 GPU 纹理显示尺寸，仅防抖高 DPI 重渲染；大目录与在线书库使用像素级 `VirtualizingWrapPanel` 仅实例化视口附近卡片；本地封面支持持久化磁盘缩略图缓存与直读封面快路径；在线磁盘缓存采用 $O(1)$ 内存索引与热字节缓存，避免每次写入扫描整个缓存目录。
- **零空闲唤醒与 ReadyToRun**：修复进度条无限动画退出清理，手柄无连接时停止高频 UI Dispatcher 派发；发布包启用 `PublishReadyToRun=true` 加速冷启动。

## 阅读页尺寸与缓存

`PageLayoutSettings` 和 `RenderRequest.ForReader` 为可见页、本地预取与在线预取统一计算设备像素尺寸。所有画质模式的阅读页都按屏幕实际宽度取整，减少 WPF 二次缩放。目标高度和按比例推算的高度相差不超过 2 像素时才对齐高度，避免拉伸预览和尺寸未知的页面。未测量的页面槽用同一套布局计算高度以查找预取结果。缓存键包含模式和目标宽高。普通无尺寸约束的请求仍按 128 像素分档，缩略图和局部渲染跳过增强。

## 漫画高清与 AI 降噪

`ReaderViewModel` 将 `ComicPageProcessor.Apply` 注入前台和预取的 `PageRenderService`。初次阅读先请求普通预览。完整渲染在文档锁外、写入缓存前处理。仅在处理器存在时，WIC 和 Skia 才可将原始尺寸的图片交给模型。原图宽度超过目标宽度的 1.5 倍或模型输入超限时，解码器先按显示尺寸缩放。模型输入每边限制在 2 到 8192 像素之间，总计不超过 4194304 像素。缩放后仍超限或显示结果超过 1200 万像素时跳过推理。

`LumaUpscaler` 按需为各模型创建 DirectML 会话，共用一个信号量串行推理。每块为 384 × 384 像素，四周各带 24 像素上下文，页边镜像填充。模型只返回中心 768 × 768 像素，分块间检查取消。输入和输出均为单通道字节。显卡不可用时使用 `MonochromeEnhancer` 处理亮度并提示用户，模型不会在 CPU 上运行。

- **漫画高清**使用 `Assets/comic-hd.onnx`。网络预测两倍分辨率下的亮度，模型根据局部反差、网点密度和已有轮廓强度抑制过度增强，输出以 128 表示零的亮度修正量。处理器分别缩放修正量和原图，再按各通道共有的明暗余量限制修正幅度。彩页三个通道增减相同，半透明和透明像素跳过修正。
- **AI 降噪 2×** 使用 `Assets/spanv2-denoise.onnx`，包含灰度预处理、Team 22 SPANV2_ESR_C2、4× 到 2× 平均池化、笔画保护和网点混合。输出为亮度值。彩色或透明像素超过 1% 时跳过此模型，少量彩色印章和页码仍保留颜色。

开发者可在带 CUDA 的 Windows 环境运行 `python tools/train_comic.py artifacts/comic-training` 训练并导出漫画高清模型，依赖见脚本头部。训练集由随机字形、线条、网点、模糊和 JPEG/WebP 压缩合成，无需漫画文件。构建程序只嵌入已导出的 ONNX 文件。

## 黑白增强

`MonochromeEnhancer` 在后台比较两个半径上的亮度范围，降低网点、低反差纹理和锐利轮廓的增益。输出受邻域明暗范围限制。短边达到 1280 像素时，采样间隔从 1 增至 2 像素。处理超过 1200 万像素的页面时只对齐尺寸，避免极端缩放时的额外像素读回和运算。缩略图和局部渲染不参与增强。

PDFium 释放全局锁后处理私有 BGRA 缓冲区，Skia 在创建冻结位图前处理解码结果。WIC 使用池化缓冲区，保留原生 Gray8 或转为 BGRA32。彩色检测只用于决定是否跳过锐化，处理时也会跳过非中性色和非完全不透明的像素。滤镜使用 SIMD 和滚动行缓冲区，缓存命中时直接复用结果。原文件和在线图片字节保持不变。

## 下一阶段性能路线

1. 超过 4K 或高倍率时使用 512/1024 像素 tile，避免整页巨大位图。
2. 将 PDFium worker 移到隔离进程池，允许 2–4 个独立进程实例并行渲染并隔离 native crash。
3. 建立 100 本真实漫画语料的持续回归基准：首屏时间、P95 翻页、峰值内存、缓存命中率、4K 缩放清晰耗时。

## 参考项目与许可

- [PDFium](https://pdfium.googlesource.com/pdfium/)：BSD 风格许可，Chromium 使用的 PDF 引擎。
- [PDFiumCore](https://github.com/Dtronix/PDFiumCore)：Apache-2.0 的 .NET P/Invoke 绑定，携带 Windows/macOS/Linux 原生二进制。
- [Qt PDF](https://doc.qt.io/qt-6/qtpdf-index.html)：PDFium 上的完整异步查看器组件，可借鉴请求队列与页面模型。
- [MuPDF](https://mupdf.readthedocs.io/en/latest/)：高性能实现与显示列表并行方案，AGPL/商业双许可。
- [PDF.js](https://github.com/mozilla/pdf.js)：Apache-2.0，适合作为未来 Web 端后端。
- [SumatraPDF](https://github.com/sumatrapdfreader/sumatrapdf)：成熟 Windows 阅读器，可借鉴轻量交互与恢复阅读状态，项目为 GPL-3.0。
