$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $root '.dotnet-home'
$env:NUGET_PACKAGES = Join-Path $root '.nuget'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

Write-Host '== Core rules, storage, night lock & AI negotiation (36 tests) =='
& dotnet run --project (Join-Path $root 'tests\Anchor.Core.Tests\Anchor.Core.Tests.csproj') -c Release --nologo
if ($LASTEXITCODE -ne 0) { Write-Host 'Core tests FAILED'; exit $LASTEXITCODE }

Write-Host '== Loopback HTTP integration (8 tests) =='
& dotnet run --project (Join-Path $root 'tests\Anchor.IntegrationTests\Anchor.IntegrationTests.csproj') -c Release --nologo
if ($LASTEXITCODE -ne 0) { Write-Host 'Integration tests FAILED'; exit $LASTEXITCODE }

if (Get-Command node -ErrorAction SilentlyContinue) {
    Write-Host '== Browser extension behaviour (5 tests, Node) =='
    & node (Join-Path $root 'tests\extension.test.mjs')
    if ($LASTEXITCODE -ne 0) { Write-Host 'Extension tests FAILED'; exit $LASTEXITCODE }
} else {
    Write-Host 'Node.js not found: skipped tests/extension.test.mjs (install Node 18+ to run it).'
}

Write-Host ''
Write-Host 'All available tests passed.'
