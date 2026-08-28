# 阅读内核架构

## 结论

首版采用 `.NET 8 + WPF + PDFiumCore/PDFium`，先服务 Windows 桌面端。PDFium 提供成熟的 PDF 兼容性和原生渲染性能，WPF 提供稳定的 DirectX 合成、输入和窗口体系。核心领域模型与 WPF 控件分离，未来可复用到 Avalonia、WinUI 或其他前端。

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
      └─ ComicAgain.Core
          ├─ RenderRequest（整页或区域、用途、优先级、渲染参数）
          ├─ PageRenderService（调度、合并、取消、缓存）
          ├─ DocumentSnapshot（不可变页面元数据）
          └─ IPagedDocument
              └─ ComicAgain.Pdfium / 未来 worker 后端
```

`ComicAgain.Core` 目标框架为普通 `net8.0`，不引用 WPF。`IPagedDocument` 是后端扩展点，PDFium 隔离进程、其他 PDF 引擎或测试后端可以在不改调度器和前端的情况下替换。

## 当前并发模型

PDFium 的公开嵌入接口不应假设同一文档可被任意并发调用，因此当前后端仍使用单个原生文档访问通道。区别是请求不再各自创建 `Task.Run` 后争抢锁，而是进入固定 worker 的四级优先级队列。请求按完整渲染键合并；可见请求可以提升已有预取请求的优先级。

文档打开时只同步读取页数和封面尺寸，不再逐页打开整本 PDF。用户翻到尚未扫描的页面时会优先读取该页尺寸；首屏获得 250ms 的独占启动窗口后，后台再从前往后渐进补全其余页面元数据。后台每页之间主动让出时间片，并在可见页等待渲染时暂停，避免元数据预热反过来拖慢阅读。

WPF 首屏绕过常规布局防抖，先提交最大 768px 宽的预览位图，让用户尽快进入书本；随后升级为当前显示器所需的完整 DPI。所有布局请求通过单一异步通道合并，渲染期间发生的尺寸变化只会排队一次后续布局，不会重入并连续取消无法中断的 PDFium 原生调用。

缓存默认取运行环境可用内存的约六分之一，并限制在 512 MB–2 GB。可见结果标记为 Protected、预取为 Normal、后台结果为 Transient；超预算时先淘汰低保留等级，再按 LRU 淘汰。缓存键包含页码、分桶宽度、页面区域、渲染标志和背景色。

产品化阶段建议增加独立渲染 worker 进程池：每个 worker 持有自己的文档句柄，主进程通过共享内存接收 BGRA/tile。这样既能安全并行双页与预取，也能隔离畸形 PDF 导致的 native crash。

## 下一阶段性能路线

1. 加入前后各一屏的优先级预取队列，输入发生时抢占预取。
2. 缩放手势期间复用已有纹理，手势结束后再提交高分辨率渲染。
3. 超过 4K 或高倍率时使用 512/1024 像素 tile，避免整页巨大位图。
4. 将 worker 移到隔离进程，并允许 2–4 个并行实例。
5. 建立 100 本真实漫画语料的基准：首屏时间、P95 翻页、峰值内存、缓存命中率、4K 缩放清晰耗时。

## 参考项目与许可

- [PDFium](https://pdfium.googlesource.com/pdfium/)：BSD 风格许可，Chromium 使用的 PDF 引擎。
- [PDFiumCore](https://github.com/Dtronix/PDFiumCore)：Apache-2.0 的 .NET P/Invoke 绑定，携带 Windows/macOS/Linux 原生二进制。
- [Qt PDF](https://doc.qt.io/qt-6/qtpdf-index.html)：PDFium 上的完整异步查看器组件，可借鉴请求队列与页面模型。
- [MuPDF](https://mupdf.readthedocs.io/en/latest/)：高性能实现与显示列表并行方案，AGPL/商业双许可。
- [PDF.js](https://github.com/mozilla/pdf.js)：Apache-2.0，适合作为未来 Web 端后端。
- [SumatraPDF](https://github.com/sumatrapdfreader/sumatrapdf)：成熟 Windows 阅读器，可借鉴轻量交互与恢复阅读状态，项目为 GPL-3.0。
