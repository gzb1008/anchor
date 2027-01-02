$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$appDir = Join-Path $root 'dist\Anchor'
if (-not (Test-Path (Join-Path $appDir 'Anchor.exe'))) {
    throw 'dist\Anchor\Anchor.exe not found. Run scripts\publish.ps1 first.'
}

$isccCandidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
)
$iscc = $isccCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) {
    throw 'Inno Setup 6 (ISCC.exe) not found. Install it first, e.g. winget install JRSoftware.InnoSetup --scope user'
}

$version = '0.14.0'
$proj = Get-Content (Join-Path $root 'src\Anchor\Anchor.csproj') -Raw -Encoding UTF8
$m = [regex]::Match($proj, '<Version>\s*([^<\s]+)\s*</Version>')
if ($m.Success) { $version = $m.Groups[1].Value }

# Never label a stale dist bundle with the new project version. publish.ps1 must be rerun first.
$appFileVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $appDir 'Anchor.exe')).FileVersion
$coreFileVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $appDir 'Anchor.Core.dll')).FileVersion
$manifestPath = Join-Path $appDir 'extension\manifest.json'
if (-not (Test-Path $manifestPath)) { throw 'dist\Anchor\extension\manifest.json missing. Run scripts\publish.ps1 first.' }
$manifestVersion = [string](Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json).version
if ($appFileVersion -notlike "$version.*" -or $coreFileVersion -notlike "$version.*" -or $manifestVersion -ne $version) {
    throw "dist bundle is stale (app=$appFileVersion core=$coreFileVersion manifest=$manifestVersion, expected $version). Run scripts\publish.ps1 first."
}

$isl = Join-Path $root 'installer\ChineseSimplified.isl'
if (-not (Test-Path $isl)) { throw "Missing language file: $isl" }
$iss = Join-Path $root 'installer\Anchor.iss'
& $iscc "/DMyAppVersion=$version" "/DLanguageFile=$isl" $iss
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$setup = Join-Path $root "dist\Anchor-Setup-$version.exe"
if (-not (Test-Path $setup)) { throw "Expected installer not found: $setup" }
$hash = (Get-FileHash -Algorithm SHA256 -Path $setup).Hash.ToLower()

# Append/replace the installer line in the release checksum list (publish.ps1 writes zip + exe lines first).
$checksumFile = Join-Path $root 'dist\SHA256SUMS.txt'
$lines = @()
if (Test-Path $checksumFile) {
    $lines = @(Get-Content -LiteralPath $checksumFile -Encoding ASCII | Where-Object { $_ -notmatch 'Anchor-Setup-' })
}
$lines += "$hash  $(Split-Path -Leaf $setup)"
$lines | Set-Content -LiteralPath $checksumFile -Encoding ASCII

Write-Host ''
Write-Host "Installer: $setup"
Write-Host ("Size: {0:N1} MB" -f ((Get-Item $setup).Length / 1MB))
Write-Host "SHA256: $hash"
Write-Host "Checksums: $checksumFile"
