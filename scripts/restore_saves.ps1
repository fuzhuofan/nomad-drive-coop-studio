<#
.SYNOPSIS
    存档安全恢复脚本（先校验备份 SHA-256，再自动快照当前存档，最后恢复）
#>
param(
    [string]$BackupRoot    = "D:\NomadDrive_CoopBackups",
    [string]$BackupName    = "",
    [string]$TargetSaveDir = "$env:USERPROFILE\AppData\LocalLow\Indie Devil\Nomad Drive\EvilSave",
    [switch]$RestoreToSandboxOnly,
    [switch]$Force
)

$ErrorActionPreference = "Stop"

if ($RestoreToSandboxOnly) {
    $TargetSaveDir = Join-Path $BackupRoot "sandbox_saves\EvilSave"
}

$backups = Get-ChildItem -LiteralPath $BackupRoot -Directory -Filter "backup_*" -ErrorAction SilentlyContinue |
           Sort-Object Name -Descending
if (-not $backups -or $backups.Count -eq 0) {
    throw "未在 $BackupRoot 找到任何备份目录。"
}

$chosen = if ($BackupName) {
    $backups | Where-Object { $_.Name -eq $BackupName } | Select-Object -First 1
} else {
    $backups | Select-Object -First 1
}

if (-not $chosen) { throw "未找到指定备份: $BackupName" }

Write-Host "[1/3] 正在校验备份完整性: $($chosen.FullName)" -ForegroundColor Cyan
$verifyScript = Join-Path $PSScriptRoot "backup_saves.ps1"
& $verifyScript -VerifyOnly -BackupDirToVerify $chosen.FullName
if ($LASTEXITCODE -ne 0) { throw "备份校验失败，已中止恢复！" }

if (-not $Force -and -not $RestoreToSandboxOnly) {
    Write-Host "即将把备份 $($chosen.Name) 恢复到原始存档目录:" -ForegroundColor Yellow
    Write-Host "  $TargetSaveDir" -ForegroundColor Yellow
    $ans = Read-Host "确认继续请输 YES (当前目录会先自动创建恢复前安全快照)"
    if ($ans -ne "YES") {
        Write-Host "已取消恢复。" -ForegroundColor Yellow
        exit 0
    }
}

# 2. 恢复前先为当前目标目录创建一个 safety_pre_restore 快照（绝不直接丢失任何数据）
if (Test-Path -LiteralPath $TargetSaveDir) {
    $preSnap = Join-Path $BackupRoot ("pre_restore_" + (Get-Date -Format "yyyyMMdd_HHmmss"))
    New-Item -ItemType Directory -Path $preSnap -Force | Out-Null
    Copy-Item -LiteralPath $TargetSaveDir -Destination $preSnap -Recurse -Force
    Write-Host "[2/3] 已创建恢复前安全快照: $preSnap" -ForegroundColor Green
    Remove-Item -LiteralPath $TargetSaveDir -Recurse -Force
}

$parentDir = Split-Path -Parent $TargetSaveDir
New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $chosen.FullName "EvilSave") -Destination $parentDir -Recurse -Force

Write-Host "[3/3] 存档恢复完成！" -ForegroundColor Green
Write-Host "      来源备份: $($chosen.FullName)" -ForegroundColor Green
Write-Host "      目标目录: $TargetSaveDir" -ForegroundColor Green
