# 阅读内核架构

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

## SPANV2 黑白漫画降噪

`ReaderViewModel` 将 `SpanDenoiser.Apply` 注入前台和预取的 `PageRenderService`。仅有 `AiDenoise` 标记的整页走此路径。初次阅读先请求普通预览，完整渲染在文档锁外、写入缓存前处理。原图、传统锐化、AI 页面分开缓存。模型按需加载，进程共用一个串行 DirectML 会话。被取消的任务会在分块之间退出。缺少可用推理设备时显示原图，不会在 CPU 上执行模型。

`Assets/spanv2-denoise.onnx` 内嵌灰度预处理、Team 22 SPANV2_ESR_C2、4× 到 2× 平均池化、笔画保护和网点混合。每块输入是 384 × 384 像素及四周各 24 像素上下文，页边镜像填充，模型只返回中间 768 × 768 像素。双三次插值用四相卷积实现，避免算子回退。模型输入和输出均为 Gray8，输出以冻结位图交给 WPF，按原有页面几何显示。每边上限 8192，输入上限 4194304 像素，超限、彩页及透明页保留原渲染结果。

## 黑白增强

阅读器用同一份 `PageLayoutSettings` 为当前页、本地预取和在线预取构造 `RenderRequest.ForReader`。默认模式仍按 128 像素分档。开启黑白增强后，整页请求按显示器的实际像素取整，减少 WPF 二次缩放。只有目标高度和页面比例推算的高度相差不超过 2 像素时才对齐高度，避免拉伸首屏预览和尺寸未知的页面。缓存键包含增强标记与目标宽高。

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
