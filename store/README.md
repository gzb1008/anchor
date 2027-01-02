# 锚点 Anchor · 扩展上架材料

这里是把「锚点 Anchor · 网站守护」提交到 Microsoft Edge Add-ons 和 Chrome Web Store 所需的资料。代码签名的桌面安装包不是上架前置条件；扩展由商店审核并在通过后由平台签名/分发。

## 目录

| 文件 | 用途 |
|---|---|
| `listing-zh.md` | 商店名称、简短说明、详细说明、分类、URL 等文案 |
| `permissions.md` | 每个权限的审核理由、单一用途、远程代码/数据使用问卷口径 |
| `screenshots/` | 商店截图（1280×800；含可重生成的 HTML 模板） |
| `../dist/Anchor-Extension-0.14.1.zip` | 由 `scripts\build-extension.ps1` 生成的提交包（manifest 在 ZIP 根目录） |
| `../docs/privacy.html` | 公开隐私政策与扩展权限说明的源文件，发布到 GitHub Pages |

## 公开链接（提交时填写）

- 主页 / 源代码：https://github.com/gzb1008/anchor
- 隐私政策：https://gzb1008.github.io/anchor/privacy.html
- 支持 / 问题反馈：https://github.com/gzb1008/anchor/issues
- 桌面版下载：https://github.com/gzb1008/anchor/releases/tag/v0.14.1
- 扩展提交包：`dist\Anchor-Extension-0.14.1.zip`（同时上传到 v0.14.1 Release 供审核员/用户下载）

## 提交步骤

### Microsoft Edge Add-ons（免费）

1. 打开 [Microsoft Edge Add-ons Partner Center](https://partner.microsoft.com/dashboard/microsoftedge/overview)，用你的 Microsoft 账号登录并完成开发者注册。
2. 选择「新建扩展 / Create new extension」，上传 `dist\Anchor-Extension-0.14.1.zip`。
3. 名称、简短说明、详细说明、分类（Productivity）、支持语言（中文简体）等复制 `listing-zh.md`。
4. 隐私政策 URL、主页、支持 URL 填上面的公开链接。
5. 权限用途逐项粘贴 `permissions.md` 的对应段落；数据使用问卷按平台实际措辞如实选择（扩展只在设备本地处理当前标签页主机名/活跃状态，不向开发者或第三方传输）。
6. 上传 `store/screenshots/01-popup.png`、`02-pause-page.png`、`03-local-privacy.png`（1280×800）。
7. 填写审核测试说明（见下），提交审核。审核时长由平台决定，常见为几天；被拒按邮件补材料/重新上传即可。

### Chrome Web Store（一次性 $5 开发者注册费）

1. 打开 [Chrome Web Store Developer Dashboard](https://chrome.google.com/webstore/devconsole)，用 Chrome 账号登录并支付一次性 $5 注册费。
2. 选择「New item」，上传同一个 `dist\Anchor-Extension-0.14.1.zip`。
3. Store listing 文案复制 `listing-zh.md`；隐私政策 URL、主页、支持 URL 同上；分类选 Productivity，语言中文（简体）。
4. Privacy practices 页面按实际问卷如实填写：扩展仅在本地处理当前标签页主机名、窗口/空闲状态、规则缓存、「统计未设限网站用时」开关和配对标识/密钥；受保护请求经 HMAC 签名，只发给本机 127.0.0.1 的锚点桌面程序；不要声称使用了广告/分析/远程代码（实际也没有）。权限理由复制 `permissions.md`。
5. 上传同样的三张 1280×800 截图；提交审核。审核通常几天，可能补说明或重提。

### 给审核员的测试说明（可直接粘贴）

> 此扩展是 Windows 桌面程序「锚点 Anchor」的配套组件，需要同时运行桌面版才能处理心跳和展示完整状态。桌面版下载：https://github.com/gzb1008/anchor/releases/tag/v0.14.1 （安装包与免安装 zip）。
> 1）启动锚点桌面版；2）在桌面版「设置 → 本机接口与浏览器配对」点击「生成配对串」并复制，在扩展弹窗粘贴后点「导入配对串」完成配对（首次认证成功后绑定当前浏览器配置，换浏览器请重新生成）；弹窗应显示「已配对 / 已连接」；3）在桌面版「网站规则」启用任意一个网站规则（如 bilibili.com），把每日限额设低；4）用 Edge/Chrome 打开对应网站并保持窗口活跃，达到限额后页面会跳转到本机 `http://127.0.0.1:18731/unlock` 暂停页。未安装桌面版时，弹窗显示离线，命中已缓存规则的网站会显示离线提示页。扩展不包含账号/登录/付费墙，也不读取页面内容。可选：弹窗里的「统计未设限网站用时」默认关闭；开启后访问一个没有启用规则的网站几秒，桌面版总览的今日使用明细里会出现该网站（标为「网站 · 未设限」）并开始计时；注意默认夜间未设限覆盖开启时，范围内的已知网站夜里可能被夜间规则拦截，可解锁或在夜间范围页关闭该开关。

## 构建提交包

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-extension.ps1
```

脚本会检查 `manifest.json` 位于 ZIP 根目录、不包含 `extension/` 外层目录，输出 `dist\Anchor-Extension-0.14.1.zip` 并把 SHA-256 追加到 `dist\SHA256SUMS.txt`。商店更新时先在 `extension\manifest.json` 提高 `version`，重新运行脚本并上传新 ZIP。

## 需要账号持有人完成的部分（我无法代办）

- 注册/登录 Edge Partner Center（免费）与 Chrome Web Store 开发者账号（$5 一次性）；
- 账号实名/主体信息与同意商店协议；
- 上传 ZIP、粘贴文案后点最终“提交审核”；
- 审核结果邮件中的补材料/重提。

所有可本地准备的文案、隐私政策、权限说明、截图、ZIP 已完成。
