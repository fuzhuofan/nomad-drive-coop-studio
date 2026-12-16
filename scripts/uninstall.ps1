<#
.SYNOPSIS
    完全卸载 NomadCoopTool 与 BepInEx 加载器（100% 回滚，不删除原始存档与任何备份）
#>
param(
    [string]$GameDir = "D:\steam\steamapps\common\Nomad Drive",
    [switch]$RemoveToolFolder
)

$ErrorActionPreference = "Stop"
$ToolDir = Split-Path -Parent $PSScriptRoot

Write-Host "[卸载] 正在从 $GameDir 移除 NomadCoopTool 与 BepInEx 加载器..." -ForegroundColor Cyan

foreach ($f in @("winhttp.dll", "doorstop_config.ini")) {
    $p = Join-Path $GameDir $f
    if (Test-Path -LiteralPath $p) {
        Remove-Item -LiteralPath $p -Force
        Write-Host "  已移除: $p" -ForegroundColor Yellow
    }
}

$bepDir = Join-Path $GameDir "BepInEx"
if (Test-Path -LiteralPath $bepDir) {
    Remove-Item -LiteralPath $bepDir -Recurse -Force
    Write-Host "  已移除: $bepDir" -ForegroundColor Yellow
}

$manifestPath = Join-Path $ToolDir "installed_manifest.json"
if (Test-Path -LiteralPath $manifestPath) {
    Remove-Item -LiteralPath $manifestPath -Force
}

if ($RemoveToolFolder -and (Test-Path -LiteralPath $ToolDir)) {
    Write-Host "  提示: 如需彻底删除 $ToolDir，请在脚本退出后手动删除。" -ForegroundColor Yellow
}

Write-Host "[OK] 卸载完成！游戏本体已恢复为 100% 原始纯净状态。" -ForegroundColor Green
Write-Host "     原始存档与 D:\NomadDrive_CoopBackups 中的全部备份均完整保留。" -ForegroundColor Green
