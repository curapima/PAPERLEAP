# 内置网页与扩展漫画源

2026-12-08 在本机网络环境全量验证。全部 16 个内置图源（4 个核心源 + 12 个 `PAPERLEAP.Sources.Web` 图源）均完成热门书目、按书名搜索、完整章节目录、图片地址解析与首张图片下载验证；原不可用的“漫画堆（待恢复）”占位入口已移除。单本抽样通过不代表全站每一部作品均可读取，账号权限、地区和临时签名仍由原站控制。

| 入口 / ID | 默认地址 | 说明 |
| --- | --- | --- |
| Komiic（中国区）/ `komiic-cn` | `https://komiic.cc/` | 台版高清正版日漫，大陆直连线路，支持登录与额度查询 |
| Komiic / `komiic` | `https://komiic.com/` | 台版高清正版日漫国际线路 |
| 拷贝漫画 / `copymanga` | `https://api.2024manga.com/api/v3/` | 已更新可用 API 线路；支持热门、搜索、全部分组与超 500 章目录 |
| 再漫画 / `zaimanhua` | `https://m.zaimanhua.com/api/app/v1/` | 中文综合源，保留全部章节分组与阅读权限校验 |
| 包子漫画 / `baozimh` | `https://cn.twmanga.com/` | 已切换至免验证官方镜像，支持阅读跳转域及图片 CDN 302 负载均衡 |
| GoDa 漫画 / `godamh` | `https://godamh.com/` | 新增热门中文综合源（国漫/韩漫/日漫），纯 C# 解码章节图片数据 |
| 漫客栈 / `mkzhan` | `https://comic.mkzcdn.com/` | 新增正版高清国漫 JSON API 源，付费/会员章节标注 `🔒` |
| 咚漫漫画 / `dongmanmanhua` | `https://www.dongmanmanhua.cn/` | 新增 LINE Webtoon 中国官方正版全彩条漫/韩漫源 |
| 漫画柜 / `manhuagui` | `https://www.manhuagui.com/` | 经典日漫全库，保留单行本与连载分组 |
| MangaBZ / `mangabz` | `https://mangabz.com/` | 繁体中文日漫，分批解析带签名图片地址 |
| 漫画人 / `manhuaren` | `https://www.manhuaren.com/` | 简体中文综合源，保留连载/单行本/番外分组 |
| DM5 动漫屋 / `dm5` | `https://www.dm5.com/` | 综合漫画源，保留分组与锁章标记 |
| CCC 追漫台 / `creativecomic` | `https://api.creative-comic.tw/` | 台湾官方正版原创漫画，图片经原站 AES 解码后入缓存 |
| MangaDex / `mangadex` | `https://api.mangadex.org/` | 已修复非浏览器 User-Agent 要求，支持多语言与中文汉化组署名 |
| WeebCentral / `weebcentral` | `https://weebcentral.com/` | 新增顶级官方高清英文日漫源，无损单行本画质与完整章节 |
| Rawkuma（日文生肉）/ `rawkuma` | `https://rawkuma.net/` | 新增高清日文生肉源，基于 WP REST API 与直链 CDN |

## 接入方式与限制

- 网页源使用 AngleSharp 解析 HTML；只解析图片数据字符串、Packer 字典、LZ-string 与固定混淆编码，不执行站点 JavaScript。
- 包子漫画默认使用 `https://cn.twmanga.com/` 官方镜像，允许跳转到已知阅读域名（含 `twbzmg.com` 等），并将 `s1.bzcdn.net` / `s1.baozicdn.com` 改写至稳定 CDN 节点 `as-rsa1-usla.baozicdn.com`；同时 `OnlineImageCache` 支持最多 4 次图片 CDN 302 跳转并在跨域时剥离 `Authorization` 与 `Cookie`。
- GoDa 漫画目录和章节图片经由 `https://v2.apikk.top/api/v2/` 获取，混淆图片数组在纯 C# 中解码后从 `https://c-nd3-1.6wm.top` 读取。
- 漫客栈对空搜索状态码 `199` 按空结果处理；VIP 章节在目录标注 `🔒`，无法匿名读取时给出明确提示。
- 咚漫漫画浏览整合热门榜与分类目录，目录接口通过移动页一次性拉取全部话数并按 `episode_no` 升序排列去重。
- MangaDex 在 API 请求中使用非浏览器 `User-Agent`（`PAPERLEAP/0.3`），符合官方接口规范，避免触发浏览器验证跳转。
- WeebCentral 按原站 32 条分页切片返回，目录反转为正序阅读，直接读取长条阅读页高清图片。
- Rawkuma 通过 WP REST 接口浏览/搜索并解码 HTML 实体，通过 `admin-ajax.php` 获取章节列表并读取 `[data-image-data]` 图片。
- 所有图源均可在“源设置”中修改 HTTPS 基址。跨站重定向不携带 API Authorization，未知跳转、访问验证、空目录和缺失图片数据均显示错误，不假装返回成功。

## 验证与复现

`WebSourceTests`、`AdditionalSourceTests` 和 `OnlineImageTests` 使用模拟 HTTP 验证分页边界、目录顺序、分组、图片解码、重定向凭据隔离、错误反馈与取消。`PAPERLEAP.UiSmoke` 检查全部新增入口和既有阅读、返回、收藏、分页重试，并输出 `artifacts/online-library-qa/05-additional-sources.png`。

真实请求需手动运行，不加入日常测试，避免测试依赖站点在线状态或消耗图片额度：

```powershell
dotnet run --project tests/PAPERLEAP.SourceSmoke/PAPERLEAP.SourceSmoke.csproj
# 单独验证：
dotnet run --project tests/PAPERLEAP.SourceSmoke/PAPERLEAP.SourceSmoke.csproj -- copymanga baozimh godamh mkzhan dongmanmanhua mangadex weebcentral rawkuma
```

结果记录在 `artifacts/source-qa/live-*.json`，仅保留抽样首张图片作为本机 QA，不会加入交付包。
