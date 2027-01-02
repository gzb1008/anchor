param(
    [string]$Exe = "",
    [switch]$Keep
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Exe) {
    $Exe = Join-Path $root 'src\Anchor\bin\Release\net10.0-windows\Anchor.exe'
}
if (-not (Test-Path $Exe)) {
    Write-Host "Anchor.exe not found at $Exe. Run scripts/build.ps1 first."
    exit 1
}
$mockScript = Join-Path $PSScriptRoot 'mock-openai.mjs'
if (-not (Get-Command node -ErrorAction SilentlyContinue)) {
    Write-Host 'Node.js is required for the local mock OpenAI endpoint.'
    exit 1
}

Add-Type -AssemblyName System.Security
$utf8 = New-Object System.Text.UTF8Encoding($false)
$localDotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet10'
if (Test-Path (Join-Path $localDotnet 'dotnet.exe')) {
    $env:DOTNET_ROOT = $localDotnet
    $env:PATH = "$localDotnet;$env:PATH"
}
function Write-Utf8NoBom([string]$Path, [string]$Text) {
    [System.IO.File]::WriteAllText($Path, $Text, $utf8)
}
function Base64Url([byte[]]$Bytes) {
    return [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}
function Sha256B64Url([byte[]]$Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return Base64Url ($sha.ComputeHash($Bytes)) } finally { $sha.Dispose() }
}
function HmacB64Url([string]$Secret, [string]$Text) {
    $mac = New-Object System.Security.Cryptography.HMACSHA256
    try {
        $mac.Key = [System.Text.Encoding]::UTF8.GetBytes($Secret)
        return Base64Url ($mac.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($Text)))
    } finally { $mac.Dispose() }
}
function DpapiProtect([string]$Plain) {
    $entropy = [System.Text.Encoding]::UTF8.GetBytes('Anchor.ApiKey.v1')
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($Plain)
    $protected = [System.Security.Cryptography.ProtectedData]::Protect(
        $bytes, $entropy, [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
    return 'dpapi:v1:' + [Convert]::ToBase64String($protected)
}
function Get-FreeTcpPort {
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try { return $listener.LocalEndpoint.Port } finally { $listener.Stop() }
}
function Wait-Http([string]$Url, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $response = Invoke-WebRequest -UseBasicParsing -Uri $Url -TimeoutSec 2
            if ($response.StatusCode -eq 200) { return $response }
        } catch { }
        Start-Sleep -Milliseconds 300
    }
    return $null
}
function Wait-Tcp([string]$HostName, [int]$Port, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        $client = New-Object System.Net.Sockets.TcpClient
        try {
            $task = $client.ConnectAsync($HostName, $Port)
            if ($task.Wait(300) -and $client.Connected) { return $true }
        } catch { } finally { $client.Close() }
        Start-Sleep -Milliseconds 200
    }
    return $false
}
function RandomBytes([int]$Count) {
    $bytes = New-Object byte[] $Count
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    return ,$bytes
}

$token = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$tempRoot = Join-Path $root ("tmp-e2e-" + $token)
$dataDir = Join-Path $tempRoot 'data'
New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
$apiPort = Get-FreeTcpPort
$mockPort = Get-FreeTcpPort
Write-Host "e2e: data=$dataDir apiPort=$apiPort mockPort=$mockPort"
$clientId = 'e2e-client-0001'
$clientSecret = 'Z' * 43
$legacyKey = 'sk-e2e-legacy-secret-123'
$mock = $null
$app = $null
$passed = $false
$oldSuffix = $env:ANCHOR_INSTANCE_SUFFIX
$oldPort = $env:ANCHOR_API_PORT

