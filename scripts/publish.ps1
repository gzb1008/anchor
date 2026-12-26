$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $root '.dotnet-home'
$env:NUGET_PACKAGES = Join-Path $root '.nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$dist = Join-Path $root 'dist'
$appDir = Join-Path $dist 'Anchor'
if (Test-Path $appDir) {
    $resolved = (Resolve-Path $appDir).Path
    if ($resolved -ne $appDir) { throw "Unexpected resolved path: $resolved" }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $dist | Out-Null

& dotnet publish (Join-Path $root 'src\Anchor\Anchor.csproj') -c Release -o $appDir --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Copy-Item (Join-Path $root 'extension') (Join-Path $appDir 'extension') -Recurse -Force
Copy-Item (Join-Path $root 'README.md') $appDir -Force
Copy-Item (Join-Path $root 'LICENSE') $appDir -Force
New-Item -ItemType Directory -Force -Path (Join-Path $appDir 'screenshots') | Out-Null
Copy-Item (Join-Path $root 'docs\screenshots\*.png') (Join-Path $appDir 'screenshots') -Force

$zip = Join-Path $dist 'Anchor-v0.1.0-win-x64.zip'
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
    "$zipHash  Anchor-v0.1.0-win-x64.zip",
    "$exeHash  Anchor/Anchor.exe"
) | Set-Content -Encoding ASCII -LiteralPath $checksumFile
Write-Host "Checksums:      $checksumFile"
Get-Content $checksumFile
