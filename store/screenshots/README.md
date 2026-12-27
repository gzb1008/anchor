# 商店截图

三张 1280×800 PNG，用于 Edge Add-ons / Chrome Web Store 列表：

1. `01-popup.png` — 扩展弹窗状态：连接正常、今日剩余券数、已启用网站规则数、统一夜间禁用时段。
2. `02-pause-page.png` — 额度/禁用时段命中后跳转到本机暂停页的概念展示。
3. `03-local-privacy.png` — 本地优先与隐私：不收集账号、不上传浏览历史、只与本机桌面程序通信。

这些是按真实界面文案与配色制作的**商店展示示意图**，不包含真实用户数据或浏览器个人信息；真实界面以安装后的扩展为准。源模板 `template.html` 可直接修改后用无头 Edge/Chrome 重新生成，或替换为真实浏览器截图。

重新生成（PowerShell，需本机安装 Edge）：

```powershell
# 示例：生成 01 号图；02/03 把 slide 改为 2、3，输出文件名对应修改
& "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" --headless=new --disable-gpu --hide-scrollbars --window-size=1280,800 --user-data-dir="$env:TEMP\anchor-shot-profile" --screenshot="store\screenshots\01-popup.png" "file:///C:/Users/<you>/Documents/.../anchor/store/screenshots/template.html?slide=1"
```

（具体路径以你的仓库位置为准；或直接打开 `template.html?slide=1` 截图。）
