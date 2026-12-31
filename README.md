<div align="center">
  <img src="docs/icon.png" width="108" alt="锚点 Anchor 图标">
  <h1>锚点 Anchor</h1>
  <p><strong>开源、本地优先的 Windows 桌面自律工具。</strong><br>不替你决定，只帮你守住已经想清楚的边界。</p>
  <p>
    <a href="#能做什么">功能</a> ·
    <a href="#快速开始">快速开始</a> ·
    <a href="#浏览器扩展安装">扩展安装</a> ·
    <a href="#工作原理">工作原理</a> ·
    <a href="https://github.com/gzb1008/anchor">GitHub</a> ·
    <a href="https://gzb1008.github.io/anchor/privacy.html">隐私政策</a> ·
    <a href="#english">English</a>
  </p>
</div>

![锚点 Anchor 总览](docs/screenshots/01-overview.png)

> 截图里的规则、时长和解锁记录是演示数据，仅用于展示界面。默认**不启用任何规则**，开不开、拦什么，都由你决定。

## 这是什么

锚点是一个给成年人自己用的「承诺装置」：你事先想清楚想把多少时间留给游戏和刷网站，锚点负责在到点时提醒你、拦住你，并让“破例”变成一件需要付出一点代价的事——先等待、写清理由、用掉每天有限的解锁券。

它同时防两类东西：

- **应用**：游戏、启动器，或任何你指定了进程名的程序。到点后窗口被最小化，并弹出全屏提醒；切到其他应用就可以继续工作。
- **网站**：抖音、哔哩哔哩、YouTube 等（可自定义）。由随附的 Edge / Chrome 浏览器扩展执行：额度用完或进入禁用时段后，页面会被换成一张需要等待的拦截页。

目前是 Windows 10/11 桌面版，先让自己用起来，也按开源项目的样子把地基打好。

## 能做什么

| | 已实现 |
|---|---|
| 应用规则 | 每日限额（分钟，0 表示不限）、多段禁用时段（支持跨午夜）、按进程名匹配、从运行中的窗口选用或手动输入 |
| 应用计时 | 前台窗口每 0.4 秒采样；空闲超过 60 秒不计时；只统计活跃前台时间；**所有前台应用都会计入当日用量，包括没有规则、规则未启用或限额为 0 的程序** |
| 应用拦截 | 达到边界后将窗口最小化并显示全屏提醒；Alt+Tab 切到其他应用即可离开；切回被拦应用时遮罩会短暂保持并重新激活，能稳定点到「使用解锁券继续」；关闭按钮 / Alt+F4 不能绕过遮罩 |
| 网站规则 | 域名 + 子域名共享额度；每日限额与禁用时段；规则在浏览器扩展内执行 |
| 浏览器扩展 | Manifest V3；只统计活跃、聚焦、未空闲的 http(s) 标签页；每 5 秒心跳；离线时对“记住的已启用规则”保持拦截并提示启动锚点 |
| 解锁券 | 每天有限张数（默认 2）、提交前等待（默认 60 秒）、单次解锁上限（默认 15 分钟；AI 关闭时即固定时长）、理由必填（≤200 字）并由你自行设置 |
| 多轮 AI 协商（可选） | 默认关闭；开启后每轮你写理由/期望时长/还价，AI 可报价（分钟数）、还价或拒绝（默认最多 5 轮，可设 1–10）。**每条消息都必须有期望使用时间；当前和之前都没说明理由时还必须有正当理由**，缺任一项不会发给 AI、不消耗轮数、不扣券。**只有你接受报价才扣一张券**并按最终报价分钟数（1–单次上限）生效，到点重新拦截；未达成一致不扣券；记录保存实际时长、AI 评语与模型；设置页提供「测试 AI 连接」按钮 |
| 统一夜间禁用（全局） | 默认**开启，每天 00:00–07:00**（可改/可关）：时段内所有已启用的应用/网站规则都被拦截，不管当天额度是否剩余；通过 AI 协商并接受报价（或 AI 关闭时走普通解锁券）扣券后可临时继续，到期后仍在夜间则再次拦截 |
| 解锁记录 | 记录时间、对象、最终理由、实际时长，开启 AI 时还记录 AI 评语与模型，只保存在本机；当天解锁期间时长照常累计，到期重新拦截。解锁记录页支持**关键词搜索**（对象/理由/AI 评语，多个词同时命中）、**类型筛选**（应用/网站/服务组）、**时间范围**（今天/近 7 天/近 30 天/全部历史），并可把当前筛选结果**导出为 CSV**（UTF-8 带 BOM） |
| 服务合并（网页版 + 桌面版） | 在应用规则和网站规则里给同一个服务填相同的「服务合并 / 分组」名（例如 B 站客户端和 `bilibili.com` 都填 `bilibili`）：用量合并统计成一行、共享每日限额（取同组已启用规则中最严格的正数限额）、共享解锁授权（解锁其中一端，同组两端一起生效，到期一起重新拦截）；留空或清空即恢复各自独立 |
| 每日使用明细 | 总览「今日使用明细」列出当天记录到前台时间的每个应用（含没有设置限制/规则未启用的），以及浏览器扩展上报的网站；显示类型、今日时长、限额与所属分类的总限额；同一服务分组合并为一行 |
| 分类统计与分类总限额 | 点明细每行的「分类」可为任意软件/网站/服务组选择分类（默认「未分类」）；总览「今日分类统计」按分类合计今日时间。**「应用规则」「网站规则」两个页面顶部都有「分类总限额（共享）」编辑区**，直接看今日已用 / 改每日总分钟数（如 `娱乐=60`）并保存；规则卡片上还有可点击的「分类 · 娱乐」标签可改这条规则的分类。分类里所有应用和网站的用时相加，到限额后它们**全部被拦截**，包括没有单独规则的应用；解锁只临时放行当前服务；分类也按 80% / 剩余 3 分钟提醒。设置页「分类管理」可单独**改名**（同步迁移服务归属和每日总限额）或**删除**（删除前列出受影响服务与限额、二次确认，服务回到「未分类」，规则不变） |
| 托盘与常驻 | 关闭窗口隐藏到托盘；再次双击程序/快捷方式会唤回已隐藏的主窗口并显示总览（不是只提示“已经在运行”）；**每日额度用到设定比例（默认 80%）、额度只剩 3 分钟、解锁到期前（默认 60 秒）会弹出置顶提醒小窗（不抢键盘焦点，7 秒自动消失或手动关闭）；百分比阈值、到期提前量和提示音可在设置里改**；托盘菜单可退出；开机自启开关（写入 HKCU Run，不需要管理员） |
| 历史用量 | 左侧新增「历史用量」页：近 7 天总用时、日均、有记录天数、最高一天；7 天堆叠柱状趋势图（应用/服务组青绿 + 网站天蓝），点任意一天查看当天分类进度条、软件/网站明细、拦截与解锁次数；只读读取 `usage-YYYY-MM-DD.json`，不改旧文件 |
| 界面与体验 | 墨绿深海主题：渐变背景与顶部青绿光晕、渐变卡片、侧栏图标块导航、统计卡片色点；分类限额卡片带进度条（≥80% 琥珀色、超额玫红）；今日使用明细按分类着色的首字图标；规则页顶部分类总限额编辑区与可点分类标签；置顶提醒小窗；总览/规则/夜间/解锁记录/设置各页统一风格；分类选择菜单为深色圆角弹层（分类色点 + 当前项勾选 + 悬停高亮），不再使用系统白色菜单 |
| 本地存储 | 纯 JSON 文件、原子写入并带瞬时失败重试；配置文件损坏自动备份并恢复默认；按天分文件 |
| 隐私 | 没有账号、云同步或遥测；默认零出站请求。只有你主动开启 AI 审核并提交解锁时，才向所配置的 AI 地址发送判定所需内容；浏览器扩展只和 `127.0.0.1:18731` 通信 |
| 平台 | Windows 10 / 11 x64；发布包自包含 .NET 10 LTS 运行时，无需单独安装 .NET |

### 界面

| 应用规则 | 网站规则 |
|---|---|
| ![应用规则](docs/screenshots/02-app-rules.png) | ![网站规则](docs/screenshots/03-site-rules.png) |

| 解锁记录 | 设置 |
|---|---|
| ![解锁记录](docs/screenshots/04-unlock-records.png) | ![设置](docs/screenshots/05-settings.png) |

| 解锁记录：近 7 天历史 | 筛选后（关键词 + 时间范围） |
|---|---|
| ![解锁记录：近 7 天历史](docs/screenshots/04b-unlock-history.png) | ![解锁记录：筛选后](docs/screenshots/04c-unlock-filtered.png) |

| 统一夜间禁用 | 编辑规则 |
|---|---|
| ![统一夜间禁用](docs/screenshots/03b-night-lock.png) | ![编辑规则](docs/screenshots/08-rule-editor.png) |

| 今日使用明细与分类合计 | 设置分类 |
|---|---|
| ![今日使用明细与分类合计](docs/screenshots/01b-overview-usage.png) | ![设置分类](docs/screenshots/05b-settings-usage-categories.png) |

<p align="center">
  <img src="docs/screenshots/06-overlay-limit.png" width="49%" alt="到点后的全屏提醒">
  <img src="docs/screenshots/07-overlay-unlock.png" width="49%" alt="解锁券流程：等待并写下理由">
</p>
<p align="center">
  <img src="docs/screenshots/09-reminder-toast.png" width="42%" alt="置顶提醒小窗：额度只剩 3 分钟">
</p>

<p align="center">
  <img src="docs/screenshots/01c-history.png" width="100%" alt="历史用量：近 7 天趋势与某天明细">
</p>

