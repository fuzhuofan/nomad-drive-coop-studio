<#
.SYNOPSIS
    Nomad Drive 外部网页版双人联机控制台（零依赖，仅使用 Windows 内置 PowerShell HttpListener）
    启动后自动打开浏览器，支持任意电脑选择游戏路径、一键注入联机组件、主机建房、好友测速加入、存档保护与一键卸载。
#>
param(
    [int]$UiPort = 17777,
    [switch]$NoBrowser
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Windows.Forms

$ToolDir = $PSScriptRoot
$WebRoot = Join-Path $ToolDir "web"
$CfgPath = Join-Path $ToolDir "config.json"
$LogPath = Join-Path $ToolDir "logs\coop.log"
$BackupRoot = "D:\NomadDrive_CoopBackups"

function Detect-DefaultGameDir {
    $parent = Split-Path -Parent $ToolDir
    $candidates = @(
        $parent,
        $ToolDir,
        "D:\steam\steamapps\common\Nomad Drive",
        "C:\Program Files (x86)\Steam\steamapps\common\Nomad Drive",
        "E:\SteamLibrary\steamapps\common\Nomad Drive",
        "F:\SteamLibrary\steamapps\common\Nomad Drive"
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path -LiteralPath (Join-Path $c "Nomad Drive.exe"))) { return $c }
    }
    return $parent
}

function Load-Cfg {
    $def = [PSCustomObject]@{
        gameDir               = Detect-DefaultGameDir
        mode                  = "manual"
        transport             = "KCP"
        hostBindPort          = 7777
        joinAddress           = ""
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
        sandboxSaveDir        = "$BackupRoot\sandbox_saves\EvilSave"
        overlayToggleKey      = "F8"
        showOverlayOnStart    = $false
    }
    if (Test-Path -LiteralPath $CfgPath) {
        try {
            $loaded = Get-Content -LiteralPath $CfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($p in $loaded.PSObject.Properties) {
                if ($def.PSObject.Properties[$p.Name]) { $def.$($p.Name) = $p.Value }
            }
        } catch {}
    }
    if (-not $def.gameDir -or -not (Test-Path -LiteralPath (Join-Path $def.gameDir "Nomad Drive.exe"))) {
        $detected = Detect-DefaultGameDir
        if (Test-Path -LiteralPath (Join-Path $detected "Nomad Drive.exe")) { $def.gameDir = $detected }
    }
    return $def
}

function Save-Cfg($cfg) {
    $cfg | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $CfgPath -Encoding UTF8
}

