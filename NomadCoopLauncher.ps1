<#
.SYNOPSIS
    Nomad Drive 双人联机 + 存档保护 启动器 (V1)
#>
param(
    [string]$GameDir = "D:\steam\steamapps\common\Nomad Drive"
)

$ErrorActionPreference = "Stop"
$ToolDir = $PSScriptRoot
$CfgPath = Join-Path $ToolDir "config.json"
$LogPath = Join-Path $ToolDir "logs\coop.log"
$GameExe = Join-Path $GameDir "Nomad Drive.exe"

function Load-Cfg {
    if (Test-Path -LiteralPath $CfgPath) {
        return Get-Content -LiteralPath $CfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
    }
    return [PSCustomObject]@{
        mode = "manual"; transport = "KCP"; hostBindPort = 7777; joinAddress = "127.0.0.1"; joinPort = 7777
        maxPlayers = 2; tickRate = 30; kcpIntervalMs = 10; kcpTimeoutMs = 15000; worldName = "Nomad Coop V1"
        worldSeed = 0; continueSlotId = ""; roomPassword = ""; enablePreflightProbe = $true
        autoReconnect = $true; reconnectMaxAttempts = 5; reconnectBaseDelaySec = 3.0
        useSaveSandbox = $true; sandboxSaveDir = "D:\NomadDrive_CoopBackups\sandbox_saves\EvilSave"
        overlayToggleKey = "F8"; showOverlayOnStart = $true
    }
}

function Save-Cfg($cfg) {
    $cfg | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $CfgPath -Encoding UTF8
}

function Show-LocalIPs {
    Write-Host "本机可用局域网/虚拟局域网 IP:" -ForegroundColor Cyan
    Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { $_.IPAddress -notlike "127.*" -and $_.IPAddress -notlike "169.254.*" } |
        ForEach-Object { Write-Host ("  - {0,-16} ({1})" -f $_.IPAddress, $_.InterfaceAlias) -ForegroundColor Gray }
}

function Test-HostUdpProbe([string]$TargetHost, [int]$GamePort, [string]$Password) {
    $probePort = $GamePort + 1
    try {
        $ip = $null
        if (-not [System.Net.IPAddress]::TryParse($TargetHost, [ref]$ip)) {
            $addrs = [System.Net.Dns]::GetHostAddresses($TargetHost)
            $ip = $addrs | Where-Object { $_.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetwork } | Select-Object -First 1
        }
        if (-not $ip) { Write-Host "[探测失败] 无法解析地址: $TargetHost" -ForegroundColor Red; return $false }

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
        [void]$udp.Send($payload, $payload.Length, $ip.ToString(), $probePort)
        $remote = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
        $respBytes = $udp.Receive([ref]$remote)
        $sw.Stop()
        $udp.Close()

        $resp = [System.Text.Encoding]::UTF8.GetString($respBytes) | ConvertFrom-Json
        if ($resp.ok) {
            Write-Host "[探测成功] $($sw.ElapsedMilliseconds)ms | $($resp.message)" -ForegroundColor Green
            return $true
        } else {
            Write-Host "[主机拒绝] [$($resp.code)] $($resp.message)" -ForegroundColor Red
            return $false
        }
    } catch [System.Net.Sockets.SocketException] {
        Write-Host "[探测失败] 无法连接 ${TargetHost}:${probePort} ($($_.Exception.SocketErrorCode))。" -ForegroundColor Red
        Write-Host "           请确认：1) 主机已点击建房；2) 主机防火墙放行 UDP $GamePort 与 $probePort；3) 双方在同一局域网/虚拟局域网。" -ForegroundColor Yellow
        return $false
    } catch {
        Write-Host "[探测异常] $($_.Exception.Message)" -ForegroundColor Red
        return $false
    }
}

function Launch-Game([string[]]$ExtraArgs) {
    if (-not (Test-Path -LiteralPath (Join-Path $GameDir "winhttp.dll"))) {
        Write-Host "[提示] 尚未安装 Mod 加载器，正在自动执行 install.ps1..." -ForegroundColor Yellow
        & (Join-Path $ToolDir "scripts\install.ps1") -GameDir $GameDir
    }
    if (-not (Test-Path -LiteralPath $GameExe)) { throw "未找到游戏主程序: $GameExe" }
    Write-Host "[启动] $GameExe $($ExtraArgs -join ' ')" -ForegroundColor Green
    Start-Process -FilePath $GameExe -ArgumentList $ExtraArgs -WorkingDirectory $GameDir
}