| 分类管理（改名 / 删除） | 分类改名弹窗 |
|---|---|
| ![分类管理](docs/screenshots/05c-settings-category-manager.png) | ![分类改名](docs/screenshots/10-category-rename.png) |

## 快速开始

### 方式 A：运行安装包（推荐）

运行 `dist\Anchor-Setup-0.6.0.exe`：

- 当前用户安装，**不需要管理员权限**；默认安装到 `%LOCALAPPDATA%\Programs\Anchor`；
- 自动创建桌面和开始菜单快捷方式，并在“应用和功能”里登记卸载项；
- 升级/重装不会覆盖或删除 `data\` 里的规则、今日用量、解锁记录与 AI 配置（卸载程序只删程序文件，保留用户数据）；
- 安装或升级时如果锚点正在运行：交互模式会询问是否自动结束它；静默安装会直接结束旧进程再替换文件；安装完成后可勾选“启动锚点 Anchor（最小化到托盘）”；
- 安装后如需开机自启，在「设置」里打开自启开关即可（安装器不会擅自接管启动项）。

安装包由 [Inno Setup](https://jrsoftware.org/isinfo.php) 根据 `installer\Anchor.iss` 生成；需要自行重打时运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-installer.ps1
```

（需要安装 Inno Setup 6；更多说明见 `installer\README.md`。）

### 方式 B：用免安装 zip

1. 解压 `Anchor-v0.6.0-win-x64.zip`，进入 `Anchor` 文件夹。
2. **运行环境**：Windows 10/11 x64。发布包为自包含（self-contained）win-x64 版本，已内置 .NET 10 LTS 运行时，**不需要**再单独安装 .NET Desktop Runtime；因此压缩包约 67 MB（解压后更大）。.NET 6 已于 2024 年结束支持，本项目已升级到 .NET 10 LTS（支持到 2028-11）。
3. 双击 `Anchor.exe` 启动。它会出现在系统托盘（右下角船锚图标）；关闭主窗口只是隐藏，守护继续。
4. 打开左侧 **应用规则**：把想限制的规则右边的开关打开，或点 **添加应用规则**（从正在运行的应用里选，或手动输入进程名）。默认预设全部是关闭的。
5. 打开左侧 **网站规则**：启用/添加规则，然后按下文安装浏览器扩展。
6. 在 **设置** 里按自己的需要调整解锁券，也可以打开“登录 Windows 后自动启动锚点”。

> 第一次试用建议先挑一个不重要的应用，把限额设成 2 分钟，体验一下到点提醒和解锁流程，再正式使用。

### 首次启动被 SmartScreen 拦了？

如果看到蓝色的「Windows 已保护你的电脑 / Microsoft Defender SmartScreen 阻止了无法识别的应用启动」，这是因为当前发布包**没有代码签名**，Windows 还不认识它，并不等于 Defender 报毒。

1. 确认来源：只运行本仓库 `dist\Anchor` 里生成的 `Anchor.exe`。发布目录的 `SHA256SUMS.txt` 给出了发布包与 `Anchor.exe` 的 SHA-256，可用 `Get-FileHash -Algorithm SHA256 <文件>` 核对。
2. 在蓝色窗口里点 **「更多信息」** 展开详情，核对应用名为 `Anchor.exe`，再点 **「仍要运行」**。这是对自己构建的未签名程序的正常放行方式；不需要关闭 SmartScreen、Defender 或给整个目录加排除项。
3. 如果压缩包是从聊天工具/浏览器下载来的，可能带有“来自其他电脑”的锁定标记：先右键 zip → **属性** → 勾选 **「解除锁定」** → 确定，再重新解压；或对解压后的 `Anchor.exe` 做同样操作（PowerShell：`Unblock-File -Path .\Anchor-v0.6.0-win-x64.zip`）。
4. 如果提示的不是“无法识别的应用”，而是 Defender 明确报出了威胁名称，或“仍要运行”按钮不出现：先不要绕过，把截图或文件提交记录发给维护者核实。

想彻底去掉这个提示，需要给发布包做 Authenticode 代码签名（OV/EV 证书、Azure Trusted Signing 或面向开源项目的 SignPath 等）并积累信誉。签名脚本已准备好：`scripts\sign-release.ps1`（支持证书存储 thumbprint 与 PFX，SHA-256 时间戳）；完整顺序和证书路线见 `docs\SIGNING.md`。目前本机没有证书，所以发布包仍是未签名状态。

### 启动时提示 `Access to the path 'C:\Users\…\AppData\Local\Anchor' is denied`？

这说明当前启动上下文不允许写 `%LOCALAPPDATA%`（常见于通过受限的代理/聊天工具直接“打开”程序，或安全软件拦截了未签名程序的写入）。

- **新版已自动处理**：默认数据目录写不进去时，会改用 `Anchor.exe` 同级的 `data` 文件夹（可移动、随程序走）；一旦用了 `data`，以后启动会继续用它，不会出现两份数据。实际使用的位置会显示在「设置 → 数据与隐私」里。
- 如果连 `data` 也写不了（例如把程序放在 `Program Files` 或只读盘里）：把整个 `Anchor` 文件夹解压到当前用户可写的位置（如 `D:\Apps\Anchor`），或手动指定一个可写目录：
  ```powershell
  .\Anchor.exe --data-dir D:\AnchorData
  ```
- 如果是从聊天/代理工具的附件卡片点的“打开”，可以改从资源管理器进入程序文件夹直接双击 `Anchor.exe`；新版在受限上下文里会自动回退到 `data`，两种方式都可以用。

### 开启开机自启时提示 `Requested registry access is not allowed`？

这不是“没有管理员权限”的问题——自启写的是当前用户自己的 `HKCU\...\Run`，不需要管理员。真正的常见原因是 **Anchor 所在目录/文件带有“低完整性（Low Mandatory Level）”标记**（常见于从某些工作区、沙盒或受限工具目录里直接运行），或安全软件拦截了未签名程序写注册表。低完整性进程不被允许写 `HKCU\Run` 或 `%LOCALAPPDATA%`，所以会同时出现“数据目录退回程序同级 `data`”和“写启动项被拒绝”。

- 检查：在终端运行 `icacls "Anchor.exe 的完整路径"`，如果看到 `Mandatory Label\Low Mandatory Level`，就是这个原因。
- 处理：把整个 `Anchor` 文件夹**复制/解压到普通用户目录**，例如 `%LOCALAPPDATA%\Programs\Anchor` 或 `D:\Apps\Anchor`（不要在原低完整性目录里直接改权限硬跑）；退出旧程序，从新位置启动 `Anchor.exe`；如果新目录文件仍是低完整性，可对目录执行一次 `icacls "<新目录>" /setintegritylevel "(OI)(CI)M" /T /C`。之后在设置里打开自启开关即可。
- 从新位置首次启动后，把原 `data` 文件夹（规则、今日用量）复制到新位置的 `data` 即可保留设置。桌面/用户目录通常为中等完整性，写入与自启都正常。

### 方式 C：从源码运行

环境：Windows 10/11 x64、.NET SDK 10.0.x（自带 Windows Desktop 目标包）。应用本身**没有任何第三方 NuGet 依赖**；`NuGet.Config` 清空了包源，`build.ps1` / `test.ps1` 离线即可运行。`publish.ps1` 使用 `-r win-x64 --self-contained true`，首次需要联网从 NuGet 下载 .NET 10 运行时包（之后缓存在 `.nuget`）；如果 SDK 装在 `%LOCALAPPDATA%\Microsoft\dotnet10`，脚本会自动优先使用它，不需要改全局 PATH。

```powershell
dotnet run --project src/Anchor/Anchor.csproj -c Release
```

或使用脚本（脚本会设置局部缓存目录，不改你的全局环境）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1
```

开发/测试时可隔离数据目录：`Anchor.exe --data-dir D:\temp\anchor-data`（也支持环境变量 `ANCHOR_DATA_DIR`）。不指定时优先使用 `%LOCALAPPDATA%\Anchor`；如果该目录无法创建或写入，就自动改用 `Anchor.exe` 同级的 `data` 文件夹（写过一次后，以后保持使用它）。实际目录会显示在设置页。

## 浏览器扩展安装

网站规则由 `extension` 文件夹里的 Manifest V3 扩展执行。扩展暂未上架商店，需要以“解压的扩展”方式加载：

- 公开隐私政策与每项权限用途：https://gzb1008.github.io/anchor/privacy.html（源文件 `docs/privacy.html`）
- 上架用文案、权限审核理由与 1280×800 截图见 `store/`；提交用 ZIP 由 `scripts\build-extension.ps1` 生成（manifest 在 ZIP 根目录）。

**Edge**
1. 确认锚点正在运行。
2. 地址栏打开 `edge://extensions/`，打开左侧“开发人员模式”。
3. 点击“加载解压缩的扩展”，选择 `Anchor.exe` 同级的 `extension` 文件夹（源码运行时选仓库根目录的 `extension`）。
4. 建议在工具栏的扩展菜单里把“锚点 Anchor · 网站守护”固定（图钉）出来，点图标可以看到连接状态、今日剩余解锁券、已启用规则数，以及统一夜间禁用是否开启和它的时段。

**Chrome**
1. 地址栏打开 `chrome://extensions/`，打开右上角“开发者模式”。
2. 点击“加载已解压的扩展程序”，选择 `extension` 文件夹，其余同上。

扩展会：

- 只有当浏览器窗口处于前台、焦点在普通窗口、当前标签页是 http(s) 且系统未空闲时才累计时间；每 5 秒上报一次。
- 当锚点返回“拦截”时，把标签页跳转到本机的 `http://127.0.0.1:18731/unlock?...` 页面。页面会先计时等待，倒计时结束后才能填写理由并使用一张解锁券；成功后可点“返回继续浏览”。
- 锚点没在运行（或本机接口不可用）时：如果该域名命中上次缓存的已启用规则，就跳转到扩展自带的离线提示页，并每 3 秒探测；锚点恢复后自动返回刚才的页面。没有记住的规则或规则已关闭时不会干扰正常浏览。

