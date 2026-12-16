<#
.SYNOPSIS
    安装 NomadCoopTool (基于标准 Unity Doorstop + HarmonyX，零修改游戏原始文件)
#>
param(
    [string]$GameDir = "D:\steam\steamapps\common\Nomad Drive",
    [string]$DepSource = ""
)

$ErrorActionPreference = "Stop"

$ToolDir    = Split-Path -Parent $PSScriptRoot
$PluginDll  = Join-Path $ToolDir "dist\NomadCoopTool.dll"
$DoorstopDir = Join-Path $ToolDir "deps\doorstop"
$HarmonyDir  = Join-Path $ToolDir "deps\harmony"

if (-not (Test-Path -LiteralPath (Join-Path $GameDir "Nomad Drive.exe"))) {
    throw "未在 $GameDir 找到 Nomad Drive.exe，请检查 -GameDir 参数。"
}

# 1. 首次安装前自动备份原始存档
$backupScript = Join-Path $PSScriptRoot "backup_saves.ps1"
if (Test-Path -LiteralPath $backupScript) {
    $hasBackup = (Get-ChildItem -Path "D:\NomadDrive_CoopBackups" -Directory -Filter "backup_*" -ErrorAction SilentlyContinue | Measure-Object).Count -gt 0
    if (-not $hasBackup) {
        Write-Host "[安全前置] 首次安装前自动备份原始存档..." -ForegroundColor Cyan
        & $backupScript -RefreshSandbox
    }
}

# 2. 准备 Unity Doorstop (winhttp.dll) 与 HarmonyX 依赖
if (-not (Test-Path -LiteralPath (Join-Path $DoorstopDir "winhttp.dll")) -or -not (Test-Path -LiteralPath (Join-Path $HarmonyDir "0Harmony.dll"))) {
    if (-not $DepSource) {
        if (Test-Path -LiteralPath "D:\steam\steamapps\common\PEAK\winhttp.dll") {
            $DepSource = "D:\steam\steamapps\common\PEAK"
        }
    }
    if (-not $DepSource -or -not (Test-Path -LiteralPath (Join-Path $DepSource "winhttp.dll"))) {
        throw "未找到 Unity Doorstop / Harmony 依赖，请传入 -DepSource。"
    }
    New-Item -ItemType Directory -Path $DoorstopDir -Force | Out-Null
    New-Item -ItemType Directory -Path $HarmonyDir -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $DepSource "winhttp.dll") -Destination (Join-Path $DoorstopDir "winhttp.dll") -Force
    foreach ($dll in @("0Harmony.dll", "MonoMod.RuntimeDetour.dll", "MonoMod.Utils.dll", "Mono.Cecil.dll", "Mono.Cecil.Mdb.dll", "Mono.Cecil.Pdb.dll", "Mono.Cecil.Rocks.dll")) {
        $src = Join-Path $DepSource "BepInEx\core\$dll"
        if (Test-Path -LiteralPath $src) {
            Copy-Item -LiteralPath $src -Destination (Join-Path $HarmonyDir $dll) -Force
        }
    }
}

# 3. 编译 NomadCoopTool.dll
$csproj = Join-Path $ToolDir "src\NomadCoopTool\NomadCoopTool.csproj"
if (Test-Path -LiteralPath $csproj) {
    Write-Host "[构建] 正在编译 NomadCoopTool.dll..." -ForegroundColor Cyan
    dotnet build $csproj -c Release -o (Join-Path $ToolDir "dist")
    if ($LASTEXITCODE -ne 0) { throw "dotnet build 失败。" }
}
if (-not (Test-Path -LiteralPath $PluginDll)) {
    throw "未找到 $PluginDll"
}

# 4. 清理旧的 BepInEx 测试残留（如存在）
foreach ($old in @("BepInEx", "preloader_*.log")) {
    Get-ChildItem -Path $GameDir -Filter $old -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}

# 5. 部署 Unity Doorstop (winhttp.dll + doorstop_config.ini) 到游戏根目录
Write-Host "[安装] 正在部署 Unity Doorstop 加载器到: $GameDir" -ForegroundColor Cyan
Copy-Item -LiteralPath (Join-Path $DoorstopDir "winhttp.dll") -Destination (Join-Path $GameDir "winhttp.dll") -Force

$doorstopIni = @"
[General]
enabled = true
target_assembly=NomadCoopTool\dist\NomadCoopTool.dll
redirect_output_log = false
boot_config_override =
ignore_disable_switch = false

[UnityMono]
dll_search_path_override =
debug_enabled = false
debug_address = 127.0.0.1:10000
debug_suspend = false

[Extra]
bypass_vulkan = false
"@
Set-Content -LiteralPath (Join-Path $GameDir "doorstop_config.ini") -Value $doorstopIni -Encoding ASCII

# 写入安装清单
$manifest = [PSCustomObject]@{
    installedAtUtc = (Get-Date).ToUniversalTime().ToString("o")
    gameDir        = $GameDir
    files          = @("winhttp.dll", "doorstop_config.ini")
}
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $ToolDir "installed_manifest.json") -Encoding UTF8

Write-Host "[OK] 安装完成！(Unity Doorstop + HarmonyX)" -ForegroundColor Green
Write-Host "     原始游戏文件 (Nomad Drive.exe 与 Managed/*.dll) 100% 未修改。" -ForegroundColor Green