while ($true) {
    $cfg = Load-Cfg
    Write-Host ""
    Write-Host "==========================================================" -ForegroundColor Cyan
    Write-Host "  Nomad Drive 双人联机 + 存档保护 启动器 (V1.0.0)" -ForegroundColor Cyan
    Write-Host "==========================================================" -ForegroundColor Cyan
    Write-Host ("  当前配置: 协议={0} | 端口={1} | Tick={2}Hz | 上限={3}人" -f $cfg.transport, $cfg.hostBindPort, $cfg.tickRate, $cfg.maxPlayers)
    Write-Host ("  目标主机: {0}:{1} | 存档沙盒={2}" -f $cfg.joinAddress, $cfg.joinPort, $(if ($cfg.useSaveSandbox) { "已开启 (原存档安全)" } else { "关闭" }))
    Show-LocalIPs
    Write-Host "----------------------------------------------------------"
    Write-Host "  [1] 主机启动 (Host - 自动建房，使用沙盒存档副本)"
    Write-Host "  [2] 客机启动 (Join - 输入 IP:端口 加入房间)"
    Write-Host "  [3] 手动模式启动 (进游戏按 F8 打开联机面板)"
    Write-Host "  [4] 修改网络参数 (端口 / 协议 KCP|Telepathy / TickRate / 密码)"
    Write-Host "  [5] 立即备份全部原始存档并做 SHA-256 校验"
    Write-Host "  [6] 恢复存档 (从已校验备份恢复)"
    Write-Host "  [7] 查看联机日志 (coop.log 最近 30 行)"
    Write-Host "  [8] 放行本机 Windows 防火墙端口 (需管理员权限)"
    Write-Host "  [9] 卸载 Mod (回滚为纯净游戏)"
    Write-Host "  [0] 退出"
    Write-Host "----------------------------------------------------------"
    $choice = Read-Host "请选择操作 [0-9]"

    switch ($choice) {
        "1" {
            $p = Read-Host "监听端口 (回车默认 $($cfg.hostBindPort))"
            if ($p -match '^\d+$') { $cfg.hostBindPort = [int]$p }
            $w = Read-Host "世界名称 (回车默认 $($cfg.worldName))"
            if ($w) { $cfg.worldName = $w }
            $cfg.mode = "host"
            Save-Cfg $cfg
            Launch-Game @("--coop-mode=host", "--coop-port=$($cfg.hostBindPort)", "--coop-transport=$($cfg.transport)", "--coop-tickrate=$($cfg.tickRate)", "--coop-max=$($cfg.maxPlayers)", "--coop-sandbox=$($cfg.useSaveSandbox)")
        }
        "2" {
            $addr = Read-Host "请输入主机 IP 或 IP:端口 (回车默认 $($cfg.joinAddress):$($cfg.joinPort))"
            if (-not $addr) { $addr = "$($cfg.joinAddress):$($cfg.joinPort)" }
            $h = $addr; $p = $cfg.joinPort
            if ($addr -match '^([^:]+):(\d+)$') { $h = $Matches[1]; $p = [int]$Matches[2] }
            $cfg.joinAddress = $h; $cfg.joinPort = $p; $cfg.mode = "join"
            Save-Cfg $cfg
            Write-Host "正在进行连接前握手探测..." -ForegroundColor Cyan
            $ok = Test-HostUdpProbe -TargetHost $h -GamePort $p -Password $cfg.roomPassword
            if (-not $ok) {
                $goAnyway = Read-Host "探测未通过，是否仍要启动游戏并尝试直连？(y/N)"
                if ($goAnyway -ne "y" -and $goAnyway -ne "Y") { continue }
            }
            Launch-Game @("--coop-mode=join", "--coop-ip=${h}:${p}", "--coop-transport=$($cfg.transport)", "--coop-sandbox=$($cfg.useSaveSandbox)")
        }
        "3" {
            $cfg.mode = "manual"
            Save-Cfg $cfg
            Launch-Game @("--coop-mode=manual", "--coop-sandbox=$($cfg.useSaveSandbox)")
        }
        "4" {
            $t = Read-Host "传输协议 KCP / Telepathy (当前 $($cfg.transport))"
            if ($t -in @("KCP", "Telepathy", "kcp", "telepathy")) { $cfg.transport = if ($t -ieq "telepathy") { "Telepathy" } else { "KCP" } }
            $p = Read-Host "默认端口 (当前 $($cfg.hostBindPort))"
            if ($p -match '^\d+$') { $cfg.hostBindPort = [int]$p; $cfg.joinPort = [int]$p }
            $tr = Read-Host "TickRate 15-60Hz (当前 $($cfg.tickRate))"
            if ($tr -match '^\d+$') { $cfg.tickRate = [int]$tr }
            $pwd = Read-Host "房间密码 (当前 '$($cfg.roomPassword)', 输入 - 清空)"
            if ($pwd -eq "-") { $cfg.roomPassword = "" } elseif ($pwd) { $cfg.roomPassword = $pwd }
            Save-Cfg $cfg
            Write-Host "[OK] 配置已保存。" -ForegroundColor Green
        }
        "5" {
            & (Join-Path $ToolDir "scripts\backup_saves.ps1")
        }
        "6" {
            & (Join-Path $ToolDir "scripts\restore_saves.ps1")
        }
        "7" {
            if (Test-Path -LiteralPath $LogPath) {
                Get-Content -LiteralPath $LogPath -Tail 30 -Encoding UTF8
            } else {
                Write-Host "暂无日志文件: $LogPath" -ForegroundColor Yellow
            }
        }
        "8" {
            $p1 = $cfg.hostBindPort; $p2 = $cfg.hostBindPort + 1
            Write-Host "准备放行 UDP/TCP 端口 $p1 与 UDP $p2 (需要管理员权限)..." -ForegroundColor Cyan
            try {
                netsh advfirewall firewall add rule name="NomadCoop Game UDP $p1" dir=in action=allow protocol=UDP localport=$p1
                netsh advfirewall firewall add rule name="NomadCoop Probe UDP $p2" dir=in action=allow protocol=UDP localport=$p2
                netsh advfirewall firewall add rule name="NomadCoop Game TCP $p1" dir=in action=allow protocol=TCP localport=$p1
                Write-Host "[OK] 防火墙规则已添加。" -ForegroundColor Green
            } catch {
                Write-Host "[提示] 请右键以管理员身份运行 NomadCoopLauncher.bat 后重试。" -ForegroundColor Yellow
            }
        }
        "9" {
            & (Join-Path $ToolDir "scripts\uninstall.ps1") -GameDir $GameDir
        }
        "0" { break }
    }
}