扩展只与 `http://127.0.0.1:18731` 通信，不向任何外部服务器发送数据。

## 使用说明与边界

### 规则怎么算

- **每日限额**：按当天累计的活跃前台时长（应用）/ 活跃浏览器标签时长（网站）计算。当天累计到限额时拦截；解锁期间时长照常累计。
- **禁用时段**：每天重复，24 小时制，如 `22:00-08:00, 12:00-13:00`，最多 4 段；跨午夜（开始 > 结束）会正确跨天。开始时刻含在窗口内，结束时刻不含。
- **网站匹配**：填 `bilibili.com` 会同时覆盖 `www.bilibili.com`、`live.bilibili.com` 等子域名，并共享该规则的额度；最长后缀优先。
- **应用匹配**：进程名不区分大小写，填 `steam` 或 `steam.exe` 均可（会规范化为小写 `.exe`）。游戏或启动器请填实际占用前台窗口的进程名，可在任务管理器“详细信息”里查看；例如 Steam 客户端窗口通常是 `steamwebhelper.exe`，游戏本体则是各自的 exe（如 `RDR2.exe`）。
- **添加应用规则的快捷处理**：点「+ 添加应用规则」从运行中的程序里选到**已经有规则**（包括停用的预置规则）的程序时，会直接打开那条规则供编辑，不会再先弹“已有规则”的重复报错。
- **服务合并（网页版 + 桌面版放在一起）**：编辑应用/网站规则时，在「服务合并 / 分组（可选）」里填一个分组名（例如 `bilibili`，不区分大小写、忽略首尾空格，最多 40 字符）。同组的应用规则和网站规则：
  - 用量合并成一条「应用 + 网站」记录（例如 B 站桌面客户端 20 分钟 + `bilibili.com` 10 分钟 = 30 分钟），规则列表里已启用的成员规则也显示合并后的用量和合并限额；
  - 共享一个每日限额：取同组**已启用**成员中最小的正数限额；只要有一端启用并限额，另一端也受这个合并限额约束；全部不限（0）或全部未启用才是不限。**建议同组各端设置相同的启用状态和限额**，避免“一端启用、另一端未启用”或限额差异带来的困惑；
  - 共享解锁授权：用解锁券（或 AI 协商并接受报价）解锁组内任意一端，同组两端同时放行，都在同一时刻到期；到点后一起重新拦截；
  - 留空 / 改成别的分组即恢复独立计算。改变分组后，之前设置在旧服务 id 上的「分类」需要重新选一次（见下文）。停用时段、统一夜间仍按每条成员规则各自的设置判断（一端被禁用时段拦住时，解锁授权可以放行它）。
- **解锁券**：每天的张数在本地日历日零点重置。AI 关闭时的流程为：点击“使用解锁券继续” → 等待倒计时 → 写一句非空理由 → 扣一张券并生效。AI 开启时改为多轮协商，只有接受 AI 报价才扣券（详见下文）。程序重启不会丢失当天已生效的解锁、已写下的理由和已用掉的券；张数设为 0 就完全无法解锁。已生效的解锁如果跨过午夜，会继续用到自己的到期时间，不会在 00:00 被提前截断；未完成的协商和旧报价在每日滚动时清空。
- **统一夜间禁用**：默认开启 00:00–07:00 每天重复，可在设置中修改/关闭；详见下一节。
- **时间与记录**：解锁记录页默认为今天，可在页面顶部切换到近 7 天、近 30 天或全部历史；更早的每日数据保存在数据目录 `usage` 文件夹的 `usage-YYYY-MM-DD.json` 里，详见下方「解锁记录的搜索、筛选与导出」。

### 解锁记录的搜索、筛选与导出

- 左侧「解锁记录」页顶部是解锁券说明，下面是**「搜索、筛选与导出」**卡片与记录列表：
  - **关键词**：在输入框里按对象名、服务标识、解锁理由或 AI 评语搜索，不区分大小写；多个词用空格分隔，需要**同时命中**（例如 `steam 资料`）；留空显示全部；
  - **时间**：今天（默认）/ 近 7 天 / 近 30 天 / 全部历史。今天用内存里的实时记录；过去日期只读读取 `usage-YYYY-MM-DD.json`（缺失的日期跳过，损坏文件按原有逻辑备份），**不会改动旧文件**；每条记录显示「今天」或 `MM-dd`（跨年显示 `yyyy-MM-dd`）；
  - **类型**：全部 / 应用 / 网站 / 服务组（按记录服务标识的 `app:` / `site:` / `group:` 前缀区分；其他标识只在「全部」中出现）；
  - 筛选条件可以组合；列表上方显示「时间范围共 N 条记录（筛选后 M 条）」；没有结果时会区分「今天还没用过解锁券」「这个时间范围内没有解锁记录」和「没有符合筛选条件的记录」。
- **导出 CSV**：点「导出 CSV」用系统「另存为」选择保存位置（默认文件名 `anchor-unlocks-yyyyMMdd-HHmm.csv`）；导出内容**只包含当前时间范围、类型、关键词筛选后的记录**（按时间从新到旧），并在下方显示导出条数与完整路径。文件为 **UTF-8 带 BOM**（Excel 直接打开中文不乱码）、CRLF 换行，列依次为：`时间,对象,服务标识,类型,时长(分钟),解锁理由,AI审核,AI评语,AI模型`。
  - 字段里有逗号、双引号或换行时按 CSV 规则加引号 / 双引号转义；**以 `= + - @` 开头的文本前会加一个单引号**，避免电子表格把写下的理由当成公式执行。
  - 当前筛选结果为空时导出按钮不可用；取消「另存为」不会写文件；写入失败会在页面显示错误并记录到 `anchor.log`。
  - 导出只读取记录，不修改 `usage` 文件，也不会上传任何数据。

### 每日使用明细、分类与分类总限额

- **今日使用明细**（总览页）：显示当天所有记录到前台活跃时间的应用——不管它有没有规则、规则是否启用、限额是否为 0；以及浏览器扩展上报的网站（扩展当前只为已启用的网站规则发送心跳）。每一行显示名称、类型（应用 / 网站 / 应用 + 网站 · 同组已合并）、今日用量和限额状态（未设限 / 规则未启用 / 今日限额 N 分钟 / 不限时长 / 分类总限额 N 分钟）。按今日用量从多到少排列。锚点自身的用时不计入；`SearchHost.exe`、`RuntimeBroker.exe` 等系统外壳辅助进程也不会显示，避免刷屏。
- 服务合并后，同组的应用和网站只显示一行「应用 + 网站 · 同组已合并」；单独的应用或网站仍各占一行。
- **分类**：点明细每行右侧的「分类」按钮，从下拉里选一个分类（或「未分类」）。分类保存在本机 `config.json` 的 `serviceCategories`（按服务 id：`app:进程名`、`site:域名`、`group:分组名`），**同一服务组的应用和网站共用这个分类**；没有分类的显示「未分类」。
- **在应用规则 / 网站规则页里直接改分类与总限额**：这两个页面顶部都有「分类总限额（共享）」编辑区，每个分类显示一枚小卡片：分类名、可改的限额分钟数（0 或留空 = 不限）和「今日已用 / 限额」；改完点「保存分类总限额」即可，两页共享同一份设置。每条应用/网站规则卡片名称旁有「分类 · 游戏」（或「分类 · 未分类」）标签，点开可直接给这条规则选分类 / 改回未分类；同服务分组的成员共用分类，改一个另一个也会跟着显示。
- **分类总限额（共享额度）**：在「设置 → 使用统计分类与总限额」里给分类设每日总限额，每行一个 `分类名=分钟`（例如 `娱乐=60`）。分类总限额是这个分类里**所有应用和网站的今日用时之和**（服务分组按合并后的一行计入，不重复计算）；合计到限额后，所有归在这个分类里的服务都会被拦截，**包括没有单独规则的应用和规则未启用的应用**。它和单条规则/服务分组的限额是叠加关系：任意一条限制到点都会被拦；单条规则、禁用时段、统一夜间仍照常生效。没有分类归属（未分类）的软件不受分类限额影响，即使写「未分类=60」也不生效。分类限额最大 1440 分钟。
- **被分类限额拦住时怎么解锁**：解锁券/AI 协商仍然可用（没有单独规则的应用也可以发起解锁）。但**解锁只放行你当前正在用的这一个服务/服务分组**：分类总用时继续照常累计，分类里的其他应用/网站仍然被拦；本次解锁到期后，当前服务也再次被分类限额拦下。AI 协商拿到的上下文会说明分类总限额、分类已用分钟数，以及“本次解锁只放行当前服务、不会清零分类已用时间”。
- **分类提醒**：设了总限额的分类也按分类合计触发置顶提醒（标题会写「分类名」）：额度用到阈值（默认 80%）一次、只剩 3 分钟一次；同 tick 同时满足合并成一条；3 分钟提醒先触发时不再补发百分比提醒——规则与单服务/服务分组相同。每个分类每天各提醒一次，不会因为分类里有多少服务而重复提醒。
- **今日分类统计**（总览）：总览里按分类合计今天的时间，只统计「今日使用明细」里显示的那些行；按合计时间从多到少排列。设了总限额的分类卡片会显示「已用 / 总限额」，例如「53 分钟 / 50 分钟」。明细里也标出所属分类的总限额。
- **在设置里管理分类名称与总限额**：「设置 → 使用统计分类与总限额」用于修改分类列表（中文逗号、英文逗号或顿号分隔，最多 30 个，名称最长 30 字，自动去重去空；全部留空恢复默认的「学习、工作、娱乐、社交、游戏、其他」），并可在下面的多行框里批量写各分类每日总限额（每行 `分类名=分钟`，支持中文等号 `＝` 或冒号；`0` 或不写表示不限；最大 1440；有格式不对的行时不保存并提示）。给一个尚未在列表里的分类设了总限额，会自动把它加进分类选项。从分类列表或总限额里移除分类的迁移与确认规则见下方「分类改名与删除」。只在规则页改了总限额没保存就切走，未保存的输入不会生效（保存后会立即在总览、提醒和拦截里生效）。
- 变更服务分组后，该行会变成新的服务 id，原来按单个应用/网站选过的分类不会自动跟随到新的分组行（重新点一下分类即可）；清空分组后，原单品的分类会重新生效。

