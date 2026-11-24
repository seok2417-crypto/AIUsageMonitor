# AIUsageMonitor 빌드·테스트·배포 스크립트
# 사용: powershell -ExecutionPolicy Bypass -File build.ps1 [-SkipTests]
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

# .NET SDK: PATH의 dotnet 우선, 없으면 사용자 폴더 설치본 사용
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) {
    $local = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet-sdk-aum\dotnet.exe'
    if (Test-Path $local) { $dotnet = $local; $env:DOTNET_ROOT = Split-Path $local }
    else { throw '.NET 10 SDK가 필요합니다: https://dotnet.microsoft.com/download' }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

if (-not $SkipTests) {
    & $dotnet test (Join-Path $root 'tests\AIUsageMonitor.Tests') -c Release
    if ($LASTEXITCODE -ne 0) { throw '테스트 실패' }
}

$out = Join-Path $root 'artifacts\publish'
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
& $dotnet publish (Join-Path $root 'src\AIUsageMonitor\AIUsageMonitor.csproj') -c Release -r win-x64 --self-contained true -o $out
if ($LASTEXITCODE -ne 0) { throw '게시 실패' }

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
Copy-Item (Join-Path $out 'AIUsageMonitor.exe') (Join-Path $dist 'AIUsageMonitor.exe') -Force
Copy-Item (Join-Path $root 'THIRD_PARTY_NOTICES.md') $dist -Force -ErrorAction SilentlyContinue
$zip = Join-Path $dist 'AIUsageMonitor-win-x64.zip'
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path (Join-Path $dist 'AIUsageMonitor.exe'), (Join-Path $dist 'THIRD_PARTY_NOTICES.md') -DestinationPath $zip
Get-ChildItem $dist | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
