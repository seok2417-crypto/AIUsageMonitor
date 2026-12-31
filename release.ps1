# AIUsageMonitor 릴리스 패키징 및 GitHub Release 업로드 스크립트
# 사용 예:
#   powershell -ExecutionPolicy Bypass -File release.ps1          # ZIP + SHA256SUMS.txt 생성만
#   powershell -ExecutionPolicy Bypass -File release.ps1 -Upload  # 생성 후 gh release create로 업로드
param(
    [switch]$SkipTests,
    [switch]$Upload,
    [string]$Notes = ''
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = $PSScriptRoot

function Invoke-Git {
    $out = & git -C $root @args
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') 실패 ($LASTEXITCODE)" }
    return $out
}

# 업로드하는 바이너리가 원격에 있는 커밋과 정확히 일치하는지 확인하고 HEAD SHA를 돌려준다.
function Assert-CleanPushedHead {
    if (Invoke-Git status --porcelain) { throw '커밋하지 않은 변경이 있어 업로드할 수 없습니다.' }
    $ahead = Invoke-Git rev-list --count '@{u}..HEAD'
    if ([int]$ahead -ne 0) { throw "원격에 푸시하지 않은 커밋이 $ahead 개 있습니다." }
    return (Invoke-Git rev-parse HEAD).Trim()
}

[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = $props.Project.PropertyGroup.Version.Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "유효하지 않은 버전: $version" }

$repo = 'seok2417-crypto/AIUsageMonitor'
$tag = "v$version"
if ($Upload) {
    if ($SkipTests) { throw '-Upload에는 -SkipTests를 함께 쓸 수 없습니다.' }
    $gh = Get-Command gh -ErrorAction SilentlyContinue
    if (-not $gh) { throw 'GitHub CLI(gh)가 필요합니다: https://cli.github.com/' }
    $headSha = Assert-CleanPushedHead
    # 태그가 이미 있으면 gh가 --target을 무시하므로 HEAD를 가리키는지 확인한다.
    $remoteTag = @(Invoke-Git ls-remote origin "refs/tags/$tag" "refs/tags/$tag^{}")
    if ($remoteTag.Count -gt 0 -and -not ($remoteTag -match "^$headSha\s")) {
        throw "원격 태그 $tag 가 현재 HEAD가 아닌 커밋을 가리킵니다."
    }
}

& (Join-Path $root 'build.ps1') -SkipTests:$SkipTests

$verDir = Join-Path $root "dist\$version"
New-Item -ItemType Directory -Force $verDir | Out-Null
$zipSrc = Join-Path $root 'dist\AIUsageMonitor-win-x64.zip'
$exeSrc = Join-Path $root 'dist\AIUsageMonitor.exe'
$noticesSrc = Join-Path $root 'THIRD_PARTY_NOTICES.md'

$zipDst = Join-Path $verDir 'AIUsageMonitor-win-x64.zip'
Copy-Item $zipSrc $zipDst -Force
Copy-Item $exeSrc (Join-Path $verDir 'AIUsageMonitor.exe') -Force
if (Test-Path $noticesSrc) { Copy-Item $noticesSrc (Join-Path $verDir 'THIRD_PARTY_NOTICES.md') -Force }

$hash = (Get-FileHash $zipDst -Algorithm SHA256).Hash.ToLowerInvariant()
$sumsPath = Join-Path $verDir 'SHA256SUMS.txt'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[IO.File]::WriteAllText($sumsPath, "$hash  AIUsageMonitor-win-x64.zip`n", $utf8NoBom)
Copy-Item $sumsPath (Join-Path $root 'dist\SHA256SUMS.txt') -Force

Write-Host "릴리스 준비 완료: v$version"
Write-Host "  ZIP   : $zipDst"
Write-Host "  SHA256: $hash"

if ($Upload) {
    if ((Assert-CleanPushedHead) -ne $headSha) { throw '빌드하는 동안 HEAD가 바뀌었습니다. 다시 실행해 주세요.' }
    $argsList = @('release', 'create', $tag, $zipDst, $sumsPath, '--repo', $repo, '--target', $headSha, '--title', "AIUsageMonitor $version")
    # PowerShell 5.1은 따옴표가 든 인수를 망가뜨리므로 릴리스 노트는 파일로 넘긴다.
    $notesFile = $null
    try {
        if ($Notes) {
            $notesFile = [IO.Path]::GetTempFileName()
            [IO.File]::WriteAllText($notesFile, $Notes, $utf8NoBom)
            $argsList += @('--notes-file', $notesFile)
        } else { $argsList += '--generate-notes' }
        & $gh.Source @argsList
        if ($LASTEXITCODE -ne 0) { throw "gh release create 실패 ($LASTEXITCODE)" }
        # GitHub Release 업로드 완료 후 로컬에 쌓이는 대용량 빌드 산출물 자동 정리
        Remove-Item (Join-Path $root 'dist') -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item (Join-Path $root 'artifacts\publish') -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host '업로드 완료: 로컬 dist 및 artifacts\publish 정리 완료'
    } finally {
        if ($notesFile) { Remove-Item $notesFile -Force -ErrorAction SilentlyContinue }
    }
}
