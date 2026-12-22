<div align="center">
  <img src="docs/images/app-icon.png" width="120" height="120" alt="PAPERLEAP 圆角图标" />
  <h1>PAPERLEAP</h1>
  <p><strong>从纸面，跃入故事。</strong></p>
  <p>在 Windows 和 Android 上阅读本地收藏与在线连载。</p>
  <p>
    <a href="https://github.com/curapima/PAPERLEAP/releases/latest"><img src="https://img.shields.io/github/v/release/curapima/PAPERLEAP?style=flat-square&color=ee8f9e" alt="最新版本" /></a>
    <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-86b5cf?style=flat-square" alt="Windows 10 / 11" />
    <img src="https://img.shields.io/badge/Android-8.0%2B%2064bit-9abfa8?style=flat-square" alt="Android 8.0 及以上 64 位" />
    <img src="https://img.shields.io/badge/MyGo-Native-b2a0d4?style=flat-square" alt="MyGo Native" />
    <a href="LICENSE"><img src="https://img.shields.io/badge/Code-MIT-9abfa8?style=flat-square" alt="代码 MIT 许可" /></a>
  </p>
  <p><a href="https://github.com/curapima/PAPERLEAP/releases/latest"><strong>下载最新版</strong></a> · <a href="docs/user-guide.md">使用指南</a> · <a href="CHANGELOG.md">更新记录</a> · <a href="https://github.com/curapima/PAPERLEAP/issues">反馈问题</a></p>
</div>

---

## 一打开，就接着读

PAPERLEAP 的 Windows 版使用 Go 与 MyGo Native UI，Android 版使用 .NET 和原生触控界面。两端支持本地与在线书库、章节下载、单双页、从右向左阅读、漫画高清和 AI 降噪，各自保存书架和进度。

| 收藏放在本地 | 连载随时续读 | 阅读顺手自然 |
| :--- | :--- | :--- |
| PDF、图片、文件夹、ZIP / CBZ / 7Z | 多漫画源搜索、章节目录与在线书架 | 单双页、LTR / RTL、封面单独显示 |
| 文件夹逐层浏览，页序自然排序 | 自动记录章节与页码，首页继续阅读 | 滚轮翻页、无级缩放、全屏阅读 |
| 同目录漫画按顺序连续阅读 | 章节下载、暂停后续传、离线复用 | 后台渲染、页面预加载、内存预算缓存 |

## 界面一览

![PAPERLEAP 原生双页阅读](docs/images/reader.png)

![PAPERLEAP 在线书库](docs/images/native-library.png)

<p align="center"><sub>实际应用界面 · 截图使用测试样书《山海线》和模拟书目。</sub></p>

<details>
<summary>展开查看章节目录</summary>

![章节目录与下载管理](docs/images/native-chapters.png)

</details>

## 下载与开始

