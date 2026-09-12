# PAPERLEAP

**从纸面，跃入故事。**

面向日漫的高性能 Windows 漫画阅读器原型。支持 PDF、常见图片、图片文件夹和 ZIP/CBZ/7Z 漫画包，并已打通右到左单双页编排、后台渲染、可取消请求、按内存预算淘汰的页面缓存、HiDPI 和无级缩放。

## 下载

前往 [GitHub Releases](https://github.com/curapima/PAPERLEAP/releases/latest) 下载 `PAPERLEAP-win-x64.zip`，解压后运行 `PAPERLEAP.exe`。适用于 Windows 10/11 x64，已内置 .NET 运行时，无需另行安装。发行包暂未进行代码签名。

校验文件为 `SHA256SUMS.txt`，可用 `Get-FileHash .\PAPERLEAP-win-x64.zip -Algorithm SHA256` 核对。

## 从旧版升级

PAPERLEAP 原名 ComicAgain。首次启动时，自动从 `%LOCALAPPDATA%\ComicAgain` 导入书库、阅读进度、在线书架、封面及加密源设置到 `%LOCALAPPDATA%\PAPERLEAP`。原始数据保留，新目录内已有文件不会被覆盖。迁移完成后不会反复导入；可重新下载的图片缓存不迁移。

第三方插件需要重新引用 `PAPERLEAP.Online` 编译，并放入新插件目录；旧版插件不会自动导入。

## 运行

要求 Windows 10/11 与 .NET 8 SDK：

```powershell
dotnet restore
dotnet run --project src/PAPERLEAP/PAPERLEAP.csproj
```

也可以把 PDF、图片、ZIP/CBZ/7Z 或图片文件夹路径作为启动参数：

```powershell
dotnet run --project src/PAPERLEAP/PAPERLEAP.csproj -- "D:\Manga\book.pdf"
```

## 唯一交付包

项目只认一个对外使用的最新包：

```text
artifacts/latest/PAPERLEAP.exe
```

需要更新软件包时，只在仓库根目录运行：

```powershell
.\package.ps1
```

脚本会先执行 Release 测试，再用新的 Windows x64 单文件版本整体替换 `artifacts/latest`。因此无需比较文件日期，也不要从 `src/**/bin/Debug` 或 `src/**/bin/Release` 中取程序；这些目录只是开发时自动产生的临时编译文件。Debug 仅供开发调试，Release 仅由打包脚本使用，对外交付永远以 `artifacts/latest/PAPERLEAP.exe` 为准。

## 操作

- 点击“添加书库”选择一个本地目录；书库始终作为文件夹入口，可以逐层进入任意深度的子目录。
- 当前目录中的 PDF、ZIP/CBZ/7Z 各自显示为一本书；包含图片的文件夹按一本漫画显示，页序采用自然文件名排序。支持 JPG/JPEG、PNG、BMP、GIF 与 TIFF。
- 同一文件夹中的漫画按自然文件名顺序连续阅读。播放器只加载当前一本，到末页才打开下一本，不会把全部卷合并成一个超长文档。
- 将 PDF、图片、图片文件夹或 ZIP/CBZ/7Z 拖入窗口，或按 `Ctrl+O`。
- 日漫模式下，`←` / `Space` / `PageDown` 阅读下一页，`→` / `PageUp` 返回上一页。
- `Ctrl + 鼠标滚轮` 或 `+` / `-` 缩放。
- 阅读区滚轮向下翻到下一页、向上返回上一页，动画跟随普通／日漫顺序；连续同向滚动每 190ms 最多翻一次，反向滚动立即响应。按住 Shift + 滚轮可滚动放大后的页面，书架滚动不受影响。
- 单页、双页、封面单独显示、LTR/RTL 可即时切换。
- 左右方向键或点击阅读区左右两侧翻页：普通顺序右侧为下一页（页面向左滑动），日漫 RTL 左侧为下一页（页面向右滑动），上一页动画反向。新旧页面同步滑动 190ms；缓存页直接显示，未加载的页面显示加载状态，图片就绪后逐页填入。
- PageDown / 空格进入下一页，PageUp / Shift + 空格返回上一页。全屏时点击中央区域显示或收起工具栏，点击两侧翻页；滚动条和进度条保持原有操作。

## 在线漫画

- 点击标题栏的“在线漫画”，在漫画源下拉框选择“Komiic”（`https://komiic.com/`）或“Komiic（中国区）”（`https://komiic.cc/`），浏览热门漫画或输入名称搜索。两条线路同时内置，首次打开优先显示中国区；查询、正文图片和 Referer 随所选线路切换。
- 同时内置“拷贝漫画”和“再漫画”。拷贝按章节分组获取完整分页目录；再漫画保留全部章节分组。搜索、章节阅读与本地在线书架共用现有操作。
- 选中拷贝或再漫画后，点击右上角“源设置”可修改 API 地址、填写可选的 Authorization 登录令牌（拷贝为 `Token …`，再漫画为 `Bearer …`，也接受不含前缀的令牌）。留空使用游客模式，保存后立即刷新；“恢复默认”会在保存时清空令牌并恢复默认线路。
- 源设置以 Windows 当前用户加密，保存于 `%LOCALAPPDATA%\PAPERLEAP\source-settings`。令牌只发给所配置的 API，不发给图片 CDN。部分章节受账号等级或购买权限限制，程序会显示原因；本版不提供原站书架同步或自动网页登录。
- 选择漫画后，可在“连载章节 / 单行本”之间切换，双击章节或点击“开始阅读”。
- 在漫画详情点击“加入书架”，书库首页的“在线书架”会保存封面和来源；卡片按最近阅读排序。点击卡片或“继续阅读”可恢复章节和页码，“选章节”打开该漫画的目录，无需重新搜索。
- 阅读进度在本机自动保存，关闭程序后仍可恢复。移出书架保留进度，并提供撤销；再次加入同一来源的同一本漫画不会重复。书架记录及封面独立于可淘汰的图片缓存，断网时仍能浏览书架。
- 在线章节使用现有阅读器，支持单双页、RTL、缩放和翻页；到末页再翻页会打开下一章，同样可以从首页向前返回上一章。连续阅读只在同一章节分组内进行。
- 阅读时再次点击“在线漫画”可以选择章节。网络错误后可重试打开章节；页面加载失败按 `F5` 重试。
- 图片按需下载，前台和预加载共享缓存。缓存位于 `%LOCALAPPDATA%\PAPERLEAP\online-cache`，默认上限 1 GB。
- 当前 Komiic 插件使用游客访问，不提供账户登录或云端阅读进度同步；原站的访问限制仍然适用。打开未缓存的章节需要网络。
- 书架数据位于 `%LOCALAPPDATA%\PAPERLEAP\online-shelf.json`，保留上一版 `.bak` 备份；小封面位于同目录的 `shelf-covers`。更多设计说明见 [在线书架](docs/online-bookshelf.md)。
- 在在线窗口点击“插件目录”，将独立漫画源插件放入其中并重启程序即可加载。扩展接口、插件打包和更新方式见 [漫画源插件开发](docs/online-sources.md)。

## 性能设计

- 打开阶段只读取页数和封面尺寸，先显示首屏；翻页在界面线程只读取现有尺寸快照，真实尺寸由后台渲染和渐进预热补全，避免等待文档锁或解压。
- ZIP/CBZ/7Z 只在渲染当前页时读取该张图片，不会把整本漫画一次性展开到磁盘。
- 固定渲染 worker 使用四级优先级队列；当前视口可以越过排队中的后台/预取任务，相同请求只执行一次。
- 快速翻页、缩放或调整窗口时，无等待者的排队请求会被取消；已跳过页面的在线下载也会取消，正在执行的原生调用则完成当前一页并保留缓存。刚成为可见页的预加载下载会继续复用。
- 翻页绕过 90ms 的窗口布局防抖，图片下载和清晰度升级不再延迟翻页动画；在线双页最多并行加载两张图片。
- 下一跨页预加载与前台共用布局计算，避免单双页切换、DPI 和宽度分桶引起缓存不匹配；WPF 位图在后台创建并冻结，已加载页面停止加载动画。
- 首次进入书本不等待布局防抖，先渲染最大 768px 的快速预览，再在合并后的单一布局通道中升级到完整 DPI，避免布局重入反复浪费原生渲染。
- 渲染宽度按 128 像素分桶，避免窗口每变动一个像素就重新渲染。
- 页面缓存按可用内存自动分配 512 MB–2 GB；可见页、预取页、后台页使用不同保留等级，并记录命中率和淘汰次数。
- 单张整页位图限制为 3600 万像素，避免极端缩放瞬间吃掉数百 MB；更高倍率将在后续 tile 渲染中解决。
- 内核已支持归一化页面区域渲染，为高倍率 tile 做好请求与缓存键基础。
- `PAPERLEAP.Core` 不依赖 WPF；`PAPERLEAP.Pdfium` 是可替换后端，WPF 只负责把 BGRA 结果转换为显示位图。
- PDFium 文档访问被串行化，优先保证稳定性；后续可把 worker 扩展成隔离进程池，实现安全的多页并行。

详细取舍见 [docs/architecture.md](docs/architecture.md)。

## 验证

```powershell
dotnet test
dotnet build -c Release
```

正式打包不要手动执行上面的 `build` 命令，统一执行 `.\package.ps1`。

打包脚本同时生成 `artifacts/PAPERLEAP-win-x64.zip` 和 `artifacts/SHA256SUMS.txt`，供发布到 GitHub Release。

## 开源与贡献

项目代码使用 [MIT 许可证](LICENSE)。第三方依赖分别适用其许可证，见 [第三方声明](THIRD-PARTY-NOTICES.md) 和 `licenses/`。

欢迎提交 Issue 和 Pull Request。开发约定见 [AGENTS.md](AGENTS.md)，漫画源接口见 [插件开发文档](docs/online-sources.md)。在线内容由对应网站提供，本项目不附带漫画文件。