function Get-LocalIpItems([int]$Port) {
    $vlan = New-Object System.Collections.Generic.List[object]
    $lan  = New-Object System.Collections.Generic.List[object]
    try {
        foreach ($ni in [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
            if ($ni.OperationalStatus -ne "Up") { continue }
            if ($ni.NetworkInterfaceType -eq "Loopback") { continue }
            $desc = ($ni.Name + " " + $ni.Description).ToLowerInvariant()
            foreach ($ua in $ni.GetIPProperties().UnicastAddresses) {
                if ($ua.Address.AddressFamily -ne [System.Net.Sockets.AddressFamily]::InterNetwork) { continue }
                $ip = $ua.Address.ToString()
                if ($ip.StartsWith("169.254.")) { continue }
                $isVlan = $ip.StartsWith("26.") -or $ip.StartsWith("100.") -or ($desc -match "radmin|tailscale|zerotier|wireguard|oray|hamachi")
                $item = [PSCustomObject]@{
                    addr  = "${ip}:${Port}"
                    label = $(if ($isVlan) { "[推荐·虚拟局域网] ${ip}:${Port}" } else { "[局域网] ${ip}:${Port}" })
                }
                if ($isVlan) { $vlan.Add($item) } else { $lan.Add($item) }
            }
        }
    } catch {}
    $all = New-Object System.Collections.Generic.List[object]
    foreach ($x in $vlan) { $all.Add($x) }
    foreach ($x in $lan)  { $all.Add($x) }
    if ($all.Count -eq 0) {
        $all.Add([PSCustomObject]@{ addr = "127.0.0.1:${Port}"; label = "[本机] 127.0.0.1:${Port}" })
    }
    return $all
}

function Get-SandboxSlots($cfg) {
    $root = if ($cfg.useSaveSandbox) { $cfg.sandboxSaveDir } else { "$env:USERPROFILE\AppData\LocalLow\Indie Devil\Nomad Drive\EvilSave" }
    $list = New-Object System.Collections.Generic.List[object]
    if (Test-Path -LiteralPath $root) {
        foreach ($d in (Get-ChildItem -LiteralPath $root -Directory -Filter "slot_*" -ErrorAction SilentlyContinue)) {
            $name = $d.Name; $saved = ""
            $meta = Join-Path $d.FullName "meta.json"
            if (Test-Path -LiteralPath $meta) {
                try {
                    $m = Get-Content -LiteralPath $meta -Raw -Encoding UTF8 | ConvertFrom-Json
                    if ($m.displayName) { $name = $m.displayName }
                    if ($m.lastSavedAt -and $m.lastSavedAt.Length -ge 16) { $saved = $m.lastSavedAt.Substring(5, 11).Replace("T", " ") }
                } catch {}
            }
            $list.Add([PSCustomObject]@{ slotId = $d.Name; displayName = $name; lastSaved = $saved })
        }
    }
    return ($list | Sort-Object lastSaved -Descending)
}

function Deploy-ToGameDir([string]$TargetGameDir) {
    if (-not $TargetGameDir -or -not (Test-Path -LiteralPath (Join-Path $TargetGameDir "Nomad Drive.exe"))) {
        return @{ ok = $false; message = "目标目录未找到 Nomad Drive.exe，请重新选择正确游戏目录。" }
    }
    $winhttpSrc = Join-Path $ToolDir "deps\doorstop\winhttp.dll"
    $dllSrc     = Join-Path $ToolDir "dist\NomadCoopTool.dll"
    if (-not (Test-Path -LiteralPath $winhttpSrc)) { return @{ ok = $false; message = "缺少依赖 deps\doorstop\winhttp.dll" } }
    if (-not (Test-Path -LiteralPath $dllSrc))     { return @{ ok = $false; message = "缺少组件 dist\NomadCoopTool.dll" } }

    # 若工具不在游戏目录内，把 NomadCoopTool 核心同步到目标游戏目录下的 NomadCoopTool\
    $targetToolDir = Join-Path $TargetGameDir "NomadCoopTool"
    if ([System.IO.Path]::GetFullPath($ToolDir).TrimEnd('\') -ine [System.IO.Path]::GetFullPath($targetToolDir).TrimEnd('\')) {
        New-Item -ItemType Directory -Path (Join-Path $targetToolDir "dist") -Force | Out-Null
        Copy-Item -LiteralPath $dllSrc -Destination (Join-Path $targetToolDir "dist\NomadCoopTool.dll") -Force
        if (Test-Path -LiteralPath $CfgPath) {
            Copy-Item -LiteralPath $CfgPath -Destination (Join-Path $targetToolDir "config.json") -Force
        }
    }

    # 自动前置备份原始存档（若尚未备份）
    $hasBackup = (Get-ChildItem -Path $BackupRoot -Directory -Filter "backup_*" -ErrorAction SilentlyContinue | Measure-Object).Count -gt 0
    if (-not $hasBackup -and (Test-Path -LiteralPath "$env:USERPROFILE\AppData\LocalLow\Indie Devil\Nomad Drive\EvilSave")) {
        & (Join-Path $ToolDir "scripts\backup_saves.ps1") -RefreshSandbox | Out-Null
    }

    Copy-Item -LiteralPath $winhttpSrc -Destination (Join-Path $TargetGameDir "winhttp.dll") -Force
    $ini = @"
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
    Set-Content -LiteralPath (Join-Path $TargetGameDir "doorstop_config.ini") -Value $ini -Encoding ASCII
    return @{ ok = $true; message = "✓ 一键注入成功！（仅部署 winhttp.dll + doorstop_config.ini，原游戏主程序零修改）" }
}

function Invoke-UdpProbe([string]$RawAddr, [int]$DefaultPort, [string]$Password) {
    $h = if ($RawAddr) { $RawAddr.Trim() } else { "" }; $p = $DefaultPort
    if (-not $h) { return @{ ok = $false; message = "请先输入主机 IP:端口" } }
    if ($h -match '^([^:]+):(\d+)$') { $h = $Matches[1].Trim(); $p = [int]$Matches[2] }

    try {
        $ip = $null
        if (-not [System.Net.IPAddress]::TryParse($h, [ref]$ip)) {
            $ip = [System.Net.Dns]::GetHostAddresses($h) | Where-Object { $_.AddressFamily -eq "InterNetwork" } | Select-Object -First 1
        }
        if (-not $ip) { return @{ ok = $false; message = "✗ 无法解析主机地址: $h" } }

        $pwdHash = ""
        if ($Password) {
            $sha = [System.Security.Cryptography.SHA256]::Create()
            $bytes = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes("nomad_coop:" + $Password))
            $pwdHash = ($bytes | ForEach-Object { $_.ToString("x2") }) -join ""
            $sha.Dispose()
        }

        $req = @{ magic = "NOMAD_COOP_V1"; modVersion = "1.0.0"; protocolVersion = 1; gameVersion = ""; passwordHash = $pwdHash } | ConvertTo-Json -Compress
        $udp = New-Object System.Net.Sockets.UdpClient
        $udp.Client.ReceiveTimeout = 2500
        $payload = [System.Text.Encoding]::UTF8.GetBytes($req)
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        [void]$udp.Send($payload, $payload.Length, $ip.ToString(), $p + 1)
        $remote = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
        $respBytes = $udp.Receive([ref]$remote)
        $sw.Stop()
        $udp.Close()

        $resp = [System.Text.Encoding]::UTF8.GetString($respBytes) | ConvertFrom-Json
        if ($resp.ok) {
            return @{ ok = $true; rttMs = $sw.ElapsedMilliseconds; message = "✓ 连通正常 ($($sw.ElapsedMilliseconds)ms) · $($resp.message)" }
        } else {
            return @{ ok = $false; message = "✗ 主机拒绝 [$($resp.code)]：$($resp.message)" }
        }
    } catch [System.Net.Sockets.SocketException] {
        $code = $_.Exception.SocketErrorCode
        if ($code -eq "TimedOut") {
            return @{ ok = $false; message = "✗ 连接超时：无法收到 ${h}:$($p+1) 回应。请确认主机已建房、双方在同一虚拟局域网且主机已点「放行防火墙」。" }
        }
        if ($code -eq "ConnectionReset") {
            return @{ ok = $false; message = "✗ 端口未监听：主机 $h 可达，但尚未建房或端口不一致。" }
        }
        return @{ ok = $false; message = "✗ 网络错误 ($code)：$($_.Exception.Message)" }
    } catch {
        return @{ ok = $false; message = "✗ 探测失败：$($_.Exception.Message)" }
    }
}

function Send-Json($res, $obj, [int]$code = 200) {
    $res.StatusCode = $code
    $res.ContentType = "application/json; charset=utf-8"
    $bytes = [System.Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 6 -Compress))
    $res.ContentLength64 = $bytes.Length
    $res.OutputStream.Write($bytes, 0, $bytes.Length)
    $res.Close()
}

