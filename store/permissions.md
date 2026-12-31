# 权限、单一用途与数据使用说明

## 单一用途（Single purpose）

配合本机运行的锚点 Anchor 桌面程序，统计用户当前活跃的 http(s) 标签页使用时长，并在用户自行设置的每日额度用完或进入禁用时段时，把页面转成本机暂停/解锁页。扩展不提供其他独立功能，不注入广告或修改页面内容。

## 权限逐项理由（审核表单可直接粘贴）

| 权限 | 理由（中文） | English justification |
|---|---|---|
| `tabs` | 读取当前活动标签页的 URL、主机名与标题，用于匹配用户自行设置的网站规则、计时，以及在被拦时跳转到本机暂停页；如果用户在弹窗主动开启「统计未设限网站用时」（默认关闭），也用于对没有启用规则的网站计时；不读取页面正文或表单内容。 | Reads the active tab's URL/hostname/title only to match the user's configured site rules, attribute active time, and redirect to the local pause page. If the user explicitly enables the off-by-default "track unmanaged sites" switch, it is also used to attribute time for sites without an enabled rule. Page content is never read. |
| `windows` | 判断当前浏览器窗口是否为普通窗口、是否获得焦点，只在浏览器窗口活跃且聚焦时计秒。 | Checks whether the browser window is a normal, focused window so only active browsing is counted. |
| `idle` | 使用 `chrome.idle.queryState(60)` 判断键鼠空闲是否超过 60 秒；空闲时不向本机发送计时心跳。 | Reads the idle state (60 s threshold) to stop counting when the user is away. |
| `storage` | 在浏览器本地 `chrome.storage.local` 缓存最近一次从本机获取的已启用网站规则，用于离线和弹窗状态显示；并保存弹窗里的「统计未设限网站用时」开关状态（`anchorTrackUntracked`，默认关闭）；不用于广告、分析或同步。 | Caches the latest site rules locally in `chrome.storage.local` for offline reminders and popup status, and stores the popup's off-by-default "track unmanaged sites" switch (`anchorTrackUntracked`); no analytics or sync. |
| `alarms` | 通过每 30 秒的 Manifest V3 alarm 唤醒后台 service worker 执行当前标签页检查/心跳。 | Wakes the MV3 service worker every 30 s to check the active tab and send its heartbeat. |
| 主机权限 `http://127.0.0.1:18731/*` | 只访问本机回环地址上的锚点桌面程序 API（`/api/health`、`/api/rules`、`/api/site/heartbeat`）；不申请任何外部网站主机权限。 | Loopback-only access to the local Anchor desktop API at `http://127.0.0.1:18731/*`; no external host permissions are requested. |

## 远程代码（Remote code）

**No.** 所有 JavaScript/CSS/图标/页面均打包在扩展 ZIP 内；不从远程加载脚本、不执行 `eval`、不使用远程配置或 WebAssembly 下载。网络请求只有发往用户本机 `127.0.0.1:18731` 的 API。背景程序 `extension/background.js` 入口与 `manifest.json` 的 `background.service_worker` 完全对应。

## 用户数据（Chrome Privacy practices / Edge 数据使用问卷）

按平台问卷实际措辞如实选择，核心事实：

- 扩展读取：当前活动标签页 URL/主机名与标题、窗口是否聚焦、键鼠空闲状态；这些只在本机处理。
- 传给开发者/第三方：**没有**。只把主机名与固定心跳秒数发送到本机 `http://127.0.0.1:18731` 的桌面程序（该桌面程序由用户自行安装并运行）：默认仅限命中已启用网站规则的网站；如果用户在弹窗主动开启「统计未设限网站用时」（默认关闭），其他没有启用规则的网站也会发送同样的主机名与 5 秒心跳，仅用于本机用量统计。
- 扩展不包含：分析 SDK、广告 SDK、追踪像素、崩溃上报、远程代码、账号/登录、支付。
- 不将任何数据用于广告、信用/放贷评估或出售；不供人工查看；不与第三方共享，除了与用户本机的桌面程序通信。
- 数据删除：在浏览器扩展管理页移除扩展即可删除其本地缓存（`chrome.storage.local` 中的 `anchorRules` 与 `anchorTrackUntracked`）。
- 扩展不处理可识别个人身份的信息、健康信息、财务信息、认证凭据、个人通信或位置信息。

## 隐私政策 URL

https://gzb1008.github.io/anchor/privacy.html

## 审核测试备注

见 `store/README.md` 的「给审核员的测试说明」。
