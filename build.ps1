param(
    [switch]$NoInstall,
    [switch]$KillGame,
    [string]$GameDir = ''
)

# VoiceCore 编译 + 装进游戏 mods 目录。
# 用法：
#   .\build.ps1                 编译并把整目录同步到 <游戏>\mods\VoiceCore\
#   .\build.ps1 -NoInstall      只编译 + 暂存到 mods_staged\VoiceCore
#   .\build.ps1 -KillGame       游戏在跑时强制关掉再装（默认只跳过安装）

$ErrorActionPreference = 'Stop'

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Id = 'VoiceCore'
$Src = Join-Path $Root 'src'
$Stage = Join-Path $Root "mods_staged\$Id"

if ([string]::IsNullOrWhiteSpace($GameDir)) {
    if ($env:STS2_GAME_DIR) { $GameDir = $env:STS2_GAME_DIR }
    else { $GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2' }
}

Write-Host "== 编译 $Id ==" -ForegroundColor Cyan
& dotnet build (Join-Path $Src "$Id.csproj") -c Release -v m
if ($LASTEXITCODE -ne 0) { throw "编译失败（exit $LASTEXITCODE）" }

Write-Host "== 暂存到 $Stage ==" -ForegroundColor Cyan
if (Test-Path $Stage) { Remove-Item $Stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Stage | Out-Null

Copy-Item (Join-Path $Src "bin\Release\$Id.dll") $Stage -Force
Copy-Item (Join-Path $Src 'Manifest.json') (Join-Path $Stage "$Id.json") -Force
Copy-Item (Join-Path $Root 'assets\pinyin.tsv') $Stage -Force
Copy-Item (Join-Path $Root 'third_party\vosk\*.dll') $Stage -Force
if (Test-Path (Join-Path $Root 'docs\README-接口.md')) {
    Copy-Item (Join-Path $Root 'docs\README-接口.md') $Stage -Force
}

$ModelStage = Join-Path $Stage 'models'
New-Item -ItemType Directory -Force -Path $ModelStage | Out-Null
Copy-Item (Join-Path $Root 'third_party\vosk\models\*') $ModelStage -Recurse -Force

$bytes = (Get-ChildItem $Stage -Recurse -File | Measure-Object -Sum Length).Sum
Write-Host ("   暂存完成：{0:N0} 个文件，{1:N1} MB" -f (Get-ChildItem $Stage -Recurse -File).Count, ($bytes / 1MB))

if ($NoInstall) { Write-Host '== -NoInstall：不安装 ==' -ForegroundColor Yellow; return }

$running = @(Get-Process SlayTheSpire2 -ErrorAction SilentlyContinue)
if ($running.Count -gt 0 -and -not $KillGame) {
    Write-Host '游戏正在运行，跳过安装（关掉游戏后再跑一次，或加 -KillGame）。' -ForegroundColor Yellow
    return
}
if ($running.Count -gt 0) {
    $running | ForEach-Object { $_.CloseMainWindow() | Out-Null }
    Start-Sleep -Seconds 3
    Get-Process SlayTheSpire2 -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 1
}

$Target = Join-Path $GameDir "mods\$Id"
Write-Host "== 安装到 $Target ==" -ForegroundColor Cyan
if (Test-Path $Target) { Remove-Item $Target -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Target | Out-Null
Copy-Item (Join-Path $Stage '*') $Target -Recurse -Force

$dll = Join-Path $Target "$Id.dll"
Write-Host ("   已安装：{0}（{1} 字节，SHA256 {2}）" -f $dll, (Get-Item $dll).Length, (Get-FileHash $dll -Algorithm SHA256).Hash.Substring(0, 16))
Write-Host '   重启游戏后生效。' -ForegroundColor Green
