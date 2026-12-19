# 漫画源插件（旧版 WPF）

本文记录 .NET 版插件接口。当前原生程序使用[独立漫画源插件协议](native-sources.md)。

PAPERLEAP 通过 `IComicSource` 获取在线书目、章节和图片描述，由 `OnlineComicDocument` 接入 `IPagedDocument`，继续使用原有排版、渲染调度和位图缓存。PAPERLEAP 不运行内容后端。

## 现有实现

- `PAPERLEAP.Online`：版本 1 插件契约、DLL 发现、共享图片下载缓存。
- `PAPERLEAP.Sources.Komiic`：独立编译的 `PAPERLEAP.Komiic.Source.dll`，同时提供原版 `KomiicSource`（`komiic`，`https://komiic.com/`）和中国区 `KomiicChinaSource`（`komiic-cn`，`https://komiic.cc/`）。两者都内置并可在漫画源下拉框选择，首次打开优先显示中国区。查询 `/api/query`、正文图片 `/api/image/{kid}` 和 Referer 均使用所选源的域名，封面保留接口返回的 CDN 地址。原有 `komiic` 书架及进度仍可使用；两个源的新记录按各自 ID 保存。
- `PAPERLEAP.Images/OnlineComicDocument.cs` 按需渲染章节。预取时先从图片头读取尺寸，解码使用 Windows WIC 和 SkiaSharp。
- `PAPERLEAP.Sources.CopyManga`：独立 `PAPERLEAP.CopyManga.Source.dll`，源 ID `copymanga`。默认 API 为 `https://api.2024manga.com/api/v3/`，支持热门、搜索、全部目录分组及 500 条一页的目录续取，按源提供的章节序号排序，正文保留接口图片顺序。
- `PAPERLEAP.Sources.Zaimanhua`：独立 `PAPERLEAP.Zaimanhua.Source.dll`，源 ID `zaimanhua`。默认 API 为 `https://m.zaimanhua.com/api/app/v1/`，分别适配热门 `comicList/totalNum` 和搜索 `list/total`，保留全部章节分组，按 `chapter_order` 排序。`canRead=false` 显示权限提示，不作为空白章节打开。
- `PAPERLEAP.Sources.Web`：独立 `PAPERLEAP.Web.Source.dll`，包含包子漫画、GoDa 漫画、漫客栈、咚漫漫画、漫画柜、MangaBZ、漫画人、DM5、CCC、MangaDex、WeebCentral 与 Rawkuma（日文生肉）。具体线路、限制与测试见 [新增图源说明](additional-sources.md)。
- `PAPERLEAP/Online`：搜索、分页、封面、章节分组、章节连续阅读。每个前台/预加载文档拥有独立状态，共用下载缓存实例。

Komiic 提供游客阅读、邮箱密码登录及实时额度查询；拷贝和再漫画支持手动填写可选 Authorization 令牌。本地书架、跨启动进度、整章/分组离线下载和暂停续传已经实现，见 [在线书架设计](online-bookshelf.md) 与 [缓存与账号](online-cache.md)。访问原站不会把浏览器登录状态自动导入 PAPERLEAP，原站收藏同步尚未实现。

## 源设置与实现参考

`IConfigurableComicSource` 是可选扩展契约，不改变原有 `IComicSource`。实现提供默认/当前 `SourceConnectionSettings`、令牌前缀和 `Configure`；宿主只对这些源显示“源设置”。拷贝使用 `Token`，再漫画使用 `Bearer`。接口地址必须为不带凭据、查询或锚点的 HTTPS 基址，包含 API 路径；源可在不重新编译的情况下修改线路。多页目录使用同一个配置快照，取消请求会传递到 HTTP 层。

宿主通过 Windows DPAPI CurrentUser 加密整个设置对象，按源 ID 隔离保存在 `%LOCALAPPDATA%\PAPERLEAP\source-settings`，原子替换。读取损坏设置时提示并使用默认线路，原文件保留直到用户重新保存。拷贝/再漫画令牌只添加至 API 请求，不写入正文/封面请求头；Komiic Cookie 添加至对应原站的查询和正文图片 API，不发给封面 CDN。默认 HTTP 客户端不跟随重定向，避免接口换域时错误转发凭据。可选 `IAccountComicSource` 提供登录及额度查询，不改变原有版本 1 必需接口。