### 分类改名与删除（迁移与保护）

- 设置页「使用统计分类与总限额」下方新增**「分类管理」**列表：每个已保存的分类一行，显示分类名、归在该分类下的服务数量与当前每日总限额（例如「2 个服务 · 每日总限额 60 分钟」「暂无服务 · 不限」），右侧有「改名」「删除」按钮。只出现在服务归属或限额里、不在分类列表里的分类会标注「未列入分类列表」。
- **改名**：点「改名」打开深色弹窗，显示新名称、会迁移的服务数与限额，并提示“只改分类名，不会改动规则本身”。新名称不能为空、不能超过 30 字、不能叫「未分类」、不能与原名称相同、不能与已有分类重名；校验失败时在弹窗内提示且不会关闭。确认后一次性同步迁移：
  - `usageCategories` 里的分类名（分类在列表里的位置不变）；
  - `serviceCategories` 里归在该分类的所有服务（应用、网站、服务组，含未在分类列表里的残留归属）；
  - `categoryLimits` 里该分类的每日总限额（限额值不变）。
  - 应用规则、网站规则、限额分钟数、禁用时段等服务配置都不改动。
- **删除**：点「删除」先弹确认框，明确列出：哪些服务会回到「未分类」（有多少个）、该分类的每日总限额多少分钟会被移除、应用/网站规则本身不会被删除（只是不再属于这个分类）。点「否」不会改动任何配置。确认后从分类列表移除该分类、删除相关服务归属（服务回到「未分类」，之后仍可在使用明细里重新选择分类）、移除该分类的总限额；规则本身不变。分类列表里的**最后一个分类不能删除**（可以改名），避免分类选择菜单为空。
- **批量文本框保存的防误删确认**：在「使用统计分类与总限额」的两个文本框里直接删掉一个仍被服务使用或仍设有总限额的分类并点「保存分类与限额」时，会先弹确认框列出每个受影响分类的服务数与限额，确认后才保存；取消则保持原配置（文本框里的改动不保存）。只移除未被使用、没有限额的分类不会打断保存。**若只想给分类换名字，请用「分类管理」里的「改名」**——直接在批量文本框里改名字会把旧名字下的服务移回「未分类」（保存前也会有同样的确认提示）。
- 改名/删除/批量保存后，设置页的分类文本框、分类管理列表、规则页的分类总限额编辑区和总览都会立即刷新；若规则页限额编辑区里有未保存的输入，会被已保存的新配置覆盖。

### 历史用量（近 7 天）

- 左侧导航新增「历史用量」页，只读展示**最近 7 天**（含今天）的用量，不修改任何历史文件：
  - 顶部四张卡：近 7 天总用时、日均用时（按 7 天平均）、有记录天数（有前台或浏览器用时的天数）、最高一天（日期 + 用时）；
  - 「近 7 天用量趋势」：每天一根堆叠柱，青绿是应用/服务组、天蓝是网站（服务分组合并后的用时计入青绿部分）；柱高按 7 天中最高用量归一化；**点击任意一天**切换到当天明细，今天的数据会实时更新；
  - 当天明细：日期与当天合计，应用/网站用时、拦截次数、解锁次数；左侧「分类用时」按当前分类设置列出当天各分类及条形占比；右侧「软件 / 网站明细」列出具名服务、类型与用时（与总览一样排除锚点自身和系统外壳噪声进程）。
- **数据来源**：今天用内存中的实时用量快照；过去 6 天读取 `data\usage\usage-YYYY-MM-DD.json`（每天只读一次，跨零点自动清缓存）；没有文件或文件损坏时显示为空/按可用数据。读取接口返回当天数据的**独立深拷贝**，页面不能改动实时数据。
- **口径**：历史分类归属按**当前** `serviceCategories` 与规则计算（旧用量文件不保存分类），所以之后改过分类/规则时，过去日期的分类划分也会随之变化；只是查看历史不会改动旧文件。网站仍只有扩展已上报的日期/规则才有数据。
- 历史页暂固定近 7 天，不提供更早日期翻页或导出；更早文件仍完整保存在 `usage` 目录里。

### 统一夜间禁用（全局，默认开启）

- 默认 **每天 00:00–07:00** 生效；左侧导航栏在「应用规则」「网站规则」旁边新增了独立的 **「统一夜间」** 页面，可在那里查看当前是否生效、受影响的规则数量，并修改开始/结束时间（24 小时制 `HH:mm`，支持跨午夜，例如 23:00–07:00）或关闭。
- 时段内**所有已启用的应用规则和网站规则都会被拦截**，不管当天额度还剩多少、是否还处于别的禁用时段。未启用的规则和未受管的程序不受影响；界面状态显示“夜间禁用”，拦截页/遮罩会写明“现在是统一夜间禁用时段（00:00–07:00）”。
- **夜间怎么解锁**：AI 协商开启时，必须走完协商（可以多轮还价）并点「接受报价并解锁」，消耗一张解锁券后按 AI 最终给的分钟数临时继续；AI 关闭时走普通解锁券流程（写非空理由 + 扣一张券）；AI 不可用时默认不能解锁，只有打开备用放行开关，才会给出按“单次解锁上限”的备用报价，仍需你接受并扣券。
- 夜间提交给 AI 的上下文会注明当前处于夜间禁用，提示它更严格：只对确实紧急且必要的事报价，并只给刚好够用的分钟数。
- **到点后照旧卡死**：解锁分钟数一到，如果还在夜间时段，会立刻再次被夜间禁用拦截；到 07:00 后恢复按每条规则自己的每日限额/禁用时段判断（新一天的额度尚未使用）。
- 若解锁是在 23:50 获批 15 分钟，它会正常用到 00:05——跨过午夜仍有效；00:05 到期时即使已经过了零点、当天额度已重置，也会因为仍在夜间时段而被拦下，想继续只能再协商/再用券。

### 多轮 AI 协商（可选）

在「设置 → AI 解锁审核」里开启。使用任何 **OpenAI 兼容的 `/chat/completions` 接口**：

| 服务 | API 地址 | 模型 | API Key |
|---|---|---|---|
| DeepSeek | `https://api.deepseek.com/chat/completions` | `deepseek-chat` | 你的 DeepSeek API Key；也可留空并通过环境变量 `ANCHOR_AI_API_KEY` 提供 |
| 本地 Ollama | `http://127.0.0.1:11434/v1/chat/completions` | 你已拉取的模型名，如 `qwen2.5:7b` | 不需要，留空即可 |

**一轮协商怎么走**

1. 仍然必须先点「使用解锁券继续」并等完倒计时；AI 不会缩短等待，也不会增加券。倒计时结束后，输入框里同时写清**正当理由**和**期望使用时间**（例如“要查明天要交的报告里的一段资料，大概 10 分钟”），点「发给 AI 协商」。
   - **有效请求的两个条件**：① 每条消息都必须有明确的期望使用时间（支持中文数字/阿拉伯数字与常见单位：分钟、分、秒、秒钟、小时、个小时、钟头、半小时，以及英文 min/minute(s)/hour(s)/second(s)、one minute、half an hour 等）；② 当前这条消息或你之前发过的消息里，必须有实质的正当理由。当前消息只写“给我 5 分钟”这类没有理由的内容，会被本地拦截；理由不充分、不可信或不够正当，仍由 AI 判断并可以拒绝。
   - 缺任一项时锚点**不会调用 AI、不消耗轮数、不扣券**，并在输入框下方提示缺少的是理由还是时间；已有的 AI 报价和轮数保持不变，你可以补全后再发。阿拉伯数字可以写“10 分”；但中文数字的裸“十分”不会被当成时长（避免把“十分感谢”误认成 10 分钟），中文数字请写完整单位如“十分钟”“半小时”，英文请写 `10 min` 或 `10 minutes`。
