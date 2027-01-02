# 代码签名（Anchor）

当前发布的 `Anchor-v0.14.0-win-x64.zip` / `Anchor-Setup-0.14.0.exe` **还没有签名**，Windows SmartScreen 会提示“未知发布者”。本机也没有代码签名证书或 Windows SDK `signtool`，所以这一步需要先取得可信证书或接入签名服务，不能只靠改代码完成。

**签名也决定应用内「安装更新」是否可用。** 设置页「版本与更新」下载安装包后会校验 SHA-256，并用 Windows `WinVerifyTrust` 检查嵌入的 Authenticode 签名与信任链：未签名或签名无效时不会出现「安装更新」按钮，只提供「打开安装包所在文件夹」供手动检查后运行；只有安装包带受信任的签名时才会出现一键安装（先备份配置与用量，再静默安装并重启）。因此需要给 `Anchor-Setup-x.y.z.exe` 签名（建议同时签 `Anchor.exe` / `Anchor.dll` / `Anchor.Core.dll`），并按 `sign-release.ps1` 的流程在发布前完成。

## 可选证书/服务

| 路线 | 适合 | 说明 |
|---|---|---|
| **SignPath.io（开源免费计划）** | 开源项目 | 申请开源代码签名，审核通过后在 CI 里签名；需要公开仓库、许可证信息等，审批和排队时间以平台为准 |
| **Certum Open Source Code Signing** | 个人开源项目 | 价格较低，证书通过硬件令牌/云签名交付；需身份验证和证书购买流程 |
| **商业 OV 代码签名证书**（Sectigo/DigiCert/GlobalSign 等） | 通用软件发布 | 约 $200–400/年，私钥必须放硬件令牌或云 HSM；OV 的 SmartScreen 信誉需要累积 |
| **EV 代码签名证书** | 想最快建立 SmartScreen 信任 | 审核更严、价格更高，通常也需要硬件令牌/HSM |
| **Azure Trusted Signing** | 有 Azure 订阅/符合资格的开发者 | 微软托管的云端签名服务，按月计费；账号主体资格需按微软要求确认 |

不要使用自签名证书冒充正式签名：自签名证书只能在你自己信任它的机器上通过验证，别人的电脑仍会显示未知发布者/不受信任。

## 已经准备好的脚本

`scripts\sign-release.ps1` 支持两种凭据来源：

1. **证书存储（推荐给 OV/EV 硬件令牌/HSM）**：把代码签名证书及私钥导入当前用户 `Cert:\CurrentUser\My`，传 `-Thumbprint`，或设置环境变量 `ANCHOR_SIGN_CERT_THUMBPRINT`；
2. **PFX 文件（软件证书/测试）**：传 `-PfxPath`，密码用 `-PfxPassword` 或环境变量 `ANCHOR_SIGN_PFX_PASSWORD`（未提供时交互式安全输入）。

脚本使用 Windows PowerShell 自带 `Set-AuthenticodeSignature`（SHA-256 + 时间戳服务器），所以本机不需要额外安装 Windows SDK；如果以后用 SignPath/Azure Trusted Signing，按服务提供的签名命令替换这一步即可。

### 签名顺序（重要）

安装器会把 `dist\Anchor\` 里的程序文件压缩进去，所以必须**先签应用文件 → 用已签名应用重打 zip 和安装器 → 再签安装器 → 最后重算 SHA256SUMS**。`scripts\sign-release.ps1 -Mode All` 现在会自动按这个顺序完成（`-Mode App` 会签应用并重建 zip；`-Mode Installer` 只签已经构建好的安装器）：

```powershell
# 1. 生成自包含程序
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1

# 2A. 用证书存储里的证书签应用（换成你的 thumbprint）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\sign-release.ps1 -Mode All -Thumbprint "0123456789ABCDEF..."
# 或 2B. PFX（密码通过环境变量传入，避免写进命令历史）
$env:ANCHOR_SIGN_PFX_PASSWORD = 'pfx-password'
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\sign-release.ps1 -Mode All -PfxPath C:\secure\anchor-codesign.pfx

# 脚本会自动：签 Anchor.exe/Anchor.dll/Anchor.Core.dll → 用已签名文件重建 zip →
# 重建安装器（build-installer.ps1）→ 签安装器 → 从最终产物重算 SHA256SUMS.txt。
```

验证：

```powershell
Get-AuthenticodeSignature dist\Anchor\Anchor.exe, dist\Anchor\Anchor.dll, dist\Anchor\Anchor.Core.dll, dist\Anchor-Setup-0.14.0.exe |
  Format-Table Status, SignerCertificate, TimeStamperCertificate -AutoSize
```

全部应为 `Valid`。`signtool verify /pa /v <文件>` 也可用于二次核验（需要安装 Windows SDK）。`sign-release.ps1` 现在会在签完应用后自动重建 zip、签完安装器后按最终产物重算 `SHA256SUMS.txt`，因此 zip 内 `Anchor/Anchor.exe` 与校验值一致。

**自动更新的发布者固定：** `AuthenticodeVerifier.VerifyForUpdate` 在 `PinnedPublisherSha256` 为空时 **fail-closed**，即使安装包有任意受信任证书签名也不会显示一键安装；当前发布包没有签名，本来也不会出现按钮。取得正式证书后，把证书原始 DER 的 SHA-256（可用 `certutil -dump <cer>` 或 PowerShell `[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($cert.RawData))`）填入 `src/Anchor.Core/Updates.cs` 的 `PinnedPublisherSha256`，重新构建并测试。该路径会要求吊销检查（whole chain）并比对签名者证书指纹；旧的 `Verify` 只保留给链/诊断测试。

## 注意事项

- 时间戳不可省：证书到期后，有时间戳的旧版本仍可验证；脚本默认使用 `http://timestamp.digicert.com`，可用 `-TimestampServer` 换成其他 RFC 3161 时间服务器；
- 私钥/密码不要提交到 Git；CI 里放 secrets，硬件令牌不要离开你的机器；
- 签名只能证明“这是谁发布的、文件未被改动”，**不代表 SmartScreen 立刻不警告**：OV 证书需要下载信誉累积，EV 信誉更快；SHA256 校验和不能替代签名；
- 签完 `dist\Anchor\*.exe/*.dll` 后如果又改代码重新 `publish.ps1`，旧签名就失效了，要按上面的顺序重新签名；
- 安装器本体也要签（`Anchor-Setup-*.exe`），否则双击安装包时仍可能被 SmartScreen 提醒。
