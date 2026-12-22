# Third-party notices

PAPERLEAP source code is licensed under MIT. Bundled dependencies retain their own licenses and copyright notices.

The native Windows release bundles Go, MyGo and the Go modules listed in `src/reader/go.mod`, together with PDFium, ONNX Runtime, DirectML and the image enhancement models. The build includes dependency licenses and notices in the executable as `NOTICES.txt`. PDFiumCore, SharpCompress, SkiaSharp, AngleSharp and the .NET runtime below apply to the legacy WPF build.

The Android APK uses SharpCompress, AngleSharp, BitMiracle.LibTiff.NET, ONNX Runtime, both image enhancement models, .NET 10 for Android and its Mono runtime. Their licenses and notices are included under `assets/licenses/` in the APK. PDF and non-TIFF image decoding use Android framework APIs.

| Component | Version | License / included notice |
| --- | --- | --- |
| PDFiumCore | 153.0.7999 | Apache-2.0; `licenses/PDFiumCore.txt` |
| PDFium native binary (bblanchon.PDFium.Win32) | 153.0.7999, Chromium 7999 | PDFium BSD-style license and bundled dependency notices in `licenses/PDFium/` |
| SharpCompress | 0.50.4 | MIT and additional notices in `licenses/SharpCompress.txt` |
| SkiaSharp | 3.119.4 | MIT (SkiaSharp) and BSD-3-Clause (Google Skia); `licenses/SkiaSharp.txt` |
| AngleSharp | 1.8.1 | MIT; `licenses/AngleSharp.txt` |
| [BitMiracle.LibTiff.NET](https://bitmiracle.github.io/libtiff.net/help/articles/license.html) | 2.4.660 | BSD and additional notices in `licenses/LibTiff.NET.txt` |
| Microsoft.ML.OnnxRuntime (Android) | 1.24.4 | `licenses/ONNXRuntime.txt` and `licenses/ONNXRuntime-Notices.txt` |
| SPANV2_ESR_C2, [NTIRE 2026 Team 22](https://github.com/Amazingren/NTIRE2026_ESR/blob/main/model_zoo/team22_spanv2_c2.pth) | Converted to FP16 ONNX with grayscale filtering and 2x output | Repository license in `licenses/NTIRE2026_ESR.txt` |
| Microsoft.ML.OnnxRuntime.DirectML | 1.24.4 | `licenses/ONNXRuntime.txt` and `licenses/ONNXRuntime-Notices.txt` |
| Microsoft.AI.DirectML | 1.15.4 | `licenses/DirectML.txt` and `licenses/DirectML-Notices.txt` |
| .NET runtime / Windows Desktop runtime | 8.0.1 | MIT and third-party notices in `licenses/dotnet/` |

Sources: [PDFiumCore](https://github.com/Dtronix/PDFiumCore), [PDFium binary distribution](https://github.com/bblanchon/pdfium-binaries/releases/tag/chromium/7999), [SharpCompress](https://github.com/adamhathcock/sharpcompress), [SkiaSharp](https://github.com/mono/SkiaSharp), [.NET](https://github.com/dotnet/runtime), [WPF](https://github.com/dotnet/wpf).

This package contains no manga files. Online sources are independent services; their content is not licensed by PAPERLEAP's MIT license.

The additional source adapters independently implement public website protocols, with reference to [Keiyoushi source implementations](https://github.com/keiyoushi/extensions-source), the websites' own pages, and [MangaDex API documentation](https://api.mangadex.org/docs/). No third-party extension JavaScript is executed or bundled. MangaDex chapter groups display the source's scanlation-group credits. MangaDex API usage requires attribution, honoring group removal requests, and a noncommercial, ad-free client.