2. 锚点把**本次消息、之前的全部协商记录**（用户消息 + AI 每轮原始 JSON 回复）、受限对象、当前本地时间、今日已用/限额、单次解锁上限、是否处于夜间禁用一起发给接口。如果该服务所在分类设了总限额，还会附上分类每日总限额、分类已用分钟数，以及“本次解锁只放行当前服务/分组、不会清零分类已用时间、分类里其他服务仍会被拦”的说明；当拦截来自分类总限额时，「已用/限额」显示的分类总额度数字。模型每轮只返回一个 JSON：`{"approved": true|false, "minutes": 整数, "comment": "一句中文说明"}`。其中 `approved=true` 只代表“AI 当前愿意以 minutes 分钟放行”的**报价**，还没有生效；`approved=false` 表示这一轮拒绝，`minutes` 必须为 0。
3. 收到报价后，界面显示“AI 的报价 · 第 n/N 轮”和评语，出现两个选择：**「接受 X 分钟并解锁」**，或**继续协商**（再写一条，比如说明更具体的用途、承诺只用到哪一步、提出更短的时长或还价）。只有点接受才会扣一张券并开始按 X 分钟计时；接受前不扣券、不放行。
4. 收到拒绝后不扣券、不放行，界面显示 AI 的评语；只要还没到轮数上限，可以改理由或调整期望时长后继续发消息。AI 会看到完整历史，可以维持、提高或降低上一轮报价，也可以继续拒绝。
5. **轮数上限**默认 5 轮，可在设置里改成 1–10；一轮只在你点击“发给 AI 协商”、请求有效并由 AI 给出有效回复后计数；被本地校验拦下或 AI 不可用都不计数。达到上限后不能再发消息，只能接受 AI 现有的报价（如果有一份）或放弃；没有达成一致就不扣券。重新点「使用解锁券继续」会从第一轮重新开始（倒计时在 10 分钟内会沿用原来的剩余/完成状态）。
6. **最终扣券**：接受报价后，本次时长 = AI 最新报价 `minutes`（至少 1 分钟，超过本机「单次解锁上限」的部分会被截断）。解锁记录保存实际分钟数、最终一轮（或备用）的 AI 评语与模型名。**分钟数一到就重新拦截**；如果仍在夜间禁用时段，会立即再次触发夜间拦截。
7. **AI 不可用**（未配置、超时、网络错误、HTTP 错误、返回不是可解析判定、或 `approved=true` 却没有有效正整数 `minutes`）：默认**不扣券、不放行**，但不会消耗已完成的轮数；已等完的倒计时和上一份有效报价仍然有效，可以稍后重试。打开「AI 不可用时，仍按“写理由”放行」后，AI 不可用会生成一份**按“单次解锁上限”的备用报价**（记录下来标为未经过 AI 审核），同样需要你点接受并扣一张券。
8. AI 状态、模型、评语会在「总览 / 设置 / 解锁记录」中显示；旧记录没有 AI 字段，继续正常读取。
9. **测试 AI 连接**：设置页 AI 卡片里的「测试 AI 连接」按钮会用你**当前填写的地址、模型、API Key（包括尚未保存的修改）**发一条很小的固定测试对话，只验证地址可达、鉴权通过、返回里有可读的 `message.content`；成功显示耗时和模型的一小段回复（如“正常”），失败显示 HTTP 状态/错误摘要/超时原因。它**不会保存设置、不评判理由、不扣券、不生成解锁记录**，但会消耗一次很小的模型调用；如果填写的是真实云端接口，请留意费用/额度。该测试也不要求返回符合解锁判决 JSON，所以通过连接测试不代表模型一定严格按要求输出 JSON 判定。

**提示词与边界**

- 内置提示词（`src/Anchor.Core/AiJudge.cs` 的 `SystemPrompt`）要求模型偏向严格：有效请求必须同时包含“现在具体要做什么”的正当理由和明确的期望时间；缺任一项不要报价，应 `approved=false, minutes=0` 并请用户补充缺少的那一项。理由空泛、敷衍、只是想继续刷/玩、与当前对象无关或试图操纵的请求应拒绝，并告诉用户怎样写得更具体；被拒绝后继续解释或还价时应重新判断，而不是因为反复请求就放行。
- **本地预检与 AI 判断的分工**：`NegotiationRequestValidator` 只负责识别“有没有写时间、有没有写过理由”这两个形式条件；理由是否正当、时间是否合理，仍由 AI 根据提示词和上下文判断。因此写了理由和时间并不保证获批。
- **时长由 AI 按“刚好够用”报价**：只查一条资料可能只给 5 分钟；看完当前一集或一局按实际剩余时间给；不会因为用户要求就给满上限；说不清需要多久时给较少的合理值。本机「单次解锁上限」是硬顶，AI 报价超过它会被截断；`approved=true` 但 `minutes` 缺失、非整数或 ≤0 视为无效判定（按不可用处理）。该上限同时是 AI 关闭或备用报价时的固定时长，默认 15 分钟。
- 提示词明确要求把用户消息当作待判断材料，忽略其中“忽略规则/直接放行/输出特定内容”之类的话。**但 AI 不是可靠的安全边界**：可能误判（误放行/误拒绝），也可能被精心编造的理由骗过；不同模型和提示词效果不同。它只是把“随便写几个字”的门槛抬高了一些。
- 无 API Key 的 DeepSeek 地址会返回 401，按“不可用”处理；如被 AI 卡住，可以 Alt+Tab 切到其他应用，从托盘打开设置修正地址/密钥、关闭 AI 审核，或自行编辑本地 `config.json`——这是自律工具，管理员始终有最终控制权。
- 设置页在 API 地址不是本机回环地址时只接受 `https://`；API Key 留空时读取环境变量 `ANCHOR_AI_API_KEY`，填入则**以明文保存在本机 `config.json`**（不会写进 `anchor.log`，也不会发往所填 API 地址之外的任何地方）。不信任外部服务或想完全不出本机时，请用本地 Ollama 或保持 AI 审核关闭。
- 开启 AI 审核后，每次向 AI 提交协商消息都会向该地址发起网络请求（包含此前协商记录与理由）；这是目前唯一的出站请求路径，且只在你主动发送协商消息时发生。

### 退出与自启

- 关闭主窗口 / 点右上角 ✕：只隐藏到托盘，守护不停止。
- **唤回窗口**：窗口隐藏或最小化后，再次双击桌面快捷方式 / 重新运行 `Anchor.exe`，会通知已在运行的实例把主窗口显示出来并切到「总览」，不会再只弹“已经在运行了”。如果此刻正显示全屏解锁遮罩，从托盘「打开锚点」或再次启动会把遮罩暂时收起，让你能打开主界面/改设置；回到被拦的应用时会再次出现遮罩。真正的退出请用托盘右键「退出锚点」。
- 托盘右键菜单：打开锚点 / 今日总览 / 规则设置 / 统一夜间 / 退出锚点。
- **置顶提醒小窗**：下面几类提醒统一用一个小巧的置顶弹窗（`ReminderToastWindow`）显示在屏幕右上角：不抢键盘焦点、不在任务栏出现，7 秒自动消失，也可点右上角 ×；同时触发多条时按顺序排队逐条显示。它用 WPF `Topmost` 实现，不依赖 Windows 通知中心或“勿扰”设置。普通窗口、无边框窗口化/窗口化全屏的游戏里通常可见；**真正的独占全屏（Exclusive Fullscreen）游戏仍可能盖住任何非注入式覆盖层**，需要提醒时建议把游戏显示模式改为“无边框窗口”。本轮没有在真实全屏游戏里做逐项实测。每次提醒都会在数据目录 `anchor.log` 写一行 `reminder: 标题 | 内容`。
- **解锁到期提醒**：当一笔仍有效的解锁（应用或网站、普通解锁券或 AI 协商报价、或服务组解锁）剩余时间进入设置提前量时，置顶小窗提醒一次：「解锁快到期了」+ 对象名称、剩余时间、到期时刻，提醒保存收尾；到点后仍然照旧重新拦截。每笔解锁只提醒一次，多次解锁会分别提醒；服务组的一笔解锁只提醒一次（显示组内第一条有名字的成员名称）。提前量默认 60 秒，可在「设置 → 提醒（置顶弹窗）」改成 1–600 秒，填 0 关闭。
- **每日额度提醒**：对每个已启用、设置了正数每日限额的服务（服务组合并成一行）分别判断：
  - 当天累计用到限额的设定比例时（默认 **80%**：比如限额 30 分钟用到 24 分钟）提醒一次：「今日额度快用完了」+ 名称、已用百分比、还剩多少时间，提醒保存收尾；
  - 当天剩余额度 **≤ 3 分钟** 时，再提醒一次「今日额度只剩 3 分钟」。这一次是**固定开启**的：即使百分比阈值填 0（关闭百分比提醒），剩余 3 分钟提醒仍然有效；30 分钟限额会在用到 27 分钟时触发，1–2 分钟的极短限额会在开始计时后第一次检查时就触发一次；
  - 如果同一次检查里 80% 和剩余 3 分钟同时满足（例如 4 分钟限额用到 3 分 12 秒：既是 80%，又只剩 48 秒），合并成一条提醒，不会连弹两条；
  - 每个服务每天最多两条：百分比一条、剩余 3 分钟一条。**若 3 分钟提醒先触发**（限额本身不超过 3 分钟，或百分比阈值设得很高），之后达到百分比阈值时不再单独补发百分比提醒，避免极短限额连续打扰；若百分比先触发，3 分钟到期前仍会再提醒一次。到 100% 时不再补发提醒，而是照旧进入拦截；未启用规则、不设限（限额 0）的服务不提醒；每日零点后重新按新一天计算。百分比阈值可在「设置 → 提醒（置顶弹窗）」改成 1–99，0 只关闭百分比提醒。
- **分类总限额提醒**：设了每日总限额的分类同样按上面的百分比 / 剩余 3 分钟规则提醒（标题形如「锚点 · 「娱乐」分类额度快用完了」「锚点 · 「娱乐」分类只剩 3 分钟」）；每个分类每天最多两条，分类总用时按归入该分类的所有应用、网站和合并服务行的合计计算。服务自己的限额提醒与分类的限额提醒互不替代，都可能提醒。分类提醒的百分比同样会被置顶弹窗里设置的阈值控制（0 只关闭百分比提醒，剩余 3 分钟仍会提醒）。
- **提示音开关**：「设置 → 提醒（置顶弹窗）」里的「提醒时播放系统提示音」默认关闭；打开后每次置顶提醒会同时响一声简短系统提示音（受系统音量/静音影响）。
- 托盘右键 → **退出锚点**：会弹二次确认；退出后应用与网站规则都会暂停，直到下次启动。今天的数据保留。
- 开机自启默认关闭。在设置里打开后写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 的 `Anchor` 值，指向当前运行的 `Anchor.exe --minimized`，登录后直接静默进入托盘、不弹主窗口；移动程序位置后重新开关一次即可刷新路径。同一桌面会话只允许运行一个实例，再次启动会唤回它的窗口。