$listener = New-Object System.Net.HttpListener
$prefix = "http://127.0.0.1:$UiPort/"
$listener.Prefixes.Add($prefix)
$listener.Start()

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "  Nomad Drive 网页联机控制台已启动: $prefix" -ForegroundColor Green
Write-Host "  关闭此窗口即可退出控制台（不影响已启动的游戏）" -ForegroundColor Gray
Write-Host "==========================================================" -ForegroundColor Cyan

if (-not $NoBrowser) {
    Start-Process $prefix
}

try {
    while ($listener.IsListening) {
        $ctx = $listener.GetContext()
        $req = $ctx.Request
        $res = $ctx.Response
        $path = $req.Url.AbsolutePath

        try {
            if ($path -eq "/" -or $path -eq "/index.html") {
                $html = [System.IO.File]::ReadAllBytes((Join-Path $WebRoot "index.html"))
                $res.ContentType = "text/html; charset=utf-8"
                $res.ContentLength64 = $html.Length
                $res.OutputStream.Write($html, 0, $html.Length)
                $res.Close()
                continue
            }

            $bodyObj = $null
            if ($req.HttpMethod -eq "POST") {
                $sr = New-Object System.IO.StreamReader($req.InputStream, [System.Text.Encoding]::UTF8)
                $rawBody = $sr.ReadToEnd()
                $sr.Close()
                if ($rawBody) { $bodyObj = $rawBody | ConvertFrom-Json }
            }

            $cfg = Load-Cfg

            switch ($path) {
                "/api/state" {
                    $gd = $cfg.gameDir
                    $exeFound = $gd -and (Test-Path -LiteralPath (Join-Path $gd "Nomad Drive.exe"))
                    $bridgeOk = $exeFound -and (Test-Path -LiteralPath (Join-Path $gd "winhttp.dll")) -and (Test-Path -LiteralPath (Join-Path $gd "doorstop_config.ini"))
                    $latestBk = Get-ChildItem -Path $BackupRoot -Directory -Filter "backup_*" -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1
                    $logHint = ""
                    $activeLog = Join-Path $gd "NomadCoopTool\logs\coop.log"
                    if (-not (Test-Path -LiteralPath $activeLog)) { $activeLog = $LogPath }
                    if (Test-Path -LiteralPath $activeLog) {
                        $tail = Get-Content -LiteralPath $activeLog -Tail 1 -Encoding UTF8 -ErrorAction SilentlyContinue
                        if ($tail -match "StartHost\(\) invoked successfully") { $logHint = "🟢 主机房间已运行中！好友现在可以直接加入。" }
                        elseif ($tail -match "StartClient\(\) invoked") { $logHint = "🔵 客户端正在连入主机房间..." }
                        elseif ($tail -match "\[ERROR\]|Status Error:") { $logHint = "🔴 $tail" }
                    }
                    Send-Json $res @{
                        gameDir          = $gd
                        gameExeFound     = $exeFound
                        bridgeInstalled  = $bridgeOk
                        hasBackup        = ($null -ne $latestBk)
                        latestBackupName = $(if ($latestBk) { $latestBk.Name } else { "" })
                        localIps         = @(Get-LocalIpItems -Port $cfg.hostBindPort)
                        sandboxSlots     = @(Get-SandboxSlots $cfg)
                        config           = $cfg
                        lastLogHint      = $logHint
                    }
                }
                "/api/browse" {
                    $fbd = New-Object System.Windows.Forms.FolderBrowserDialog
                    $fbd.Description = "请选择包含 Nomad Drive.exe 的游戏目录"
                    if ($cfg.gameDir -and (Test-Path -LiteralPath $cfg.gameDir)) { $fbd.SelectedPath = $cfg.gameDir }
                    $top = New-Object System.Windows.Forms.Form -Property @{ TopMost = $true }
                    $dr = $fbd.ShowDialog($top)
                    $top.Dispose()
                    if ($dr -eq [System.Windows.Forms.DialogResult]::OK) {
                        $cfg.gameDir = $fbd.SelectedPath
                        Save-Cfg $cfg
                        Send-Json $res @{ ok = $true; gameDir = $cfg.gameDir }
                    } else {
                        Send-Json $res @{ ok = $false; message = "已取消选择目录。" }
                    }
                }
                "/api/deploy" {
                    if ($bodyObj -and $bodyObj.gameDir) { $cfg.gameDir = $bodyObj.gameDir; Save-Cfg $cfg }
                    $r = Deploy-ToGameDir -TargetGameDir $cfg.gameDir
                    Send-Json $res $r
                }
                "/api/host" {
                    if ($bodyObj -and $bodyObj.gameDir) { $cfg.gameDir = $bodyObj.gameDir }
                    if ($bodyObj) {
                        $cfg.continueSlotId = [string]$bodyObj.slotId
                        if ($bodyObj.worldName) { $cfg.worldName = [string]$bodyObj.worldName }
                    }
                    $cfg.mode = "host"; $cfg.showOverlayOnStart = $false
                    Save-Cfg $cfg

                    $dep = Deploy-ToGameDir -TargetGameDir $cfg.gameDir
                    if (-not $dep.ok) { Send-Json $res $dep; break }

                    # 同步最新 config 到目标游戏目录
                    $targetCfg = Join-Path $cfg.gameDir "NomadCoopTool\config.json"
                    if ([System.IO.Path]::GetFullPath($CfgPath) -ine [System.IO.Path]::GetFullPath($targetCfg)) {
                        Copy-Item -LiteralPath $CfgPath -Destination $targetCfg -Force
                    }

                    $exe = Join-Path $cfg.gameDir "Nomad Drive.exe"
                    $args = @("--coop-mode=host", "--coop-port=$($cfg.hostBindPort)", "--coop-transport=$($cfg.transport)", "--coop-tickrate=$($cfg.tickRate)", "--coop-max=$($cfg.maxPlayers)", "--coop-sandbox=$($cfg.useSaveSandbox)")
                    if ($cfg.continueSlotId) { $args += "--coop-slot=$($cfg.continueSlotId)" }
                    Start-Process -FilePath $exe -ArgumentList $args -WorkingDirectory $cfg.gameDir
                    Send-Json $res @{ ok = $true; message = "🚀 已启动游戏并自动建房（$($cfg.transport) :$($cfg.hostBindPort), $($cfg.tickRate)Hz）！" }
                }
                "/api/probe" {
                    $r = Invoke-UdpProbe -RawAddr ([string]$bodyObj.address) -DefaultPort $cfg.joinPort -Password $cfg.roomPassword
                    Send-Json $res $r
                }
                "/api/join" {
                    if ($bodyObj -and $bodyObj.gameDir) { $cfg.gameDir = $bodyObj.gameDir }
                    $raw = ([string]$bodyObj.address).Trim()
                    $h = $raw; $p = $cfg.joinPort
                    if ($raw -match '^([^:]+):(\d+)$') { $h = $Matches[1].Trim(); $p = [int]$Matches[2] }
                    $cfg.joinAddress = $h; $cfg.joinPort = $p; $cfg.mode = "join"; $cfg.showOverlayOnStart = $false
                    Save-Cfg $cfg

                    $dep = Deploy-ToGameDir -TargetGameDir $cfg.gameDir
                    if (-not $dep.ok) { Send-Json $res $dep; break }

                    $targetCfg = Join-Path $cfg.gameDir "NomadCoopTool\config.json"
                    if ([System.IO.Path]::GetFullPath($CfgPath) -ine [System.IO.Path]::GetFullPath($targetCfg)) {
                        Copy-Item -LiteralPath $CfgPath -Destination $targetCfg -Force
                    }

                    $exe = Join-Path $cfg.gameDir "Nomad Drive.exe"
                    $args = @("--coop-mode=join", "--coop-ip=${h}:${p}", "--coop-transport=$($cfg.transport)", "--coop-sandbox=$($cfg.useSaveSandbox)")
                    Start-Process -FilePath $exe -ArgumentList $args -WorkingDirectory $cfg.gameDir
                    Send-Json $res @{ ok = $true; message = "🎮 已启动游戏并自动连入 ${h}:${p}（掉线自动重连已开启）！" }
                }
                "/api/config" {
                    if ($bodyObj.gameDir) { $cfg.gameDir = [string]$bodyObj.gameDir }
                    if ($bodyObj.transport) { $cfg.transport = [string]$bodyObj.transport }
                    if ($bodyObj.port) { $cfg.hostBindPort = [int]$bodyObj.port; $cfg.joinPort = [int]$bodyObj.port }
                    if ($bodyObj.tickRate) { $cfg.tickRate = [int]$bodyObj.tickRate }
                    $cfg.roomPassword = [string]$bodyObj.roomPassword
                    $cfg.useSaveSandbox = [bool]$bodyObj.useSaveSandbox
                    Save-Cfg $cfg
                    Send-Json $res @{ ok = $true; message = "✓ 高级设置已保存。" }
                }
                "/api/firewall" {
                    $p1 = $cfg.hostBindPort; $p2 = $cfg.hostBindPort + 1
                    $cmd = "/c netsh advfirewall firewall add rule name=`"NomadCoop Game UDP $p1`" dir=in action=allow protocol=UDP localport=$p1 & netsh advfirewall firewall add rule name=`"NomadCoop Probe UDP $p2`" dir=in action=allow protocol=UDP localport=$p2 & netsh advfirewall firewall add rule name=`"NomadCoop Game TCP $p1`" dir=in action=allow protocol=TCP localport=$p1"
                    Start-Process -FilePath "cmd.exe" -ArgumentList $cmd -Verb RunAs -WindowStyle Hidden -Wait
                    Send-Json $res @{ ok = $true; message = "✓ 已放行防火墙端口 UDP/TCP $p1 与 UDP $p2。" }
                }
                "/api/backup" {
                    & (Join-Path $ToolDir "scripts\backup_saves.ps1") | Out-Null
                    Send-Json $res @{ ok = $true; message = "✓ 原始存档全量备份完成并通过 SHA-256 校验！" }
                }
                "/api/restore" {
                    & (Join-Path $ToolDir "scripts\restore_saves.ps1") -RestoreToSandboxOnly -Force | Out-Null
                    Send-Json $res @{ ok = $true; message = "✓ 已通过 SHA-256 校验并恢复沙盒存档副本。" }
                }
                "/api/uninstall" {
                    $gd = if ($bodyObj -and $bodyObj.gameDir) { [string]$bodyObj.gameDir } else { $cfg.gameDir }
                    & (Join-Path $ToolDir "scripts\uninstall.ps1") -GameDir $gd | Out-Null
                    Send-Json $res @{ ok = $true; message = "✓ 已卸载联机加载器，游戏恢复为 100% 纯净状态（原始存档与备份完整保留）。" }
                }
                "/api/logs" {
                    $activeLog = Join-Path $cfg.gameDir "NomadCoopTool\logs\coop.log"
                    if (-not (Test-Path -LiteralPath $activeLog)) { $activeLog = $LogPath }
                    $txt = if (Test-Path -LiteralPath $activeLog) { (Get-Content -LiteralPath $activeLog -Tail 35 -Encoding UTF8) -join "`n" } else { "(暂无日志)" }
                    Send-Json $res @{ ok = $true; logs = $txt }
                }
                "/api/studio/palette" {
                    $cmdDir = Join-Path $cfg.gameDir "NomadCoopTool\commands"
                    $palFile = Join-Path $cmdDir "palette.json"
                    if (Test-Path -LiteralPath $palFile) {
                        $rawPal = Get-Content -LiteralPath $palFile -Raw -Encoding UTF8 | ConvertFrom-Json
                        Send-Json $res @{ ok = $true; source = "game"; colors = @($rawPal) }
                    } else {
                        # Fallback automotive spray paint palette until game world exports live SprayPaintPalette
                        $fallback = @(
                            @{ name="雪白"; hex="#F2F2F2"; r=242; g=242; b=242 },
                            @{ name="炭黑"; hex="#1F2226"; r=31; g=34; b=38 },
                            @{ name="银灰"; hex="#9BA3AD"; r=155; g=163; b=173 },
                            @{ name="深灰"; hex="#4A5058"; r=74; g=80; b=88 },
                            @{ name="烈焰红"; hex="#D9322B"; r=217; g=50; b=43 },
                            @{ name="酒红"; hex="#7A1C1C"; r=122; g=28; b=28 },
                            @{ name="日落橙"; hex="#E67E22"; r=230; g=126; b=34 },
                            @{ name="明黄"; hex="#F1C40F"; r=241; g=196; b=15 },
                            @{ name="沙米"; hex="#D9C5A0"; r=217; g=197; b=160 },
                            @{ name="橄榄绿"; hex="#556B2F"; r=85; g=107; b=47 },
                            @{ name="森绿"; hex="#1E8449"; r=30; g=132; b=73 },
                            @{ name="薄荷青"; hex="#1ABC9C"; r=26; g=188; b=156 },
                            @{ name="天蓝"; hex="#3498DB"; r=52; g=152; b=219 },
                            @{ name="深海蓝"; hex="#1F4E79"; r=31; g=78; b=121 },
                            @{ name="紫罗兰"; hex="#8E44AD"; r=142; g=68; b=173 },
                            @{ name="樱花粉"; hex="#F08CA8"; r=240; g=140; b=168 },
                            @{ name="复古棕"; hex="#795548"; r=121; g=85; b=72 }
                        )
                        Send-Json $res @{ ok = $true; source = "fallback"; colors = $fallback }
                    }
                }
                "/api/studio/action" {
                    $cmdDir = Join-Path $cfg.gameDir "NomadCoopTool\commands"
                    New-Item -ItemType Directory -Path $cmdDir -Force | Out-Null
                    $cmdId = [Guid]::NewGuid().ToString("N").Substring(0, 8)
                    $cmdObj = @{
                        id            = $cmdId
                        action        = [string]$bodyObj.action
                        solidColorHex = $(if ($bodyObj.solidColorHex) { [string]$bodyObj.solidColorHex } else { "#FFFFFF" })
                    }
                    $resFile = Join-Path $cmdDir "result.json"
                    $cmdFile = Join-Path $cmdDir "cmd.json"
                    $cmdObj | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $cmdFile -Encoding UTF8

                    $reply = $null
                    for ($w = 0; $w -lt 14; $w++) {
                        Start-Sleep -Milliseconds 200
                        if (Test-Path -LiteralPath $resFile) {
                            try {
                                $ro = Get-Content -LiteralPath $resFile -Raw -Encoding UTF8 | ConvertFrom-Json
                                if ($ro.id -eq $cmdId) { $reply = $ro; break }
                            } catch {}
                        }
                    }
                    if ($reply) {
                        Send-Json $res @{ ok = [bool]$reply.ok; message = [string]$reply.message }
                    } else {
                        Send-Json $res @{ ok = $false; message = "指令已发送，但游戏未响应（请确认你已作为主机启动游戏并进入世界）。" }
                    }
                }
                "/api/studio/upload_print" {
                    $cmdDir = Join-Path $cfg.gameDir "NomadCoopTool\commands"
                    New-Item -ItemType Directory -Path $cmdDir -Force | Out-Null
                    $b64 = [string]$bodyObj.imageBase64
                    if ($b64 -match '^data:image/[^;]+;base64,(.+)$') { $b64 = $Matches[1] }
                    $pngBytes = [Convert]::FromBase64String($b64)
                    $imgPath = Join-Path $cmdDir "print_image.png"
                    [System.IO.File]::WriteAllBytes($imgPath, $pngBytes)

                    $actionName = if ($bodyObj.action) { [string]$bodyObj.action } elseif ([bool]$bodyObj.printNow) { "print_decal" } else { "" }
                    if (-not $actionName) {
                        Send-Json $res @{ ok = $true; message = "✓ 图案已缓存到游戏！切回游戏按 F9 开启 3D 贴膜实时预览。" }
                        break
                    }

                    $cmdId = [Guid]::NewGuid().ToString("N").Substring(0, 8)
                    $cmdObj = @{
                        id       = $cmdId
                        action   = $actionName
                        size     = $(if ($bodyObj.size) { [double]$bodyObj.size } else { 1.4 })
                        angle    = $(if ($null -ne $bodyObj.angle) { [double]$bodyObj.angle } else { 0.0 })
                        opacity  = $(if ($bodyObj.opacity) { [double]$bodyObj.opacity } else { 1.0 })
                        depth    = 0.7
                        autoPrep = $(if ($null -ne $bodyObj.autoPrep) { [bool]$bodyObj.autoPrep } else { $true })
                    }
                    $resFile = Join-Path $cmdDir "result.json"
                    $cmdFile = Join-Path $cmdDir "cmd.json"
                    $cmdObj | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $cmdFile -Encoding UTF8

                    $reply = $null
                    for ($w = 0; $w -lt 18; $w++) {
                        Start-Sleep -Milliseconds 200
                        if (Test-Path -LiteralPath $resFile) {
                            try {
                                $ro = Get-Content -LiteralPath $resFile -Raw -Encoding UTF8 | ConvertFrom-Json
                                if ($ro.id -eq $cmdId) { $reply = $ro; break }
                            } catch {}
                        }
                    }
                    if ($reply) {
                        Send-Json $res @{ ok = [bool]$reply.ok; message = [string]$reply.message }
                    } else {
                        Send-Json $res @{ ok = $false; message = "图案已保存，但游戏未响应（请确认主机已进世界；你也可以切回游戏对准车身按 F9）。" }
                    }
                }
                default {
                    Send-Json $res @{ ok = $false; message = "Not Found" } 404
                }
            }
        } catch {
            Send-Json $res @{ ok = $false; message = "操作异常: $($_.Exception.Message)" } 500
        }
    }
} finally {
    $listener.Stop()
    $listener.Close()
}