接口行为参考 [Rulia 拷贝插件](https://github.com/RuliaReader/plugin.CopyManga) 和 [Rulia 再漫画插件](https://github.com/RuliaReader/plugin.ZaiManHua)，以真实只读请求核对响应结构后独立编写 C# 适配，不执行或打包其 JavaScript。相较参考实现补充完整目录分页、多分组、错误处理和本地设置保存。域名与接口版本仍可能变化，需要少量真实请求回归验证。

## 编写插件

创建 `net8.0` 类库，引用 `src/PAPERLEAP.Online/PAPERLEAP.Online.csproj`，程序集命名为 `YourName.Source`。实现 public 非抽象类 `IComicSource`，提供 public 无参数构造函数。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <AssemblyName>YourName.Source</AssemblyName>
    <EnableDynamicLoading>true</EnableDynamicLoading>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../PAPERLEAP.Online/PAPERLEAP.Online.csproj" />
  </ItemGroup>
</Project>
```

接口定义：

```csharp
string Id { get; }               // 稳定、唯一，例如 komiic
string Name { get; }             // 界面显示名称
Uri Website { get; }
Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken token);
Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken token);
Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken token);
void Dispose();
```

空搜索词表示默认书目/热门列表；`offset` 是已显示条目数，`HasMore` 决定是否显示加载更多。章节必须按阅读顺序返回；`Group` 区分连载和单行本，自动下一章不会跨组。图片也必须按页序返回，不能根据图片 ID 重新排序。提供已知宽高可避免首屏排版变化，未知时可返回 0。

`OnlinePage.Headers` 可提供 `Referer`、授权等单次图片请求需要的请求头。图片请求不会共享源内部 HttpClient 的 CookieContainer，源必须显式提供所需请求头。不同请求头会使用不同缓存键，磁盘文件名只有 SHA-256 摘要。实现必须支持并发请求和取消；不要在构造函数里做网络请求。错误应抛出可展示给读者的异常信息。

## 安装与更新

每个插件一个目录：

```text
%LOCALAPPDATA%\PAPERLEAP\plugins\YourName\
  YourName.Source.dll
  YourName.Source.deps.json
  其他运行时依赖.dll
```

可以用 `dotnet publish YourName.csproj -c Release -o <插件目录>` 生成插件文件。重启主程序后，首次打开“在线漫画”时扫描 `*.Source.dll`。插件与宿主共用 `PAPERLEAP.Online` 契约程序集，其余依赖通过独立加载上下文解析。

外部插件可以用相同 ID 替换内置源，因此 Komiic 接口变化时能够单独更新插件。两个外部插件不能使用相同 ID。加载失败会显示文件名和错误，其他源仍可使用。删除外部插件后重启即可恢复内置源。这里的 DLL 插件在主程序进程中执行，没有沙箱，应使用自己编写或信任的插件。

## 下载与验证

共享图片缓存最多并发下载 6 张，后台任务最多占 4 个名额。正文可见页直接申请下载，预取请求的启动间隔为 80 毫秒，封面和手动下载保留 350 毫秒间隔。显式离线下载仍逐页进行。后台先排队再按完整缓存键加锁，因此跳页可以越过尚未启动的预取，已在下载的同一张图可以复用。

请求支持取消、25 秒超时和最多两次瞬态错误重试。402/403/429 不重试，429 按 Retry-After 冷却。单图片最多 32 MB，解码前限制原始像素数，渲染输出最多 3600 万像素。普通缓存原子写入并按最近访问时间淘汰，默认 1 GB。`offline` 子目录独立保留显式下载，`indexes` 子目录保存加密的章节和页面索引，从书架进入时优先使用本地数据。

用 `dotnet run --project tests/PAPERLEAP.UiSmoke/PAPERLEAP.UiSmoke.csproj -c Release -- --reader` 验证连续阅读。测试在隔离目录中模拟单图 300 毫秒的延迟，封面停留 1.5 秒后每 320 毫秒前进一屏，检查动画开始前两页是否就绪，再检查回翻和跨章。截图保存在 `artifacts/online-library-qa/`。

`OnlineSourceTests` 和 `OnlineImageTests` 使用模拟 HTTP 验证 GraphQL 变量、章节顺序、Referer、配额错误、插件加载、并发去重、取消恢复、缓存预算及 JPEG/WebP 渲染。真实网站验证应少量手动进行，不将外部站点可用性纳入常规单元测试。

`AdditionalSourceTests` 覆盖拷贝超过 500 章及重复分页保护、全部分组、API 配置与令牌隔离、再漫画两类列表结构、非整页 offset、权限拒绝、无效响应、取消及 Windows 加密设置往返。