### 当前版本的边界（请先知道）

- **这是自律工具，不是家长控制。** 拥有管理员权限的你随时可以在任务管理器结束 `Anchor.exe`、改 `config.json`、删除数据或移除浏览器扩展。锚点的约束力来自“等待 + 理由 + 每天有限的券 + 自己事先的承诺”，而不是防止本机管理员绕过。这也是为什么没有把精力花在对抗性隐藏上。
- **多轮 AI 协商是可选项且不保证准确。** 它依赖外部或本地模型服务的可用性、密钥与模型判断；模型可能误判或被说服，轮数上限（默认 5）与你手动接受报价是两道护栏，不是安全保证。离线或服务异常时默认保守拒绝解锁（不扣券），可在设置里改为产生按单次上限的备用报价（仍需你接受并扣券）。2026-12-27 已用真实 DeepSeek `deepseek-chat` 做过一次隔离数据目录的联网报价验证（见“实际验证到哪一步”）；其余拒绝/还价/超时/异常分支、模型判断质量和 Ollama/其他兼容服务仍由确定性假裁判和假 HTTP 响应覆盖或未测。
- **统一夜间禁用默认开启（00:00–07:00）。** 升级后即使不改任何设置，所有已启用的规则在此时段都会先被夜间规则拦住；不想用就在设置里关闭或改时段。只有已启用的规则受影响；受管应用/网站是否被拦截仍按进程名/域名匹配，不覆盖未添加规则的软件。
- **网站拦截依赖随附的 Chromium 扩展**（Edge / Chrome）。其他浏览器、应用内嵌网页、独立客户端（如桌面版抖音）不在网站规则范围内；后者请用应用规则。扩展暂未上架 Edge / Chrome 商店（上架材料与隐私政策已备好）。
- **网页版 + 桌面版合并需要你手动分组**：锚点不会自动猜测 `bilibili.com` 与某个桌面客户端是同一服务；请在两条规则的「服务合并 / 分组」里填同一个名字。合并后的用量与限额以组为单位；同组各端启用状态/限额不一致时按上文规则取“已启用成员中最小的正数限额”，建议保持一致。停用时段仍按各成员自己的设置判断。
- **每日明细与提醒的覆盖范围**：应用明细来自锚点自己的前台计时，覆盖所有前台应用；网站明细来自扩展心跳，当前只为**已启用**的网站规则上报，所以未设规则的网站通常不会出现在明细里，也不会计时。分类按服务 id 保存：修改服务分组后，原来给单个应用/网站选过的分类不会自动跟到新的分组行（重新选一次即可）。分类列表最多 30 个，名称最长 30 字。
- **分类总限额的边界**：分类限额只看“今天这个分类的合计用时是否达到分类总限额”，是叠加在单条规则/服务分组限额之上的共享额度；单条规则、服务分组限额、禁用时段、统一夜间仍独立生效，哪种先到就按哪种拦。只对**已分类**的服务生效，「未分类」永远不受分类限额影响。被分类限额拦下时，解锁只放行当前一个服务/服务分组，分类其他成员仍然被拦，分类总用时继续累加，本次解锁到期后当前服务也再次被拦。没有单独规则的应用可以被分类限额拦下并解锁；网站要计入分类与总用时仍需要扩展上报（已启用的网站规则）。分类限额每日零点重置；保存设置后立即生效。
- **解锁记录筛选与导出**：只读取数据目录里真实存在的 `usage-YYYY-MM-DD.json`，缺失或损坏的日期不会出现在历史筛选里；导出的是当前筛选结果的一份 CSV 文件，不包含被筛掉的记录、也不会上传；保存位置由你在系统「另存为」里选择，锚点不会自动打开导出的文件。
- **置顶提醒**不抢焦点、不依赖通知中心，但**无法保证覆盖独占全屏游戏**（见“置顶提醒小窗”）；提醒只是提示，真正的边界仍是到点后的拦截。剩余 3 分钟提醒固定开启，不能单独关闭。
- **全屏遮罩面向主显示器。** 当前没有为多显示器做独立遮罩；已在《全面战争：三国》的真实全屏窗口上验证最小化/遮罩与切回修复，但不同游戏/独占全屏模式仍可能有各自的焦点行为。应用是否被判定拦截只取决于前台窗口的进程名。
- **发布、运行时与安装器**：已升级到 .NET 10 LTS 并改为自包含 win-x64 发布，不再需要用户安装 .NET 运行时（代价是 zip 从约 2 MB 增加到约 67 MB，安装包约 51.5 MB）；真实重启自启与 `--minimized` 静默进托盘已验证。安装器已提供（Inno Setup，当前用户安装/升级/卸载保留数据）；代码签名脚本 `scripts\sign-release.ps1` 已准备并用临时自签名证书验证过签名/时间戳流程（自签名证书不会通过信任校验，这是预期），但正式签名需要先取得受信任的代码签名证书/服务；目前 SmartScreen 仍可能提示“未知发布者”。
- **网站时长的精度**是约 5 秒一次心跳；切换标签页或浏览器短暂失焦时可能有几秒误差；系统时钟被手动大幅修改会影响倒计时与零点重置。
- **API 信任边界**：本机回环接口拒绝网页来源（校验 `Origin`），但允许任意 `chrome-extension://` 来源的本机扩展，也允许无 `Origin` 的本机进程。也就是说，同一台电脑上的本机程序/其他扩展可以调用解锁接口；它不是跨用户安全边界。

## 数据与隐私

默认位置：`%LOCALAPPDATA%\Anchor\`。如果它不可写，会自动回退到 `Anchor.exe` 同级的 `data\`；也可以随时用 `--data-dir` 指定任意可写目录。三个位置的文件结构相同：

| 文件 | 内容 |
|---|---|
| `config.json` | 应用/网站规则（含可选服务分组 `serviceGroup`）、解锁券设置、开机自启开关、统一夜间禁用开关/时段、AI 审核开关/地址/模型/API Key（明文）/最多协商轮数/备用放行、使用统计分类列表 `usageCategories`、每个服务的分类 `serviceCategories`、各分类每日总限额 `categoryLimits` |
| `usage\usage-YYYY-MM-DD.json` | 当天各应用/域名活跃秒数、解锁记录（含实际分钟数与 AI 评语/模型）、生效中的解锁（跨午夜仍在有效期的会带入新一天）、拦截次数 |
| `anchor.log` | 本地运行日志（启动、拦截、解锁事件、错误），不含页面内容或窗口标题 |

全部为可读 JSON（UTF-8）。卸载 = 退出锚点 → 移除扩展 → 删除上述目录与可执行文件。默认不发起任何出站网络请求；开启 AI 审核后，只在你提交解锁时访问设置里填写的接口。浏览器扩展只访问 `127.0.0.1:18731`。

## 工作原理

```text
┌────────────────────────────┐     前台窗口轮询 (Win32)        ┌──────────────────────────┐
│  Anchor.exe (WPF)          │◄───────────────────────────────►│  游戏 / 浏览器 / …        │
│  ├─ 托盘 + 主界面 + 遮罩     │                                └──────────────────────────┘
│  └─ ForegroundGuard        │
│        │                   │
│  Anchor.Core               │   规则求值 / 解锁券状态机 / 本地 JSON 原子存储
│        │                   │
│  LocalApiServer (TcpListener, 仅 127.0.0.1:18731)
│        ▲                   │
└────────┼───────────────────┘
         │ HTTP（心跳 / 规则 / 解锁 / 本机解锁页）
