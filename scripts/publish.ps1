$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $root '.dotnet-home'
$env:NUGET_PACKAGES = Join-Path $root '.nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
# Optional per-user SDK installed by dotnet-install.ps1 (no admin required).
$localDotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet10'
if (Test-Path (Join-Path $localDotnet 'dotnet.exe')) {
    $env:DOTNET_ROOT = $localDotnet
    $env:PATH = "$localDotnet;$env:PATH"
}

$dist = Join-Path $root 'dist'
$appDir = Join-Path $dist 'Anchor'
if (Test-Path $appDir) {
    $resolved = (Resolve-Path $appDir).Path
    if ($resolved -ne $appDir) { throw "Unexpected resolved path: $resolved" }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $dist | Out-Null

# Self-contained release needs the .NET runtime packs from NuGet even though the app itself has
# zero third-party dependencies. The repo's NuGet.Config is intentionally offline/empty, so restore
# just for publish from the official feed (now cached in .nuget for subsequent offline builds).
& dotnet restore (Join-Path $root 'src\Anchor\Anchor.csproj') -r win-x64 -p:SelfContained=true --source https://api.nuget.org/v3/index.json --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& dotnet publish (Join-Path $root 'src\Anchor\Anchor.csproj') -c Release -r win-x64 --self-contained true -o $appDir --no-restore --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Copy-Item (Join-Path $root 'extension') (Join-Path $appDir 'extension') -Recurse -Force
Copy-Item (Join-Path $root 'README.md') $appDir -Force
Copy-Item (Join-Path $root 'LICENSE') $appDir -Force
New-Item -ItemType Directory -Force -Path (Join-Path $appDir 'screenshots') | Out-Null
Copy-Item (Join-Path $root 'docs\screenshots\*.png') (Join-Path $appDir 'screenshots') -Force

$zip = Join-Path $dist 'Anchor-v0.13.1-win-x64.zip'
if (Test-Path $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path $appDir -DestinationPath $zip -CompressionLevel Optimal -Force

Write-Host ''
Write-Host "Publish folder: $appDir"
Write-Host "Release zip:    $zip"
Get-ChildItem $appDir | Select-Object Name, Length | Format-Table -AutoSize
$zipItem = Get-Item $zip
Write-Host ("Zip size: {0:N1} MB" -f ($zipItem.Length / 1MB))

# Checksums so users can verify what they downloaded and confirm SmartScreen warnings are for the expected file.
$zipHash = (Get-FileHash -Algorithm SHA256 -Path $zip).Hash.ToLower()
$exeHash = (Get-FileHash -Algorithm SHA256 -Path (Join-Path $appDir 'Anchor.exe')).Hash.ToLower()
$checksumFile = Join-Path $dist 'SHA256SUMS.txt'
@(
    "$zipHash  Anchor-v0.13.1-win-x64.zip",
    "$exeHash  Anchor/Anchor.exe"
) | Set-Content -Encoding ASCII -LiteralPath $checksumFile
Write-Host "Checksums:      $checksumFile"
Get-Content $checksumFile
