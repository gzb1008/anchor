param(
    [ValidateSet('App', 'Installer', 'All')]
    [string]$Mode = 'All',
    [string]$Thumbprint = '',
    [string]$PfxPath = '',
    [string]$PfxPassword = '',
    [string]$TimestampServer = 'http://timestamp.digicert.com',
    [string]$AppDir = '',
    [string]$InstallerPath = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $AppDir) { $AppDir = Join-Path $root 'dist\Anchor' }
if (-not $InstallerPath) {
    $setupDir = Join-Path $root 'dist'
    $InstallerPath = (Get-ChildItem -LiteralPath $setupDir -Filter 'Anchor-Setup-*.exe' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
}

# Credentials can come from parameters or environment variables. Prefer the current-user certificate store
# for hardware-token / HSM certificates; PFX loading is for software certificates or CI fixtures.
if (-not $Thumbprint) { $Thumbprint = [Environment]::GetEnvironmentVariable('ANCHOR_SIGN_CERT_THUMBPRINT') }
if (-not $PfxPath) { $PfxPath = [Environment]::GetEnvironmentVariable('ANCHOR_SIGN_PFX') }
if (-not $PfxPassword) { $PfxPassword = [Environment]::GetEnvironmentVariable('ANCHOR_SIGN_PFX_PASSWORD') }

$cert = $null
if ($Thumbprint) {
    $wanted = ($Thumbprint -replace '\s', '').ToUpperInvariant()
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.Thumbprint.ToUpperInvariant() -eq $wanted } | Select-Object -First 1
    if (-not $cert) { throw "No code-signing certificate with thumbprint $Thumbprint in Cert:\CurrentUser\My. Import it into the current-user store first." }
} elseif ($PfxPath) {
    if (-not (Test-Path -LiteralPath $PfxPath)) { throw "PFX not found: $PfxPath" }
    if (-not $PfxPassword) {
        $secure = Read-Host "PFX password (or set ANCHOR_SIGN_PFX_PASSWORD)" -AsSecureString
        $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
        try { $PfxPassword = [Runtime.InteropServices.Marshal]::PtrToStringAuto($bstr) }
        finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    }
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(
        $PfxPath, $PfxPassword, [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    if (-not $cert.HasPrivateKey) { throw "PFX has no private key: $PfxPath" }
} else {
    throw 'No signing certificate. Pass -Thumbprint or -PfxPath, or set ANCHOR_SIGN_CERT_THUMBPRINT / ANCHOR_SIGN_PFX (+ ANCHOR_SIGN_PFX_PASSWORD). See docs\SIGNING.md.'
}

$targets = New-Object System.Collections.Generic.List[string]
if ($Mode -eq 'App' -or $Mode -eq 'All') {
    foreach ($name in @('Anchor.exe', 'Anchor.dll', 'Anchor.Core.dll')) {
        $file = Join-Path $AppDir $name
        if (-not (Test-Path -LiteralPath $file)) { throw "Missing app file to sign: $file. Run scripts\publish.ps1 first." }
        $targets.Add($file)
    }
}
if ($Mode -eq 'Installer' -or $Mode -eq 'All') {
    if (-not $InstallerPath -or -not (Test-Path -LiteralPath $InstallerPath)) {
        throw 'Installer not found. Run scripts\build-installer.ps1 first, or pass -InstallerPath.'
    }
    $targets.Add($InstallerPath)
}

Write-Host "Signing certificate: $($cert.Subject)"
Write-Host "SHA1 thumbprint: $($cert.Thumbprint)"
Write-Host "Timestamp server: $TimestampServer"
foreach ($file in $targets) {
    Write-Host "Signing $file"
    $sig = Set-AuthenticodeSignature -FilePath $file -Certificate $cert -TimestampServer $TimestampServer -HashAlgorithm SHA256 -ErrorAction Stop
    $check = Get-AuthenticodeSignature -FilePath $file
    if ($check.Status -ne 'Valid') {
        throw "Signature validation failed for $file`: Status=$($check.Status) $($check.StatusMessage)"
    }
    Write-Host "  Valid: signer=$($check.SignerCertificate.Subject) timestamp=$($check.TimeStamperCertificate.NotBefore)"
}
Write-Host 'All requested files signed and verified.'

# Signing changes the bytes of the signed files. Refresh the hashes of the already-listed release assets so
# SHA256SUMS.txt does not describe the pre-signing binaries. (The zip still contains the pre-signing app
# files unless it is rebuilt from signed inputs; the signed installer is the supported signed delivery.)
$sums = Join-Path $root 'dist\SHA256SUMS.txt'
if (Test-Path -LiteralPath $sums) {
    $dist = Join-Path $root 'dist'
    $updated = foreach ($line in (Get-Content -LiteralPath $sums)) {
        if ($line -match '^([0-9a-fA-F]{64})  (.+)$') {
            $relative = $Matches[2]
            $full = Join-Path $dist $relative
            if (Test-Path -LiteralPath $full) {
                $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $full).Hash.ToLowerInvariant()
                "$hash  $relative"
            } else {
                $line
            }
        } else {
            $line
        }
    }
    Set-Content -LiteralPath $sums -Value $updated -Encoding ASCII
    Write-Host "Updated checksums: $sums"
}
