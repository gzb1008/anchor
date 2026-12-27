$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$ext = Join-Path $root 'extension'
$manifestPath = Join-Path $ext 'manifest.json'
if (-not (Test-Path $manifestPath)) { throw "Missing extension manifest: $manifestPath" }
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$version = [string]$manifest.version
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$zip = Join-Path $dist "Anchor-Extension-$version.zip"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }

# Store packages must have manifest.json at the ZIP root (not inside an "extension/" parent folder).
Compress-Archive -Path (Join-Path $ext '*') -DestinationPath $zip -CompressionLevel Optimal -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
try {
    $entries = @($archive.Entries | ForEach-Object { $_.FullName })
    if ($entries -notcontains 'manifest.json') { throw 'manifest.json is not at the ZIP root.' }
    if ($entries -notcontains 'background.js' -or $entries -notcontains 'popup.html') { throw 'Required extension files are missing from the ZIP.' }
    $hasParentFolder = @($entries | Where-Object { $_ -like 'extension/*' }).Count -gt 0
    if ($hasParentFolder) { throw 'The ZIP must not wrap files in an extension/ folder.' }
} finally { $archive.Dispose() }

$hash = (Get-FileHash -Algorithm SHA256 -Path $zip).Hash.ToLower()
$checksumFile = Join-Path $dist 'SHA256SUMS.txt'
$lines = @()
if (Test-Path -LiteralPath $checksumFile) {
    $lines = @(Get-Content -LiteralPath $checksumFile -Encoding ASCII | Where-Object { $_ -notmatch 'Anchor-Extension-' })
}
$lines += "$hash  $(Split-Path -Leaf $zip)"
$lines | Set-Content -LiteralPath $checksumFile -Encoding ASCII

Write-Host "Extension: $zip"
Write-Host "Files in ZIP: $($entries.Count)"
Write-Host "SHA256: $hash"
Write-Host "Checksums: $checksumFile"
