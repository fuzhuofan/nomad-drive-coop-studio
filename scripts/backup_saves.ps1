<#
.SYNOPSIS
    Nomad Drive 存档自动备份与校验脚本（只读原始存档，不修改、不删除、不上传）
.DESCRIPTION
    1. 将 %USERPROFILE%\AppData\LocalLow\Indie Devil\Nomad Drive\EvilSave 全量复制到独立备份目录。
    2. 为每个备份文件计算 SHA-256 校验值，生成 manifest.sha256.json。
    3. 可选创建/刷新测试用沙盒存档副本（Sandbox），后续联机测试一律读写该副本，原始存档完全隔离。
#>
param(
    [string]$SourceSaveDir = "$env:USERPROFILE\AppData\LocalLow\Indie Devil\Nomad Drive\EvilSave",
    [string]$BackupRoot    = "D:\NomadDrive_CoopBackups",
    [switch]$RefreshSandbox,
    [switch]$VerifyOnly,
    [string]$BackupDirToVerify = ""
)

$ErrorActionPreference = "Stop"

function Get-RelativePathCompat {
    param([string]$BaseDir, [string]$FullPath)
    $base = (Resolve-Path -LiteralPath $BaseDir).Path.TrimEnd('\') + '\'
    $full = (Resolve-Path -LiteralPath $FullPath).Path
    if ($full.StartsWith($base, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $full.Substring($base.Length)
    }
    return $full
}

if ($VerifyOnly) {
    if (-not $BackupDirToVerify) {
        $latest = Get-ChildItem -LiteralPath $BackupRoot -Directory -Filter "backup_*" -ErrorAction SilentlyContinue |
                  Sort-Object Name -Descending | Select-Object -First 1
        if (-not $latest) { throw "未在 $BackupRoot 找到任何备份目录。" }
        $BackupDirToVerify = $latest.FullName
    }
    $manifestPath = Join-Path $BackupDirToVerify "manifest.sha256.json"
    if (-not (Test-Path -LiteralPath $manifestPath)) { throw "未找到校验清单: $manifestPath" }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $ok = 0; $fail = 0
    foreach ($entry in $manifest.files) {
        $target = Join-Path (Join-Path $BackupDirToVerify "EvilSave") $entry.relativePath
        if (-not (Test-Path -LiteralPath $target)) {
            Write-Host "[MISSING] $($entry.relativePath)" -ForegroundColor Red
            $fail++
            continue
        }
        $actual = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -eq $entry.sha256) {
            $ok++
        } else {
            Write-Host "[MISMATCH] $($entry.relativePath)" -ForegroundColor Red
            $fail++
        }
    }
    Write-Host "校验完成: $ok 通过, $fail 失败 (目录: $BackupDirToVerify)" -ForegroundColor $(if ($fail -eq 0) { "Green" } else { "Red" })
    if ($fail -gt 0) { exit 1 }
    exit 0
}

if (-not (Test-Path -LiteralPath $SourceSaveDir)) {
    throw "未找到原始存档目录: $SourceSaveDir"
}

New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null
$timestamp = Get-Date -Format "yyyyMMdd_HHmmss"
$backupDir = Join-Path $BackupRoot "backup_$timestamp"
$backupSaveDir = Join-Path $backupDir "EvilSave"
New-Item -ItemType Directory -Path $backupSaveDir -Force | Out-Null

Write-Host "[1/3] 正在只读复制原始存档到独立目录: $backupSaveDir" -ForegroundColor Cyan
Copy-Item -LiteralPath $SourceSaveDir -Destination $backupDir -Recurse -Force

Write-Host "[2/3] 正在生成 SHA-256 校验清单..." -ForegroundColor Cyan
$allFiles = Get-ChildItem -LiteralPath $backupSaveDir -File -Recurse | Sort-Object FullName
$entries = New-Object System.Collections.Generic.List[object]
$totalBytes = 0L

foreach ($f in $allFiles) {
    $rel = Get-RelativePathCompat -BaseDir $backupSaveDir -FullPath $f.FullName
    $hash = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $srcFile = Join-Path $SourceSaveDir $rel
    $srcHash = (Get-FileHash -LiteralPath $srcFile -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $srcHash) {
        throw "复制校验失败: $rel (源=$srcHash, 备份=$hash)"
    }
    $entries.Add([PSCustomObject]@{
        relativePath = $rel
        sizeBytes    = $f.Length
        lastWriteUtc = $f.LastWriteTimeUtc.ToString("o")
        sha256       = $hash
    })
    $totalBytes += $f.Length
}

$manifestObj = [PSCustomObject]@{
    tool          = "NomadCoopTool SaveBackup"
    createdAtUtc  = (Get-Date).ToUniversalTime().ToString("o")
    sourceDir     = $SourceSaveDir
    backupDir     = $backupSaveDir
    fileCount     = $entries.Count
    totalBytes    = $totalBytes
    algorithm     = "SHA256"
    files         = $entries
}

$manifestPath = Join-Path $backupDir "manifest.sha256.json"
$manifestObj | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

# Also write a human-readable .sha256sum file
$sumLines = $entries | ForEach-Object { "$($_.sha256)  $($_.relativePath)" }
$sumLines | Set-Content -LiteralPath (Join-Path $backupDir "manifest.sha256sum") -Encoding UTF8

Write-Host "[OK] 备份完成: $($entries.Count) 个文件, $([Math]::Round($totalBytes / 1MB, 2)) MB" -ForegroundColor Green
Write-Host "     备份路径: $backupDir" -ForegroundColor Green
Write-Host "     校验清单: $manifestPath" -ForegroundColor Green

$sandboxSaveDir = Join-Path $BackupRoot "sandbox_saves\EvilSave"
if ($RefreshSandbox -or -not (Test-Path -LiteralPath $sandboxSaveDir)) {
    Write-Host "[3/3] 正在初始化测试用沙盒存档副本: $sandboxSaveDir" -ForegroundColor Cyan
    $sandboxParent = Split-Path -Parent $sandboxSaveDir
    if (Test-Path -LiteralPath $sandboxSaveDir) {
        Remove-Item -LiteralPath $sandboxSaveDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $sandboxParent -Force | Out-Null
    Copy-Item -LiteralPath $backupSaveDir -Destination $sandboxParent -Recurse -Force
    Write-Host "[OK] 沙盒存档副本已就绪（联机测试将只读写此目录，原始存档零修改）" -ForegroundColor Green
} else {
    Write-Host "[3/3] 沙盒存档副本已存在，跳过覆盖: $sandboxSaveDir（如需重置请加 -RefreshSandbox）" -ForegroundColor Yellow
}