**Android 8.0 及以上（64 位）** 在手机或平板上下载 [PAPERLEAP.apk](https://github.com/curapima/PAPERLEAP/releases/latest/download/PAPERLEAP.apk) 后点开安装。以后可点首页「新版」或「… → 检查安卓更新」，在应用内下载并确认安装。使用「本地书库」添加漫画总目录，或从在线章节页长按下载。构建、手势、图源与离线续传见[安卓版使用说明](docs/android.md)。

<p align="center">
  <img src="docs/images/android-home.png" width="27%" alt="Android 手机首页" />
  <img src="docs/images/android-fullscreen.png" width="27%" alt="Android 全屏试读" />
  <img src="docs/images/android-settings.png" width="27%" alt="Android 阅读设置" />
</p>

**Windows 10 / 11** 的安装、快捷键和更新流程如下。

1. 在 [Releases](https://github.com/curapima/PAPERLEAP/releases/latest) 下载 **PAPERLEAP.exe**。
2. 运行 **PAPERLEAP.exe**。
3. 点击「添加书库」选择漫画目录，或打开「在线书库」搜索作品。

以后可直接点击顶部「检查更新」。发现新版时，选择「下载更新」，下载完成后点击「重启并更新」。启动时会自动检查正式版，可在更新面板中关闭。

**系统要求：Windows 10 / 11，x64。** 只需一个 EXE，无需安装 .NET、Go 或 WebView2。当前发行包尚未代码签名。

也可以直接拖入文件，或按 `Ctrl + O` 打开。支持 JPG / JPEG、PNG、WebP、BMP、GIF、TIFF，以及 PDF 和 ZIP / CBZ / 7Z 漫画包。

<details>
<summary>旧版升级</summary>

PAPERLEAP 原名 ComicAgain。首次启动会从 `%LOCALAPPDATA%\ComicAgain` 导入书库、进度、在线书架及兼容缓存到 `%LOCALAPPDATA%\PAPERLEAP`，保留原始数据且不覆盖新目录已有文件。原来的 `.Source.dll` 可使用[可选适配工具](tools/SourceAdapter/README.md)包装成独立插件。运行这些插件需要 .NET 8。

</details>

## 在线书库与离线阅读

浏览封面、搜索漫画、打开章节、收藏到书架；读过的漫画会出现在首页「继续阅读」，无需先收藏。返回书库时保留浏览位置，连读会在同一章节分组内切换到下一章。

- **内置漫画源：** Komiic / 中国区、拷贝漫画、再漫画、包子漫画、漫画柜、MangaBZ、漫画人、DM5 动漫屋、CCC 追漫台、MangaDex、GoDa 漫画、漫客栈、咚漫漫画、WeebCentral 和 Rawkuma。
- **下载后再读：** 在章节页的「下载与管理」下载本章或本组。已下载页支持续传，离线文件不会被临时缓存自动清理。
- **账号与设置：** 支持部分漫画源的账号登录或令牌配置，凭据使用 Windows 当前用户加密。
- **可扩展：** 支持独立漫画源插件，见[插件开发文档](docs/native-sources.md)。

图源可用性受原站、地区、账号权限和限流影响。各源验证范围见[图源说明](docs/additional-sources.md)，下载和缓存规则见[缓存与账号](docs/online-cache.md)。

## 常用操作

| 操作 | 快捷键 / 方式 |
| :--- | :--- |
| 打开漫画 | `Ctrl + O`，或拖入文件 / 文件夹 |
| 下一页 | `Space` / `PageDown` / 滚轮向下 |
| 上一页 | `Shift + Space` / `PageUp` / 滚轮向上 |
| 方向翻页 | `←` / `→`，按普通 / 日漫顺序切换 |
| 目录抽屉 / 快速跳页 | `B` / `G` |
| 单双页 / 翻页方向 / 封面独立 | `M` / `R` / `C` |
| 切换适配方式 / 重置缩放 | `F` / `0` |
| 切换全屏 / 快捷键指南 | `F11` / `F1` |
| 缩放 | `Ctrl + 滚轮` / `+` / `-` |
| 切换漫画高清与原图（黑白、彩色） | `H` |
| 滚动放大后的页面 | `Shift + 滚轮` 横向平移 |
| 重试失败的在线页面 | `F5` |

全屏时点击中央区域显示或收起工具栏，点击两侧翻页。更多说明见[完整使用指南](docs/user-guide.md)。

支持 Xbox / XInput 手柄，通过 USB、蓝牙或无线适配器连接后自动识别，无需键盘映射。`LB / RB` 前后翻页，方向键在书库中选择、阅读时左右翻页，`A` 确认 / 下一页，`B` 返回，摇杆滚动，`LT / RT` 缩放，`Menu` 全屏；完整映射见[手柄操作](docs/user-guide.md#xbox-手柄)。窗口顶部显示连接状态，切换到其他程序或打开对话框时暂停手柄响应。

## 开发与构建

桌面版开发需要 Windows 10 / 11 x64 和 Go 1.27.3 或更高版本。主程序和测试位于 [src/reader](src/reader/README.md)。Go 模块锁定 MyGo v1.0.0-beta.14。安卓工程位于 [src/PAPERLEAP.Android](src/PAPERLEAP.Android)，准备[安卓构建环境](docs/android.md#构建与验证)后用 `.\package.ps1 -Android` 同时生成两端安装文件。

```powershell
.\src\reader\test.ps1
Push-Location src\reader
go run ./cmd/paperleap
Pop-Location
```

正式打包在仓库根目录执行以下命令。

```powershell
.\package.ps1
```

脚本校验原生依赖，执行 Go 测试与 PDFium、DirectML 集成测试，再将 EXE、图标、依赖、模型和许可证合成单个 `artifacts/latest/PAPERLEAP.exe`。可用 `-Go` 指定 go.exe。旧版 WPF 工程保留用于回归对照，独立运行 `dotnet test` 不会更新交付包。

| 文档 | 内容 |
| :--- | :--- |
| [使用指南](docs/user-guide.md) | 本地阅读、在线操作、升级与性能细节 |
| [架构设计](docs/architecture.md) | 渲染、调度与缓存的设计取舍 |
| [在线书架](docs/online-bookshelf.md) | 收藏、进度与数据持久化 |
| [漫画源开发](docs/native-sources.md) | 扩展接口与插件打包 |
| [贡献约定](AGENTS.md) | 项目结构、代码风格与验证要求 |

## 开源与致谢

代码采用 [MIT 许可证](LICENSE)。依赖声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。图标基于项目维护者提供的插画制作，插画权利归原权利人所有，不包含在代码的 MIT 授权中。

欢迎通过 [Issue](https://github.com/curapima/PAPERLEAP/issues) 提交问题和建议，也欢迎贡献代码与漫画源。
