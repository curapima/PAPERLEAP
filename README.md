<div align="center">
  <img src="docs/images/app-icon.png" width="120" height="120" alt="PAPERLEAP 圆角图标" />
  <h1>PAPERLEAP</h1>
  <p><strong>从纸面，跃入故事。</strong></p>
  <p>把本地收藏与在线连载，放进同一个 Windows 漫画阅读器。</p>
  <p>
    <a href="https://github.com/curapima/PAPERLEAP/releases/latest"><img src="https://img.shields.io/github/v/release/curapima/PAPERLEAP?style=flat-square&color=ee8f9e" alt="最新版本" /></a>
    <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-86b5cf?style=flat-square" alt="Windows 10 / 11" />
    <img src="https://img.shields.io/badge/.NET-8-b2a0d4?style=flat-square" alt=".NET 8" />
    <a href="LICENSE"><img src="https://img.shields.io/badge/Code-MIT-9abfa8?style=flat-square" alt="代码 MIT 许可" /></a>
  </p>
  <p><a href="https://github.com/curapima/PAPERLEAP/releases/latest"><strong>下载最新版</strong></a> · <a href="docs/user-guide.md">使用指南</a> · <a href="CHANGELOG.md">更新记录</a> · <a href="https://github.com/curapima/PAPERLEAP/issues">反馈问题</a></p>
</div>

---

## 一打开，就接着读

PAPERLEAP 是一款基于 .NET 8 与 WPF 的 Windows 漫画阅读器。用封面整理收藏，用阅读进度找回故事；单页、双页、日漫右到左阅读与全屏模式，都在同一个轻量界面里。

| 收藏放在本地 | 连载随时续读 | 阅读顺手自然 |
| :--- | :--- | :--- |
| PDF、图片、文件夹、ZIP / CBZ / 7Z | 多漫画源搜索、章节目录与在线书架 | 单双页、LTR / RTL、封面单独显示 |
| 文件夹逐层浏览，页序自然排序 | 自动记录章节与页码，首页继续阅读 | 滚轮翻页、无级缩放、全屏阅读 |
| 同目录漫画按顺序连续阅读 | 章节下载、暂停后续传、离线复用 | 后台渲染、页面预加载、内存预算缓存 |

## 界面一览

![PAPERLEAP 在线书库](docs/images/library.png)

<p align="center"><sub>实际应用界面 · 截图使用测试书目演示，不包含发行包内置漫画。</sub></p>

<details>
<summary>展开查看章节目录</summary>

![章节目录与下载管理](docs/images/chapters.png)

</details>

## 下载与开始

