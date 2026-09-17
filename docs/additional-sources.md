# 新增漫画源

2026-09-17 在本机网络环境验证。共有 8 个新增入口，其中 7 个完成热门书目、按书名搜索、完整章节目录、图片地址解析和首张图片下载；漫画堆未完成可用接入。单本抽样通过不代表全站每一部作品均可读取，账号权限、地区和临时签名仍由原站控制。

| 入口 / ID | 默认地址 | 本次实测 |
| --- | --- | --- |
| 包子漫画 / `baozimh` | `https://www.baozimh.com/` | 通过；抽样《武煉巔峰》，3874 章，首章 17 页 |
| 漫画柜 / `manhuagui` | `https://www.manhuagui.com/` | 通过；抽样《鬼灭之刃》，235 章，首卷 190 页 |
| MangaBZ / `mangabz` | `https://mangabz.com/` | 通过；抽样《鬼滅之刃》，235 章，首章 54 页 |
| 漫画人 / `manhuaren` | `https://www.manhuaren.com/` | 通过；抽样《被追放的转生重骑士用游戏知识开无双》，176 章，首章 39 页 |
| DM5 动漫屋 / `dm5` | `https://www.dm5.com/` | 通过；同上抽样，176 章，首章 39 页 |
| CCC 追漫台 / `creativecomic` | `https://api.creative-comic.tw/` | 通过；抽样《16647》，42 章，预告 1 页；图片经过原站 AES 编码解码 |
| MangaDex / `mangadex` | `https://api.mangadex.org/` | 通过；抽样《Na Honjaman Level-Up》，32 个站内可读章节版本，序章 10 页 |
| 漫画堆（待恢复）/ `manhuadui` | `https://www.manhuadui.com/` | 不可用；旧域名返回 Loading 跳转页，没有漫画书库。仅保留兼容入口，不能视为接入成功 |

## 接入方式与限制

- 网页源使用 AngleSharp 解析 HTML；只解析图片数据字符串、Packer 字典和 LZ-string 压缩数据，不执行站点 JavaScript。完整章节目录包含原网页折叠区域；DM5、漫画人保留连载、单行本和番外分组。
- 包子漫画目录按原站章节槽位排序并去除“最新章节”面板的重复项；允许原站跳到已知阅读域名。分段阅读只跟随同一章节的“下一页”，不把“下一话”追加到本章。重叠图片按 URL 去重。
- MangaBZ / DM5 分批获取图片地址，保留原有顺序和查询签名。漫画人使用官网网页；App 的游客初始化接口本次返回 41000，因此最终版本不依赖该接口，也不创建游客账号。
- CCC 的公开内容可在游客模式阅读；需要账号的内容使用源设置中用户提供的 Bearer 令牌。图片描述通过新增的可选 `OnlinePage.Encryption` 携带解码参数，参数随章节索引经 DPAPI 保存；正文解码后才进入普通图片缓存和离线文件。令牌不会发往图片 CDN，旧图源无需修改。
- MangaDex 搜索覆盖多语言作品，优先显示中文标题；目录按语言及翻译组分组，并显示翻译组署名。站外章节链接和零页章节不作为可读章节。需要遵守 MangaDex 的署名、移除请求与非商业、无广告 API 使用条件。
- 漫画堆最初找到的 Keiyoushi `manhuadui` 目录实际已改为 YKMH（优酷漫画），不能据此认定两个站点是同一来源。YKMH 本次同样被 Cloudflare 验证拦截，最终没有把它冒充为漫画堆。保留的漫画堆兼容解析仅覆盖旧式 SinMH HTML 和明文图片数组；旧加密脚本仍需要在站点恢复后重新核验。
- 所有新增入口均能在“源设置”修改 HTTPS 基址。网页源通常无需令牌；浏览器 Cookie 不会自动导入。跨站重定向不携带 API Authorization，未知跳转、访问验证、空目录和缺失图片数据均显示错误，不假装返回成功。

## 验证与复现

`WebSourceTests` 使用生成的 HTML / JSON / 加密数据验证分页边界、目录顺序、分组、图片查询签名、跳转凭据隔离、CCC 解码及离线复用、脚本数据解析、错误反馈与取消。`PAPERLEAP.UiSmoke` 检查新增选择项和既有阅读、返回、收藏、分页重试，并输出 `artifacts/online-library-qa/05-additional-sources.png`。

真实请求需手动运行，不加入日常测试，避免测试依赖站点在线状态或消耗图片额度：

```powershell
dotnet run --project tests/PAPERLEAP.SourceSmoke/PAPERLEAP.SourceSmoke.csproj
# 单独验证：
dotnet run --project tests/PAPERLEAP.SourceSmoke/PAPERLEAP.SourceSmoke.csproj -- manhuaren creativecomic
```

结果记录在 `artifacts/source-qa/live-*.json`，仅保留抽样首张图片作为本机 QA，不会加入交付包。漫画堆未恢复时全源检查会以非零退出码报告失败，不能将其当成全部图源可用。

协议参考：[Keiyoushi](https://github.com/keiyoushi/extensions-source/tree/main/src/zh)、[ComicCrawler 漫画堆](https://github.com/eight04/ComicCrawler/blob/master/comiccrawler/mods/manhuadui.py)、[MangaDex 官方文档](https://api.mangadex.org/docs/)。
