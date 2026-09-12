# 阅读内核架构

## 结论

首版采用 `.NET 8 + WPF + PDFiumCore/PDFium`，先服务 Windows 桌面端。PDFium 提供成熟的 PDF 兼容性和原生渲染性能，WPF/WIC 解码图片文件、图片目录与 ZIP/CBZ/7Z 中的页面；两类后端统一输出 BGRA 页面。核心领域模型与 WPF 控件分离，未来可复用到 Avalonia、WinUI 或其他前端。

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

## 当前并发模型

PDFium 的公开嵌入接口不应假设同一文档可被任意并发调用，因此当前后端仍使用单个原生文档访问通道。区别是请求不再各自创建 `Task.Run` 后争抢锁，而是进入固定 worker 的四级优先级队列。请求按完整渲染键合并；可见请求可以提升已有预取请求的优先级。

文档打开时只同步读取页数和封面尺寸，不再逐页打开整本 PDF。翻页重建跨页时只读取尺寸快照，不调用可能等待文档锁、磁盘或解压的 `GetPageSize`。尚未扫描的页面先使用占位尺寸，后台渲染完成后用真实尺寸立即校正布局；首屏获得 250ms 的独占启动窗口后，后台再从前往后渐进补全其余页面元数据。后台每页之间主动让出时间片，并在可见页等待渲染时暂停。

图片目录与 ZIP/CBZ/7Z 内部均按完整相对路径自然排序。压缩条目流在读取单页时转换成可寻址流以满足 WIC，同时设置 100,000 页和单图片 512 MB 的边界；打开阶段只解码封面元数据，后续页面按需读取，因此不会一次性解压整本漫画。7Z 通过 SharpCompress 的随机访问 Archive API 读取，固实压缩包中的靠后页面可能需要额外解码时间。

WPF 首屏绕过常规布局防抖，先提交最大 768px 宽的预览位图，让用户尽快进入书本；随后升级为当前显示器所需的完整 DPI。所有布局请求通过单一异步通道合并，渲染期间发生的尺寸变化只会排队一次后续布局，不会重入并连续取消无法中断的 PDFium 原生调用。

键盘和按钮翻页也绕过 90ms 防抖，并在输入处理时直接设置页面几何、启动 190ms 动画。动画不等待网络、双页全部完成或后续清晰度升级；缓存页直接显示，其余页面独立显示加载/失败状态。过时的渲染结果不能覆盖当前跨页。BGRA 到冻结 `BitmapSource` 的首次转换在后台完成；图片就绪后隐藏加载控件，避免被图片遮住的进度条持续动画并使整页位图缓存失效。

在线后端声明支持主动取消和并行渲染，前台使用两个 worker。最后一个消费者离开后，进行中的 HTTP 请求会收到取消信号，释放队列；本地原生后端仍保留已开始的调用及其缓存结果。同一请求仍合并多个消费者，取消其中一个不影响其他消费者。预下载的下一跨页刚成为当前页时继续下载，利用共享磁盘缓存交接，避免丢掉已下载的数据。

缓存默认取运行环境可用内存的约六分之一，并限制在 512 MB–2 GB。可见结果标记为 Protected、预取为 Normal、后台结果为 Transient；超预算时先淘汰低保留等级，再按 LRU 淘汰。每个保留等级使用独立 LRU 链，淘汰不再扫描整个缓存。当前页完成后立即使用独立文档预取下一跨页；前台和预取共用 `PageLayoutSettings`，根据各自跨页的页数、比例、视口、缩放和 DPI 计算宽度，再交给调度器分桶，不再从已分桶宽度反推显示高度。缓存键包含页码、分桶宽度、页面区域、渲染标志和背景色。

产品化阶段建议增加独立渲染 worker 进程池：每个 worker 持有自己的文档句柄，主进程通过共享内存接收 BGRA/tile。这样既能安全并行双页与预取，也能隔离畸形 PDF 导致的 native crash。

## 下一阶段性能路线

1. 缩放手势期间复用已有纹理，手势结束后再提交高分辨率渲染。
2. 超过 4K 或高倍率时使用 512/1024 像素 tile，避免整页巨大位图。
3. 将 worker 移到隔离进程，并允许 2–4 个并行实例。
4. 为超大书库增加虚拟化换行面板，只实例化视口附近的封面卡片。
5. 建立 100 本真实漫画语料的基准：首屏时间、P95 翻页、峰值内存、缓存命中率、4K 缩放清晰耗时。

## 参考项目与许可

- [PDFium](https://pdfium.googlesource.com/pdfium/)：BSD 风格许可，Chromium 使用的 PDF 引擎。
- [PDFiumCore](https://github.com/Dtronix/PDFiumCore)：Apache-2.0 的 .NET P/Invoke 绑定，携带 Windows/macOS/Linux 原生二进制。
- [Qt PDF](https://doc.qt.io/qt-6/qtpdf-index.html)：PDFium 上的完整异步查看器组件，可借鉴请求队列与页面模型。
- [MuPDF](https://mupdf.readthedocs.io/en/latest/)：高性能实现与显示列表并行方案，AGPL/商业双许可。
- [PDF.js](https://github.com/mozilla/pdf.js)：Apache-2.0，适合作为未来 Web 端后端。
- [SumatraPDF](https://github.com/sumatrapdfreader/sumatrapdf)：成熟 Windows 阅读器，可借鉴轻量交互与恢复阅读状态，项目为 GPL-3.0。