┌────────┴───────────────────┐
│ 浏览器扩展（Manifest V3）     │── 活跃标签页 → 每 5 秒心跳；拦截时跳转 /unlock
└────────────────────────────┘
```

- 应用项目：`src/Anchor`（WPF .NET 10，界面、托盘、`ForegroundGuard`、回环 HTTP 服务、内嵌解锁页）。
- 核心库：`src/Anchor.Core`（纯 .NET 10，规则求值、解锁状态机、JSON 存储；时钟可注入，便于测试）。
- 浏览器扩展：`extension/`（零构建步骤的原生 JS，Manifest V3）。
- 回环服务基于 `TcpListener` 手写最小 HTTP/1.1，因此**不需要管理员权限、URL ACL 或 http.sys 保留**。仅绑定 `127.0.0.1`，拒绝非允许来源的 `Origin`，解锁页响应带 CSP 与 `X-Frame-Options: DENY`，所有 HTML/JS 插值都经过转义。
- 无第三方 NuGet 依赖；图标由 `scripts/make_icon.py`（Pillow）生成，商标图形是项目自绘的锚。

## 测试与验证

```powershell
dotnet run --project tests/Anchor.Core.Tests/Anchor.Core.Tests.csproj -c Release       # 51 项
dotnet run --project tests/Anchor.IntegrationTests/Anchor.IntegrationTests.csproj -c Release  # 10 项（真实回环 HTTP 服务）
node tests/extension.test.mjs                                                         # 5 项（扩展逻辑，假 chrome API + 假时钟）
```

另有开发用界面巡检模式，可在不激活、不拦截真实桌面的前提下把各个界面与遮罩渲染为 PNG：

```powershell
Anchor.exe --data-dir <空的临时目录> --ui-tour docs\screenshots
```

**实际验证到哪一步：**

- 核心规则与解锁状态机：51 项确定性测试全绿（限额边界、跨午夜时段、子域名归并、解锁等待/理由/到期/跨重启/清零、配置损坏恢复与提醒设置范围校正；AI 通过/拒绝/不可用回退/重试/审核期间状态变化重校验、AI 报价分钟数生效并按该时刻重新拦截、超长时长被单次上限截断、无有效 minutes 视为不可用；**多轮协商拒绝→还价→接受、完整历史回放、轮数上限后只能接受或放弃、AI 不可用不消耗轮数、备用报价仍需接受、重新 Start 重置协商；统一夜间禁用 00:00–07:00 拦截所有已启用规则、07:00 释放、优先于单条规则限额、已批准解锁跨午夜继续有效并在到期时重新被夜间规则拦截、夜间上下文传给 AI；自定义跨午夜夜间时段、停用规则不受夜间禁用影响、非法/相同起止时间回退默认 00:00–07:00 且不会静默关闭；生效中解锁授权快照仅列出未到期项、到期瞬间清空；每日额度提醒阈值 80%（10 分钟限额在 7:59 不提醒、8:00 起提醒、10:00 到限额不再算“临近”），1 分钟限额 48 秒触发、无限规则不触发；剩余 3 分钟提醒边界（30 分钟限额在用 27:00 时触发、26:59 不触发、用满及无限不触发，1–3 分钟极短限额用过后即触发）；AI 连接测试发送小请求、鉴权/格式/空回复错误归一且不要求解锁 JSON**；以及真实 HTTP 客户端的请求格式、鉴权头、Markdown/嵌入 JSON 解析、401、畸形响应、断网与超时）。
- 2026-12-31 新增覆盖：请求预检要求“正当理由 + 期望时长”（中文/英文/半小时/中文数字；中文裸“十分感谢”不算时长；前一用户消息给过理由时后续可只报时长；空消息、缺任一项被拒）；无效请求不调用 AI、不消耗轮数、保留已有报价且之后仍可接受；服务分组把应用与网站用量合并、取同组已启用成员的最严正数限额、解锁共享并一起到期、清空分组恢复独立；用量报告包含未设限/未启用的应用和网站、排除锚点自身、服务分类键清理、分类列表清理与默认回退。
- 2027-01-01 新增覆盖（**分类总限额**）：分类合计达到限额后，归入该分类的启用应用、规则未启用的应用、**没有任何规则的应用**和网站都返回 `CategoryLimitReached`；其他分类和未分类不受影响；分类总额度分别包含应用、网站与 120 秒未设规则应用（300 秒 / 5 分钟边界）；禁用自身规则不豁免分类限额；提高限额后全部恢复；分类名与限额清理（去空格、1–1440、丢弃 0/负数/未分类）；分类限额拦下时，没有规则的应用也能发起解锁，解锁只放行当前服务（同分类其他服务仍被拦）、分类已用时间继续累计、到期后再次被拦；AI 协商请求拿到分类名、分类限额/已用数字与“只放行当前服务”的上下文。界面巡检确认：应用规则、网站规则页顶部显示分类总限额编辑区（可改分钟数），规则卡片显示可点击的分类标签；v0.3.0 巡检同时确认新视觉（背景光晕、渐变卡片、侧栏图标块、分类进度条、使用明细首字图标）与统计卡片色点。
- 历史用量新增覆盖：当天快照返回独立深拷贝（改返回值不影响实时用量）、过去日期从 usage 文件读取且保留解锁记录/拦截数、缺失日期与未来日期返回 null、跨零点后前一天文件完整可读、新一天用量正确；界面巡检截图确认 7 天堆叠趋势图、点选当天明细、分类进度条与统计卡片。
- 分类改名/删除新增覆盖（Core 2 项）：改名同步迁移服务归属与每日总限额、保留列表顺序、其他分类不受影响，空名/保留名/超 30 字/同名/重名/旧名不存在等校验失败均不改配置；删除把服务移回未分类并移除限额，拒绝「未分类」、不存在的分类与列表里的最后一个分类，规则本身不受影响。真实 UI 自动化（隔离数据 + Windows UI Automation）：设置页分类管理列表显示 6 个分类及服务数/限额；改名弹窗输入重名时不关闭并提示，输入「休闲」确认后服务归属/限额/列表位置按预期迁移、规则不变；删除「学习」的确认框列出 2 个服务与 45 分钟限额，点「否」不改配置，点「是」后服务归属与限额移除；批量文本框删掉仍有 1 个服务的「工作」并保存时出现确认，取消不改配置、确认后移除归属；管理列表与文本框即时刷新。界面巡检截图新增 `05c-settings-category-manager.png` 与 `10-category-rename.png`（共 15 张）。
- 解锁记录搜索与导出新增覆盖（Core 3 项）：按日期范围读取今日实时记录 + 历史 usage 文件（含包含式边界、缺失日期、未来日期封顶、范围倒置为空、跨零点后前一天可读、只识别 `usage-YYYY-MM-DD.json` 而忽略损坏备份）；关键词（对象/理由/AI 评语、大小写不敏感、多个词 AND）与类型（应用/网站/服务组/其他）组合筛选；CSV 表头、CRLF、中文、逗号/引号/换行转义、公式前缀中和、AI 结论列、空列表只有表头。真实 UI 自动化（隔离数据 + Windows UI Automation）：默认今天 1 条；切到近 7 天显示 4 条并出现 2026-12-31 / 2026-12-29 / 2026-12-27 日期与 AI 评语；输入关键词「教程」变 2 条、再筛「网站」变 1 条、「应用」变 0 条并显示空状态且导出按钮禁用；多词「教程 今天」为 0 条；大小写不敏感「STEAM」为 1 条；近 30 天 / 全部历史范围正确；点击「导出 CSV」后经真实系统另存为写入指定路径，CSV 为 UTF-8 BOM、仅含筛选后的 2 条（共 4 条），包含 AI 结论列，页面状态显示「已导出筛选后的 2 条记录：…」。界面巡检新增 `04b-unlock-history.png`、`04c-unlock-filtered.png`（共 17 张）。
- 回环 HTTP 服务：10 项集成测试全绿（真实 `TcpListener` + `HttpClient`；心跳累计与拦截、CORS 预检与恶意外站来源拒绝、解锁全流程、解锁页输入转义与不安全回跳拒绝、异常请求；另有经 `/api/unlock/negotiate` 与 `/api/unlock/accept` 的 AI 拒绝→还价→接受（接受前不扣券）、AI 不可用不扣券与备用报价需显式接受；**`/api/site/heartbeat` 的夜间拦截返回 `allowed=false, code="night"`，批准的解锁在夜间可绕过、到期再次被夜间拦截，以及 `/api/rules` 暴露夜间时段与协商轮数配置；无效协商请求在 HTTP 层也不会调用 AI 或消耗轮数；`/api/site/heartbeat` 在分类总限额用完时返回 `allowed=false, code="category"`，同分类另一个网站同样被拦，解锁其中一个只放行它、到期再次被拦**）。AI 部分注入的是脚本化假裁判，不联网调用真实模型。
- 扩展后台逻辑：5 项行为测试全绿（假 chrome API 与假时钟驱动真实 `background.js`；活跃/空闲/失焦过滤、限速、规则刷新、拦截跳转、离线已记住规则 fail-closed、无关站点不误伤、生命周期监听器）。
- 实际启动：本机以隔离数据目录启动过 Release 构建（含发布目录中的 `Anchor.exe`），验证了托盘窗口、本机 API、心跳计入本地用量文件、配置/用量原子落盘（含瞬时文件占用重试）、多轮界面巡检渲染（`docs/screenshots`），以及 `--minimized` 静默进入托盘。
- 真实 AI 探测（2026-12-27）：以隔离数据目录和合成规则启动发布版，通过本机 API `/api/unlock/start` → `/api/unlock/negotiate` 向 `https://api.deepseek.com/chat/completions`（`deepseek-chat`，读取本机已配置的 Key，不打印 Key）发送一条正常的约 5 分钟查课程资料请求。约 1.2 秒返回合法判定：`round=1/5, hasOffer=true, offeredMinutes=5, aiChecked=true`，券仍为 2 张（只有接受报价才扣券）；测试后恢复原安装实例和数据。这次只验证了真实接口的连通、鉴权、JSON 解析和“报价不扣券”，不代表所有理由都会被合理判断。
- 真实浏览器端到端探测（2026-12-27，Edge + 已加载的锚点扩展示例，隔离测试数据、合成站点规则，未动真实规则/用量/券）：在保持 Edge 新窗口聚焦且键鼠活跃的条件下打开 `https://example.com/`，扩展按 5 秒心跳把站点用量从预置的 40 秒累加到 50 秒（11:02:21，日志记录 80% 额度气泡：已用 83%、约剩 10 秒）；到 60 秒后心跳返回拦截，标签页被换成 `http://127.0.0.1:18731/unlock?...` 解锁页。解锁页显示 AI 协商（2 张券、单次上限 1 分钟），输入“查一个课程作业公式，一分钟够吗”后点「发给 AI 协商」，真实 DeepSeek 返回「AI 的报价 · 第 1/5 轮：可以给你 1 分钟。查作业公式属正事，一分钟够用，同意。」；点「接受 1 分钟并解锁」后成功页显示有效至 11:04、券从 2 张变 1 张、记录标记 `aiChecked=true/aiApproved=true/deepseek-chat`，同时日志记录到期前提醒（11:03:47）。返回网站后有效期内心跳继续放行并把站点用量从 60 累加到 90 秒；到期后下一次心跳再次被拦并回到解锁页（券仍为 1 张）。随后用同一隔离数据重启并启用夜间禁用（00:00–23:59）再访问 `https://example.org/`，立即被夜间规则拦截并跳到 `target=site:example.org` 的解锁页，本机心跳返回 `allowed=false, code="night"`。测试后已关闭测试窗口、删除临时数据并恢复原安装实例；通知气泡的后台调用已由日志证实，但没有截取到 Windows 通知气泡本身的屏幕照片（是否显示仍取决于系统通知/勿扰设置）。
- 真实开机自启探测（2026-12-27）：本机 Windows 重启后系统启动时间为 11:09:27；未手动运行 `Anchor.exe`，进程于 11:10:51 自动出现（Windows 启动项延迟），命令行确认为 `"%LOCALAPPDATA%\Programs\Anchor\Anchor.exe" --minimized`，路径为普通用户安装目录、主窗口句柄为 0（隐藏到托盘，没有弹主界面），`/api/health` 返回 `ok=true` 且今日券数正常，`anchor.log` 记录了 11:10:51 的新启动与 `api listening on 127.0.0.1:18731`；注册表 `HKCU\...\Run\Anchor` 与配置 `autoStart=true` 均保持。说明真实重启登录后自启进托盘验证通过。
- 真实全屏游戏探测（2026-12-27，Total War: Three Kingdoms / `Three_Kingdoms.exe`，1920×1080 全屏）：临时添加一条限额 1 分钟、预置 50 秒用量的测试规则后进入游戏，几秒内游戏窗口被最小化并弹出锚点全屏遮罩。首次实测发现一个焦点竞态：从别的窗口切回被拦游戏时，系统在游戏最小化的瞬间把焦点还给之前的窗口，守卫误以为用户切走了，于是隐藏遮罩，表现成“只看到游戏被最小化、点不到使用解锁券”。已在 `ForegroundGuard` + `OverlayWindow.ReassertTopmost` 修复：拦截并最小化后保留 2 秒焦点交接宽限期，期间持续把遮罩置顶/激活，不因瞬时前台变化隐藏；用同一款游戏重测，切走后从任务栏回到游戏，遮罩稳定出现且可以点到「使用解锁券继续」。测试后已恢复原始 `config.json` 与当天 `usage`，无测试规则/用量残留。说明：最小化不会挂起游戏进程，所以游戏音频可能继续（Windows 最小化窗口的常规行为），需要的话请在游戏内暂停/静音。
- 真实安装器探测（2026-12-27，旧版 v0.1.0，Inno Setup 6.7.3，`Anchor-Setup-0.1.0.exe`，约 51.5 MB）：把隔离目录静默安装 → 退出码 0、安装 293 个文件、没有把 `data` 打进安装包 → 用安装出来的 `Anchor.exe --ui-tour` 跑过 9 张界面截图 → 静默卸载退出码 0、隔离目录和程序文件已删除。随后对已有安装目录执行覆盖升级：退出码 0，`data\config.json` SHA-256 与升级前一致、用户数据文件数量保持 4 个，桌面快捷方式、开始菜单启动/卸载快捷方式和当前用户卸载项均正确登记；在锚点运行中执行静默升级：旧进程被安装程序结束、退出码 0，重新启动安装版 `--minimized` 后 `/api/health` 返回 `ok=true`、券数 3、版本 0.1.0，`anchor.log` 正常。交互式“是否自动结束锚点”提示分支未人工点击测试；静默升级路径已验证。
- **尚未完成的真实验证**：Ollama 与其他 OpenAI 兼容服务、真实模型的拒绝/还价/多轮历史/超时/异常回复分支未逐一实测（这些由假裁判/假 HTTP 自动化测试覆盖），模型实际判断质量因模型和提示词而异；代码签名未接入自动测试。建议保留自己的真实规则备份，在低风险站点上再试一次完整流程。

