# 贡献指南

感谢愿意一起把锚点做得更好用。v0.1 刻意保持小而透明：无第三方包、无构建步骤的扩展、纯本地数据。请尽量延续这些取舍。

## 开发环境

- Windows 10/11。
- .NET SDK 10.0.x（含 Windows Desktop 目标包）。仓库根目录的 `NuGet.Config` 清空了包源，应用本身不依赖任何第三方 NuGet 包；新增第三方依赖前请先开 issue 讨论。`scripts/publish.ps1` 为自包含 win-x64 发布，首次需要联网从 NuGet 恢复 .NET 运行时包（缓存在 `.nuget`）；如果 SDK 装在 `%LOCALAPPDATA%\Microsoft\dotnet10`，构建/测试/发布脚本会自动优先使用它。
- 安装包由 Inno Setup 6 编译：先 `scripts\publish.ps1`，再 `scripts\build-installer.ps1`（需要 `ISCC.exe`，本机用户级安装在 `%LOCALAPPDATA%\Programs\Inno Setup 6` 会自动发现）。改动安装脚本后在隔离目录做静默安装/卸载测试，并确认升级不会覆盖用户的 `data\`、不产生重复快捷方式。
- Node.js 18+（仅用于运行 `tests/extension.test.mjs` 与 `node --check` 语法检查）。
- Python 3 + Pillow（仅在重新生成图标 `scripts/make_icon.py` 时需要）。

```powershell
# 构建
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1

# 全部自动测试（核心 / 回环 HTTP 集成 / 扩展行为）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1

# 发布 zip 到 dist\
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1
```

脚本会把 dotnet 的局部缓存放在 `.dotnet-home` 与 `.nuget`，不改全局环境。数据目录用 `--data-dir` 或 `ANCHOR_DATA_DIR` 隔离，避免污染真实数据。未显式指定时程序优先用 `%LOCALAPPDATA%\Anchor`，不可写时回退到 `Anchor.exe` 同级 `data\`（写过一次后保持使用它）。

## 代码结构

| 路径 | 说明 |
|---|---|
| `src/Anchor.Core/RuleEvaluator.cs` | 纯函数规则求值：进程/域名规范化、时段判断、统一夜间禁用、限额与解锁放行（解锁授权优先于夜间/时段/限额） |
| `src/Anchor.Core/AnchorService.cs` | 线程安全的门面：计时入库、心跳、解锁券状态机、多轮 AI 协商状态与接受报价、夜间禁用、每日滚动（有效解锁授权跨午夜带入新一天）、配置更新 |
| `src/Anchor.Core/AiJudge.cs` | 可选 AI 协商裁判：OpenAI 兼容 `/chat/completions` 客户端、多轮 conversation 拼装、提示词（含夜间上下文）、严格 JSON 判定解析、错误归一 |
| `src/Anchor.Core/AnchorStore.cs` | JSON 原子读写、损坏配置备份恢复 |
| `src/Anchor/ForegroundGuard.cs` | 前台窗口采样（0.4 秒）、空闲判断、最小化并唤起遮罩 |
| `src/Anchor/OverlayWindow.*` | 全屏提醒与解锁券交互 |
| `src/Anchor/LocalApiServer.cs` | 仅回环的最小 HTTP/1.1 服务 |
| `src/Anchor/Web/unlock.html` | 内嵌的本机网站解锁页（占位符由 `UnlockPage.cs` 填充） |
| `extension/` | Manifest V3 浏览器扩展，无打包步骤 |
| `tests/` | 核心测试、HTTP 集成测试、扩展行为测试 |
| `scripts/` | 构建/测试/发布、图标生成、开发截图辅助 |

## 改动约定

- **规则逻辑优先写成纯函数并配测试。** 时间相关的逻辑通过可注入时钟测试，不要依赖真实等待。
- 不引入遥测、外部请求或云依赖；新增任何本地存储字段时同步更新 `README.md` 的数据说明。
- UI 文案面向使用者，用清晰的中文；避免“管教”口吻，强调“你为自己设的边界”。
- 解锁券是产品的核心约束：不要增加绕过等待或理由校验的快捷路径；任何改变解锁语义的 PR 必须补测试。AI 多轮协商中，AI 的 `approved=true` 只是报价，只有 `AcceptNegotiationOffer` 才能扣券并放行；AI 拒绝或不可用时（默认）不得扣券或放行；接受/放行时必须重新校验券数、等待、规则是否仍有效，并再次按单次上限截断分钟数。测试里不要调用真实 AI 服务，用注入的假裁判或 stub HTTP。
- 统一夜间禁用默认开启（00:00–07:00）；不要把它改成绕过解锁授权优先级的实现，已生效的解锁授权跨午夜必须保留到自己的到期时间。新增设置项时同步更新设置界面、`README.md` 与 `CONTRIBUTING.md`。
- 扩展的后台逻辑改动请更新 `tests/extension.test.mjs`；接口改动请更新 `tests/Anchor.IntegrationTests`。
- 界面改动可运行 `Anchor.exe --data-dir <空临时目录> --ui-tour <输出目录>` 做离屏巡检（不会激活真实遮罩），并附上改动前后截图。
- 提交信息建议用简短的中文或英文祈使句；一个 PR 聚焦一件事。首次贡献无需签署 CLA。

## 安全与隐私

- 回环 API 只绑定 `127.0.0.1`，只允许无 `Origin`、本机解锁页来源或 `chrome-extension://` 来源；不要放宽为任意网页来源。
- 解锁页的任何查询参数都要经过转义；`return` 只接受 http(s) URL。响应附带 CSP 与 `X-Frame-Options: DENY`。
- 日志不要写入网页内容、窗口标题、解锁理由正文、AI API Key 或其他敏感信息；AI Key 只在调用所配置接口时放进 Authorization 头。
- AI 相关文案要如实说明数据会发送给所配置的服务、Key 只以当前 Windows 用户的 DPAPI 密文保存在本机（旧版明文需迁移/重置）、模型判断可能出错；默认「AI 不可用时不放行且不扣券」不要改成静默放行。
- v0.1 不以对抗本机管理员为安全目标；请勿把它宣传为防绕过的家长控制产品。

## 报告问题

附上 Windows 版本、锚点版本、复现步骤，以及（可选）数据目录里的 `anchor.log` 相关片段（实际位置可在设置页看到：通常是 `%LOCALAPPDATA%\Anchor` 或程序同级的 `data\`）。贴日志前请自行检查并打码任何不想公开的信息。不要在 issue 中粘贴解锁理由等私人内容。
