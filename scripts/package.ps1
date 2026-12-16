<#
.SYNOPSIS
    一键打包脚本：只打包新工具、Mod DLL、Unity Doorstop + Harmony 依赖、脚本、默认配置和说明文档。
    严格排除游戏本体、Unity 资源、任何原始或沙盒存档、本地日志。
#>
param(
    [string]$OutputDir = "D:\NomadDrive_CoopDist"
)

$ErrorActionPreference = "Stop"

$ToolDir     = Split-Path -Parent $PSScriptRoot
$DistDll     = Join-Path $ToolDir "dist\NomadCoopTool.dll"
$DoorstopDir = Join-Path $ToolDir "deps\doorstop"

if (-not (Test-Path -LiteralPath $DistDll)) {
    throw "未找到 $DistDll，请先运行 scripts\install.ps1。"
}
if (-not (Test-Path -LiteralPath (Join-Path $DoorstopDir "winhttp.dll"))) {
    throw "未找到 Doorstop 依赖 $DoorstopDir，请先运行 scripts\install.ps1。"
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$timestamp = Get-Date -Format "yyyyMMdd_HHmmss"
$stageRoot = Join-Path $OutputDir "stage_$timestamp"
$pkgRoot   = Join-Path $stageRoot "NomadCoopTool"
$zipPath   = Join-Path $OutputDir "NomadCoopTool_V1_$timestamp.zip"

New-Item -ItemType Directory -Path $pkgRoot -Force | Out-Null

# 仅白名单复制新工具与依赖
Copy-Item -LiteralPath (Join-Path $ToolDir "启动网页联机工具.bat") -Destination $pkgRoot -Force
Copy-Item -LiteralPath (Join-Path $ToolDir "NomadCoopWeb.ps1") -Destination $pkgRoot -Force
Copy-Item -LiteralPath (Join-Path $ToolDir "web") -Destination $pkgRoot -Recurse -Force
if (Test-Path -LiteralPath (Join-Path $ToolDir "NomadCoop.exe")) {
    Copy-Item -LiteralPath (Join-Path $ToolDir "NomadCoop.exe") -Destination $pkgRoot -Force
    foreach ($dep in @("NomadCoop.dll", "NomadCoop.runtimeconfig.json")) {
        $dp = Join-Path $ToolDir $dep
        if (Test-Path -LiteralPath $dp) { Copy-Item -LiteralPath $dp -Destination $pkgRoot -Force }
    }
}
Copy-Item -LiteralPath (Join-Path $ToolDir "NomadCoopLauncher.ps1") -Destination $pkgRoot -Force
Copy-Item -LiteralPath (Join-Path $ToolDir "NomadCoopLauncher.bat") -Destination $pkgRoot -Force
Copy-Item -LiteralPath (Join-Path $ToolDir "README.md") -Destination $pkgRoot -Force

# 写入干净的默认配置
$cleanCfg = [PSCustomObject]@{
    mode                  = "manual"
    transport             = "KCP"
    hostBindPort          = 7777
    joinAddress           = "127.0.0.1"
    joinPort              = 7777
    maxPlayers            = 2
    tickRate              = 30
    kcpIntervalMs         = 10
    kcpTimeoutMs          = 15000
    worldName             = "Nomad Coop V1"
    worldSeed             = 0
    continueSlotId        = ""
    roomPassword          = ""
    enablePreflightProbe  = $true
    autoReconnect         = $true
    reconnectMaxAttempts  = 5
    reconnectBaseDelaySec = 3.0
    useSaveSandbox        = $true
    sandboxSaveDir        = "D:\NomadDrive_CoopBackups\sandbox_saves\EvilSave"
    overlayToggleKey      = "F8"
    showOverlayOnStart    = $false
}
$cleanCfg | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $pkgRoot "config.json") -Encoding UTF8

# dist/
New-Item -ItemType Directory -Path (Join-Path $pkgRoot "dist") -Force | Out-Null
Copy-Item -LiteralPath $DistDll -Destination (Join-Path $pkgRoot "dist\NomadCoopTool.dll") -Force

# scripts/
Copy-Item -LiteralPath (Join-Path $ToolDir "scripts") -Destination $pkgRoot -Recurse -Force

# deps/doorstop (仅 Unity Doorstop winhttp.dll, 27KB)
New-Item -ItemType Directory -Path (Join-Path $pkgRoot "deps") -Force | Out-Null
Copy-Item -LiteralPath $DoorstopDir -Destination (Join-Path $pkgRoot "deps") -Recurse -Force

# src/ (仅 .cs 与 .csproj，排除 bin/ 与 obj/)
$srcDest = Join-Path $pkgRoot "src\NomadCoopTool"
New-Item -ItemType Directory -Path $srcDest -Force | Out-Null
Get-ChildItem -LiteralPath (Join-Path $ToolDir "src\NomadCoopTool") -File |
    Where-Object { $_.Extension -in @(".cs", ".csproj") } |
    ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $srcDest -Force }

# 安全审计：确认不包含任何游戏本体文件或存档文件
$forbiddenPatterns = @("Nomad Drive.exe", "UnityPlayer.dll", "Assembly-CSharp.dll", "EvilCore.", "save.dat", "meta.json", "slot_", ".assets", ".resS", ".resource", "coop.log")
$stagedFiles = Get-ChildItem -LiteralPath $pkgRoot -File -Recurse
foreach ($sf in $stagedFiles) {
    foreach ($pat in $forbiddenPatterns) {
        if ($sf.Name -like "*$pat*" -or $sf.FullName -like "*$pat*") {
            Remove-Item -LiteralPath $stageRoot -Recurse -Force
            throw "安全审计拦截：打包目录包含禁止分发的文件: $($sf.FullName) (匹配 $pat)"
        }
    }
}

if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
Compress-Archive -Path $pkgRoot -DestinationPath $zipPath -CompressionLevel Optimal
Remove-Item -LiteralPath $stageRoot -Recurse -Force

$zipInfo = Get-Item -LiteralPath $zipPath
$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()

Write-Host "[OK] 打包完成且通过安全审计（0 游戏本体文件 / 0 存档文件）" -ForegroundColor Green
Write-Host "     文件数: $($stagedFiles.Count)" -ForegroundColor Green
Write-Host "     压缩包: $zipPath ($([Math]::Round($zipInfo.Length / 1KB, 1)) KB)" -ForegroundColor Green
Write-Host "     SHA256: $zipHash" -ForegroundColor Green
