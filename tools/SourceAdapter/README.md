# 旧版图源兼容工具

此工具为实现 `PAPERLEAP.Online.IComicSource` 的旧版插件生成独立的 [v1 图源程序](../../docs/native-sources.md)。MyGo 主程序和常规发布流程均不依赖此工具。生成工具需要 Windows x64、PowerShell 7.4 以上和 .NET 8 SDK。运行生成的插件需要 x64 .NET 8 运行时。

**仅处理你信任的 DLL 和依赖。** 检查元数据时就会执行插件构造函数。插件能以当前 Windows 用户权限操作文件和网络，不受沙箱保护。请先将一个插件和必要的同目录依赖放入单独的文件夹。

从仓库根目录执行以下命令。将示例路径替换为实际路径。

```powershell
pwsh -File .\tools\SourceAdapter\Wrap.ps1 -SourceDll 'C:\trusted\Example.Source.dll' -PluginsDirectory 'C:\staging\plugins' -TrustPlugin
```

工具为 DLL 内每个图源分别生成 `plugins\<id>\<id>.Source.exe`、同名 JSON 清单、桥接运行文件和 `legacy` 子目录。已有同名路径时拒绝覆盖。检查清单后，把完整的 `<id>` 文件夹复制到在线书库的「插件目录」中，重启 PAPERLEAP 并确认插件路径。计量图源可在清单中手动设置 `"metered": true`。

## 适用范围

- 图源需要公开无参构造函数、符合 v1 规范的唯一小写 ID 和 HTTPS 站点。与内置图源同名的插件无法替换内置源。
- 只复制指定的 `.Source.dll`、对应的 `.deps.json` 和同目录普通 DLL，接口程序集由桥接程序提供。需要子目录资源、原生运行时目录、桌面界面或其他外部服务的插件可能无法直接使用。
- 支持搜索、章节列表和页面索引。每次请求都重新启动进程。登录、配额查询和连接设置没有跨进程接口。宿主不会向插件传入内置账号。含加密图片或超出协议允许范围的请求头的页面会被拒绝。
- 请求上限为 64 KiB，响应上限为 8 MiB。桥接程序在 27 秒时请求取消，宿主在 30 秒时可终止进程。

## 验证

执行 `pwsh -File .\tools\SourceAdapter\Test.ps1` 会在临时目录构建仓库内的双图源测试 DLL，按标准输入输出调用两个生成的 EXE，检查中文搜索、章节、页面和拒绝覆盖逻辑。测试无需访问漫画网站或用户书库。