try {
    $now = Get-Date
    $nightStart = $now.AddHours(-1).ToString('HH:mm')
    $nightEnd = $now.AddHours(1).ToString('HH:mm')
    if ($nightStart -eq $nightEnd) { $nightStart = '00:00'; $nightEnd = '23:59' }

    # Legacy plaintext key + pairing file prepared before launch. The app must migrate the key to
    # DPAPI on first load; the pre-paired client tests the real HMAC path without needing a UI click.
    $config = [ordered]@{
        Version = 1
        AppRules = @()
        SiteRules = @()
        UnlockTicketsPerDay = 2
        UnlockWaitSeconds = 0
        UnlockDurationMinutes = 2
        UsageCategories = @('Other')
        ServiceCategories = [ordered]@{ 'site:night.example' = 'Other' }
        Ai = [ordered]@{
            Enabled = $true
            ReviewEnabled = $false
            Endpoint = "http://127.0.0.1:$mockPort/v1/chat/completions"
            Model = 'mock-model'
            ApiKey = $legacyKey
            TimeoutSeconds = 10
            AllowWhenUnavailable = $false
            MaxRounds = 3
        }
        NightLock = [ordered]@{
            Enabled = $true
            Start = $nightStart
            End = $nightEnd
            ScopeAll = $true
            IncludeRuleless = $true
            ScopeTargets = @()
            ScopeCategories = @()
        }
    } | ConvertTo-Json -Depth 8
    Write-Utf8NoBom (Join-Path $dataDir 'config.json') $config
    $created = (Get-Date).ToUniversalTime().ToString('o')
    $pairing = [ordered]@{
        Clients = @(
            [ordered]@{
                Id = $clientId
                Name = 'E2E browser'
                SecretProtected = (DpapiProtect $clientSecret)
                CreatedUtc = $created
                LastSeenUtc = $created
            }
        )
    } | ConvertTo-Json -Depth 6
    Write-Utf8NoBom (Join-Path $dataDir 'pairing.json') $pairing

    $mock = Start-Process -FilePath (Get-Command node).Source -ArgumentList @($mockScript, "$mockPort") -WorkingDirectory $root -WindowStyle Hidden -PassThru
    if (-not (Wait-Tcp 127.0.0.1 $mockPort 10)) { throw 'mock OpenAI endpoint did not start' }
    Write-Host 'e2e: mock OpenAI endpoint is listening'

    $env:ANCHOR_INSTANCE_SUFFIX = 'e2e-' + $token
    $env:ANCHOR_API_PORT = "$apiPort"
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $Exe
    $psi.Arguments = '--data-dir "' + $dataDir + '" --minimized'
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = $root
    $app = [System.Diagnostics.Process]::Start($psi)
    Write-Host "e2e: Anchor started pid=$($app.Id)"
    $base = "http://127.0.0.1:$apiPort"
    $healthResponse = Wait-Http ($base + '/api/health') 30
    if (-not $healthResponse) { throw 'Anchor did not answer /api/health' }
    $health = $healthResponse.Content | ConvertFrom-Json
    if (-not $health.ok) { throw 'health.ok was not true' }
    Write-Host ("health: version={0} tickets={1}" -f $health.version, $health.ticketsRemaining)

    # Real startup migration: no plaintext key left in config.json or config.last-good.json.
    $saved = Get-Content -Raw (Join-Path $dataDir 'config.json')
    if ($saved.Contains($legacyKey)) { throw 'legacy API key is still plaintext in config.json' }
    if (-not $saved.Contains('dpapi:v1:')) { throw 'config.json does not contain a DPAPI ciphertext' }
    $lastGood = Get-Content -Raw (Join-Path $dataDir 'config.last-good.json')
    if ($lastGood.Contains($legacyKey)) { throw 'legacy API key is still plaintext in config.last-good.json' }
    Write-Host 'DPAPI migration: plaintext key absent from config.json and config.last-good.json'

    function Invoke-Signed([string]$Method, [string]$Path, [string]$Body = '') {
        $timestamp = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds().ToString()
        $nonce = Base64Url (RandomBytes 16)
        $bodyBytes = [System.Text.Encoding]::UTF8.GetBytes($Body)
        $canonical = @($Method.ToUpperInvariant(), $Path, $timestamp, $nonce, (Sha256B64Url $bodyBytes)) -join "`n"
        $headers = @{
            'X-Anchor-Client-Id' = $clientId
            'X-Anchor-Timestamp' = $timestamp
            'X-Anchor-Nonce' = $nonce
            'X-Anchor-Signature' = (HmacB64Url $clientSecret $canonical)
        }
        if ($Body) {
            $response = Invoke-WebRequest -UseBasicParsing -Method $Method -Uri ($base + $Path) -Headers $headers -ContentType 'application/json' -Body $Body
        } else {
            $response = Invoke-WebRequest -UseBasicParsing -Method $Method -Uri ($base + $Path) -Headers $headers
        }
        return $response.Content | ConvertFrom-Json
    }

    $unsignedRejected = $false
    try {
        $null = Invoke-WebRequest -UseBasicParsing -Uri ($base + '/api/rules') -TimeoutSec 5
    } catch {
        if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 401) { $unsignedRejected = $true }
    }
    if (-not $unsignedRejected) { throw 'unsigned /api/rules was not rejected with 401' }
    Write-Host 'Pairing: unsigned /api/rules rejected with 401'

    $rules = Invoke-Signed 'GET' '/api/rules'
    if ($rules.name -ne 'anchor') { throw 'signed /api/rules did not return Anchor rules' }
    Write-Host 'Pairing: signed /api/rules accepted'

    $pageInfo = Invoke-Signed 'POST' '/api/unlock/page' '{"target":"site:night.example"}'
    if (-not $pageInfo.success -or -not $pageInfo.token) { throw 'signed /api/unlock/page did not return a page token' }
    $anonymousUnlockRejected = $false
    try {
        $null = Invoke-WebRequest -UseBasicParsing -Uri ($base + '/unlock?target=site%3Anight.example') -TimeoutSec 5
    } catch {
        if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 403) { $anonymousUnlockRejected = $true }
    }
    if (-not $anonymousUnlockRejected) { throw 'anonymous /unlock did not return 403' }
    $unlockPage = Invoke-WebRequest -UseBasicParsing -Uri ($base + '/unlock?target=site%3Anight.example&pt=' + $pageInfo.token) -TimeoutSec 5
    if ($unlockPage.StatusCode -ne 200 -or -not $unlockPage.Content.Contains('var PAGE_TOKEN =')) { throw 'signed page token did not open the unlock page' }
    Write-Host 'Unlock page: anonymous /unlock rejected; signed page token opens the page'

    $heartbeatA = Invoke-Signed 'POST' '/api/site/heartbeat' '{"domain":"night.example","seconds":0}'
    if ($heartbeatA.allowed -or $heartbeatA.code -ne 'night') { throw 'night ruleless site was not blocked' }
    Write-Host 'Night lock: ruleless site blocked with code=night'

    $start = Invoke-Signed 'POST' '/api/unlock/start' '{"target":"site:night.example"}'
    if (-not $start.success) { throw 'unlock/start failed for night ruleless target' }
    $offer = Invoke-Signed 'POST' '/api/unlock/negotiate' '{"target":"site:night.example","message":"Need one urgent reference lookup, one minute is enough."}'
    if (-not $offer.success -or -not $offer.hasOffer -or $offer.offeredMinutes -ne 1 -or -not $offer.aiChecked) { throw 'mock AI negotiation did not return a valid 1 minute offer' }
    if ($offer.ticketsRemaining -ne 2) { throw 'a negotiation offer consumed a ticket before acceptance' }
    $accepted = Invoke-Signed 'POST' '/api/unlock/accept' '{"target":"site:night.example"}'
    if (-not $accepted.success -or $accepted.ticketsRemaining -ne 1) { throw 'accepting the offer did not consume exactly one ticket' }
    $heartbeatB = Invoke-Signed 'POST' '/api/site/heartbeat' '{"domain":"night.example","seconds":0}'
    if (-not $heartbeatB.allowed) { throw 'heartbeat stayed blocked after accepting the offer' }
    Write-Host 'AI negotiation: mock offer -> accept -> ticket consumed -> night target allowed'
    $passed = $true
    Write-Host 'LOCAL E2E PASSED'
} catch {
    Write-Host ('LOCAL E2E FAILED: ' + $_.Exception.Message)
    if ($tempRoot -and (Test-Path $tempRoot)) { Write-Host ("data kept for inspection: " + $tempRoot) }
    exit 1
} finally {
    if ($app -and -not $app.HasExited) { try { $app.Kill() } catch { } }
    if ($mock -and -not $mock.HasExited) { try { $mock.Kill() } catch { } }
    $env:ANCHOR_INSTANCE_SUFFIX = $oldSuffix
    $env:ANCHOR_API_PORT = $oldPort
    if ($passed -and -not $Keep -and (Test-Path $tempRoot)) {
        try { Remove-Item -Recurse -Force $tempRoot } catch { }
    }
}