1. 在 [Releases](https://github.com/curapima/PAPERLEAP/releases/latest) 下载 **PAPERLEAP-win-x64.zip**。
2. 解压整个压缩包，运行 **PAPERLEAP.exe**。
3. 点击「添加书库」选择漫画目录，或打开「在线书库」搜索作品。

**系统要求：Windows 10 / 11，x64。** 发行包内置 .NET 运行时，无需额外安装。当前发行包尚未代码签名。

也可以直接拖入文件，或按 `Ctrl + O` 打开。支持 JPG / JPEG、PNG、BMP、GIF、TIFF，以及 PDF 和 ZIP / CBZ / 7Z 漫画包。

<details>
<summary>下载校验与旧版升级</summary>

发布页提供 `SHA256SUMS.txt`。在 PowerShell 中运行下列命令，将结果与校验文件比较：

```powershell
Get-FileHash .\PAPERLEAP-win-x64.zip -Algorithm SHA256
```

PAPERLEAP 原名 ComicAgain。首次启动会从 `%LOCALAPPDATA%\ComicAgain` 导入书库、进度、在线书架及兼容缓存到 `%LOCALAPPDATA%\PAPERLEAP`，保留原始数据且不覆盖新目录已有文件。第三方源插件需要重新编译并安装。详情见[使用指南](docs/user-guide.md)。

</details>

## 在线书库与离线阅读

浏览封面、搜索漫画、打开章节、收藏到书架；读过的漫画会出现在首页「继续阅读」，无需先收藏。返回书库时保留浏览位置，连读会在同一章节分组内切换到下一章。

- **内置漫画源：** Komiic / 中国区、拷贝漫画、再漫画、包子漫画、漫画柜、MangaBZ、漫画人、DM5 动漫屋、CCC 追漫台、MangaDex。
- **下载后再读：** 在章节页的「下载与管理」下载本章或本组。已下载页支持续传，离线文件不会被临时缓存自动清理。
- **账号与设置：** 支持部分漫画源的账号登录或令牌配置，凭据使用 Windows 当前用户加密。
- **可扩展：** 支持独立漫画源插件，见[插件开发文档](docs/online-sources.md)。

图源可用性受原站、地区、账号权限和限流影响。**漫画堆目前仅保留待恢复入口，不可用。** 各源验证范围见[图源说明](docs/additional-sources.md)，下载和缓存规则见[缓存与账号](docs/online-cache.md)。本项目不附带漫画内容。

## 常用操作

| 操作 | 快捷键 / 方式 |
| :--- | :--- |
| 打开漫画 | `Ctrl + O`，或拖入文件 / 文件夹 |
| 下一页 | `Space` / `PageDown` / 滚轮向下 |
| 上一页 | `Shift + Space` / `PageUp` / 滚轮向上 |
| 方向翻页 | `←` / `→`，按普通 / 日漫顺序切换 |
| 缩放 | `Ctrl + 滚轮` / `+` / `-` |
| 滚动放大后的页面 | `Shift + 滚轮` |
| 重试失败的在线页面 | `F5` |

全屏时点击中央区域显示或收起工具栏，点击两侧翻页。更多说明见[完整使用指南](docs/user-guide.md)。

支持 Xbox / XInput 手柄，通过 USB、蓝牙或无线适配器连接后自动识别，无需键盘映射。`LB / RB` 前后翻页，方向键在书库中选择、阅读时左右翻页，`A` 确认 / 下一页，`B` 返回，摇杆滚动，`LT / RT` 缩放，`Menu` 全屏；完整映射见[手柄操作](docs/user-guide.md#xbox-手柄)。窗口顶部显示连接状态，切换到其他程序或打开对话框时暂停手柄响应。

## 开发与构建

需要 Windows 10 / 11 与 .NET 8 SDK。

```powershell
git clone https://github.com/curapima/PAPERLEAP.git
cd PAPERLEAP
dotnet restore
dotnet run --project src/PAPERLEAP/PAPERLEAP.csproj
```

运行测试：`dotnet test`。生成正式交付包：

```powershell
.\package.ps1
```

脚本执行 Release 测试后生成自包含 Windows x64 包，固定交付路径为 `artifacts/latest/PAPERLEAP.exe`；同时输出 `artifacts/PAPERLEAP-win-x64.zip` 和 `artifacts/SHA256SUMS.txt`。

| 文档 | 内容 |
| :--- | :--- |
| [使用指南](docs/user-guide.md) | 本地阅读、在线操作、升级与性能细节 |
| [架构设计](docs/architecture.md) | 渲染、调度与缓存的设计取舍 |
| [在线书架](docs/online-bookshelf.md) | 收藏、进度与数据持久化 |
| [漫画源开发](docs/online-sources.md) | 扩展接口与插件打包 |
| [贡献约定](AGENTS.md) | 项目结构、代码风格与验证要求 |

## 开源与致谢

代码采用 [MIT 许可证](LICENSE)。依赖声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。图标基于项目维护者提供的插画制作，插画权利归原权利人所有，不包含在代码的 MIT 授权中。

欢迎通过 [Issue](https://github.com/curapima/PAPERLEAP/issues) 提交问题和建议，也欢迎贡献代码与漫画源。
