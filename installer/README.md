# Anchor 安装器（Inno Setup）

`Anchor.iss` 把自包含发布目录 `dist\Anchor\` 打成当前用户安装包 `dist\Anchor-Setup-<版本>.exe`：

- 安装到 `%LOCALAPPDATA%\Programs\Anchor`，`PrivilegesRequired=lowest`，不需要管理员权限；
- 创建桌面与开始菜单快捷方式；卸载项写入当前用户 `Uninstall` 注册表；
- 不打包、不覆盖、不在卸载时删除用户的 `data\`（规则、用量、解锁记录）；
- 安装/升级时如果锚点正在运行：交互模式询问后结束它，静默模式直接退出旧进程以替换文件；
- 安装完成可选“启动锚点 Anchor（最小化到托盘）”。

## 生成

先发布自包含程序，再编译安装脚本：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-installer.ps1
```

需要 [Inno Setup 6](https://jrsoftware.org/isinfo.php)（本机在 `%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`，脚本会自动查找；也可 `winget install JRSoftware.InnoSetup --scope user`）。`ChineseSimplified.isl` 来自 Inno Setup 官方仓库 `Files/Languages/ChineseSimplified.isl`，按原项目许可随脚本分发。

## 验证建议

```powershell
# 静默安装到一个隔离目录（不创建图标）
Start-Process dist\Anchor-Setup-0.11.0.exe -Wait -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/DIR=C:\temp\AnchorInstallerTest','/NOICONS','/MERGETASKS=!desktopicon'
# 卸载测试目录
Start-Process C:\temp\AnchorInstallerTest\unins000.exe -Wait -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART'
```

升级测试时确认 `data\config.json` 哈希、用量文件和快捷方式目标保持不变；并测试运行中执行安装器后旧进程被结束，重启后 `/api/health` 正常。