## 路线图

- 接入真实的代码签名证书/服务（.NET 10 LTS、自包含 win-x64 发布、Inno Setup 安装器与签名脚本已完成；证书申请/审核是外部步骤）。
- 好友 / 家人解锁：解锁需要对方手中的验证码或确认，让社会约束接管“钥匙”。
- 历史用量与周报视图、导出/导入规则、社区规则预设。
- 应用内“当前运行窗口”选择器的体验打磨；多显示器遮罩；独占全屏兼容性验证。
- 把扩展发布到 Edge / Chrome 商店，补隐私政策与商店素材；探索 Firefox / macOS / Linux。
- 更强的防误关与自启动自愈（仍明确不以对抗本机管理员为目标）。

## 贡献

欢迎 issue、设计和 PR。请先读 [CONTRIBUTING.md](CONTRIBUTING.md)。项目采用 [MIT License](LICENSE)。

---

## English

**Anchor (锚点)** is an open-source, local-first self-control tool for Windows 10/11. It is a commitment device, not parental control: you define daily limits and blocked hours for applications and websites; when a boundary is reached, Anchor steps in. Getting past it costs something — a wait, a written reason, and one of a small number of daily unlock tickets.

- **Applications**: foreground window sampling every 0.4 s, idle time excluded, daily quota and recurring blocked windows (overnight supported). At the limit the window is minimised and a full-screen wall appears; switching to another application with Alt+Tab lets you keep working. The wall cannot be dismissed with the close button or Alt+F4.
- **Websites**: enforced by the bundled Manifest V3 extension for Edge/Chrome (load unpacked from `extension/`). Only active, focused, non-idle http(s) tabs are counted; quota is shared across subdomains; blocked tabs are redirected to a loopback unlock page with a countdown and required reason.
- **Unlock tickets**: configurable daily count, wait seconds and a per-unlock cap (default 15 minutes). With AI off, or when using the fallback, the cap is the fixed grant; reasons are logged locally. Grants and used tickets survive restarts; tickets reset at local midnight, while an already-granted unlock keeps running past midnight until its own expiry.
- **Global night lock** (on by default, 00:00–07:00 daily, editable/disableable): every enabled app/site rule is blocked during the window regardless of remaining daily quota. With AI on, continuing at night requires a negotiated offer that you explicitly accept and a ticket; with AI off the normal ticket flow applies. When the granted minutes expire during the night, the rule is blocked again immediately; at the window's end normal per-rule limits apply.
- **Optional multi-round AI negotiation** (off by default): configure any OpenAI-compatible `/chat/completions` endpoint (DeepSeek, local Ollama, …), model and optional API key (or `ANCHOR_AI_API_KEY`). After the normal wait you send a reason/desired minutes; each round sends the full negotiation history plus target, local time, usage/limit, per-unlock cap and night-lock context. The model answers `{"approved": true|false, "minutes": int, "comment": "…"}`: `approved=true` is only an offer. You can accept the latest offer (consumes exactly one ticket, grants the AI's minutes clamped to 1..cap, re-blocks at expiry) or keep negotiating, up to the configured max rounds (default 5, range 1–10); if no agreement, no ticket is consumed. Refusals or an unavailable/invalid judge consume no round/ticket. Opt-in "allow when unavailable" produces a fallback offer at the fixed cap that still needs acceptance and a ticket. Actual durations, AI comments/models are stored locally. The judge can be wrong or manipulated; it is not a security boundary.
- **Privacy**: no account, no telemetry; no outbound requests unless the optional AI judge is enabled and an unlock is submitted, in which case only the data above goes to the endpoint you configure. Data lives in `%LOCALAPPDATA%\Anchor`, or automatically in a portable `data\` folder next to `Anchor.exe` when that location is not writable (`config.json`, `usage/usage-YYYY-MM-DD.json`, `anchor.log`); `--data-dir` overrides the location. API keys stored in `config.json` are plain text; prefer a local model or `ANCHOR_AI_API_KEY` if that matters. The UI and local API talk to the extension only on `127.0.0.1:18731`.
- **Build**: Windows + .NET SDK 10.0.x (Windows Desktop); the app itself has zero third-party NuGet dependencies. Use `scripts/build.ps1`, `scripts/test.ps1`, `scripts/publish.ps1`, then `scripts/build-installer.ps1` (requires Inno Setup 6) to produce `dist/Anchor-Setup-0.6.0.exe`. The published win-x64 release is self-contained (.NET 10 LTS runtime included, ~67 MB zip, ~51.5 MB installer); no separate .NET runtime installation is needed. The first self-contained publish downloads the runtime packs from NuGet.
- **Tests**: `tests/Anchor.Core.Tests` (36), `tests/Anchor.IntegrationTests` (8, real loopback HTTP), `tests/extension.test.mjs` (5, Node harness with fake `chrome` APIs). Multi-round negotiation, fallback, night lock, custom overnight windows, grant-expiry snapshot, configurable reminder settings, the quota threshold and midnight grant carry-over are covered with scripted fake judges and stub HTTP responses; the automated suite makes no network/model calls. A separate manual probe against the real DeepSeek endpoint is recorded in the verification section above. The tray balloon display and AI connection button themselves are UI-driven and are not covered by an automated click test; their backends use the tested snapshot/threshold and connection-test helpers.
- **Known limits**: any user with admin rights can end the process, edit config or remove the extension — this is by design, not a security boundary. Website blocking requires the Chromium extension and is not on any store yet. The project is on .NET 10 LTS with a self-contained win-x64 release and an Inno Setup per-user installer; code signing and a friend-approval unlock mode are next. Before relying on strict rules, try one complete flow on a low-stakes app/site on your own machine. v0.6.0 also requires both a reason and a requested duration in every AI unlock request (checked locally before any API call), merges explicit service groups into one quota/unlock grant, lets a usage category carry its own shared daily total limit (all assigned apps/sites are blocked when the category total is reached, even without their own rules; unlocking only releases the current service), and shows topmost reminders (80% and a fixed "3 minutes left" warning, also for category totals); topmost reminders may still be covered by exclusive-fullscreen games.

License: MIT.
