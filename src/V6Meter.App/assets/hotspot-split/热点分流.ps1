#requires -Version 5.1
<#
  热点分流器（Hotspot Split）
  ------------------------------------------------------------------
  目标：插着校园网网线的同时，如果检测到手机热点已连接，就自动把
  「IPv4 默认流量」切到手机热点；校园网只保留 IPv6（免费线）和
  校园网内网路由。热点断开后自动恢复原状。

  行为：
    - 检测到热点  -> apply：热点 IPv4 走默认、校园网 IPv4 提高 metric、
                     给校园网段加明细路由（认证/内网仍走校园网）、
                     可关闭热点网卡的 IPv6 防止抢校园 IPv6
    - 热点消失    -> restore：还原 metric、删除添加的路由、恢复 IPv6 绑定

  用法（需要管理员的部分会提示）：
    powershell -ExecutionPolicy Bypass -File 热点分流.ps1 -Action status    # 只看状态（不需要管理员）
    powershell -ExecutionPolicy Bypass -File 热点分流.ps1 -Action apply -DryRun  # 预览会做什么
    powershell -ExecutionPolicy Bypass -File 热点分流.ps1 -Action apply     # 手动切一次
    powershell -ExecutionPolicy Bypass -File 热点分流.ps1 -Action restore   # 手动还原
    powershell -ExecutionPolicy Bypass -File 热点分流.ps1 -Action watch     # 常驻监控（默认）

  配置文件：同目录 hotspot-split.config.json（首次运行自动生成）
#>

param(
    [ValidateSet('status', 'apply', 'restore', 'watch', 'once')]
    [string]$Action = 'watch',
    [switch]$DryRun,
    # 测试用：强制把指定网卡当作“手机热点”（只影响识别，不改变实际连接）
    [string]$SimulateHotspot = ''
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSCommandPath
$ConfigPath = Join-Path $Root 'hotspot-split.config.json'
$StatePath = Join-Path $Root 'state.json'
$LogDir = Join-Path $Root 'logs'
$LogPath = Join-Path $LogDir 'hotspot-split.log'
$script:Applied = $false

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null

# ------------------------------------------------------------------ 基础
function Write-Log([string]$msg) {
    $line = "{0}  {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $msg
    Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
}

function Write-Info([string]$msg, [string]$color = 'Gray') {
    Write-Host $msg -ForegroundColor $color
    Write-Log $msg
}

function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-DefaultConfig {
    [ordered]@{
        campus_adapter       = 'auto'
        hotspot_adapter      = 'auto'
        campus_cidrs         = @('172.18.0.0/16', '210.45.0.0/16')
        campus_v4_metric     = 9000
        hotspot_v4_metric    = 5
        campus_v6_metric     = 10
        disable_hotspot_ipv6 = $true
        poll_seconds         = 5
        campus_wifi_patterns = @('HFUT', 'hfut', 'EDU', 'eduroam')
        hotspot_hints        = @('RNDIS', 'Remote NDIS', 'USB', 'iPhone', 'Android', 'Tethering', '热点')
    }
}

function Save-JsonFile([string]$path, $obj) {
    $json = $obj | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText($path, $json, (New-Object System.Text.UTF8Encoding($false)))
}

function Read-Config {
    if (-not (Test-Path $ConfigPath)) {
        Save-JsonFile $ConfigPath (Get-DefaultConfig)
        Write-Host "已生成默认配置：$ConfigPath" -ForegroundColor DarkGray
    }
    try {
        $cfg = Get-Content -LiteralPath $ConfigPath -Raw | ConvertFrom-Json
    } catch {
        Write-Info ("配置文件损坏，使用默认配置：" + $_.Exception.Message) 'Yellow'
        $cfg = Get-DefaultConfig
    }
    return $cfg
}

function Save-State($state) { Save-JsonFile $StatePath $state }
function Read-State {
    if (Test-Path $StatePath) {
        try { return (Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json) } catch { }
    }
    return $null
}
function Remove-State { Remove-Item -LiteralPath $StatePath -ErrorAction SilentlyContinue }

# ------------------------------------------------------------------ 网卡识别
function Test-VirtualAdapter($a) {
    $text = "$($a.Name) $($a.InterfaceDescription)"
    $text -match 'Tailscale|Radmin|TAP|Hyper-?V|WSL|vEthernet|Bluetooth|VPN|Loopback|Virtual|VMware|VirtualBox|sing-box|Wintun|IPv6First|TUN'
}

function Get-WlanSsid {
    $out = netsh wlan show interfaces 2>$null
    if (-not $out) { return $null }
    $m = [regex]::Match(($out -join "`n"), '(?m)^\s+SSID\s+:\s*(.+)$')
    if ($m.Success) { return $m.Groups[1].Value.Trim() }
    return $null
}

function Get-CampusAdapter($cfg) {
    if ($cfg.campus_adapter -and $cfg.campus_adapter -ne 'auto') {
        return Get-NetAdapter -Name $cfg.campus_adapter -ErrorAction SilentlyContinue
    }
    # 优先：带 IPv6 默认路由的非虚拟网卡（校园网 IPv6 线；排除 TUN/VPN 等）
    $v6routes = Get-NetRoute -AddressFamily IPv6 -DestinationPrefix '::/0' -ErrorAction SilentlyContinue |
        Sort-Object RouteMetric
    foreach ($r in $v6routes) {
        $a = Get-NetAdapter -InterfaceIndex $r.InterfaceIndex -ErrorAction SilentlyContinue
        if (-not $a) { continue }
        if (Test-VirtualAdapter $a) { continue }
        return $a
    }
    # 回退：带 IPv4 默认路由、非虚拟、非无线的网卡
    $cands = Get-NetRoute -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
        Sort-Object RouteMetric
    foreach ($r in $cands) {
        $a = Get-NetAdapter -InterfaceIndex $r.InterfaceIndex -ErrorAction SilentlyContinue
        if (-not $a) { continue }
        if (Test-VirtualAdapter $a) { continue }
        if ($a.InterfaceDescription -match 'Wi-?Fi|Wireless|802\.11|WLAN') { continue }
        return $a
    }
    return $null
}

function Get-HotspotAdapter($cfg, $campus) {
    if ($SimulateHotspot) {
        return Get-NetAdapter -Name $SimulateHotspot -ErrorAction SilentlyContinue
    }
    if ($cfg.hotspot_adapter -and $cfg.hotspot_adapter -ne 'auto') {
        $a = Get-NetAdapter -Name $cfg.hotspot_adapter -ErrorAction SilentlyContinue
        if ($a -and $a.Status -eq 'Up') { return $a }
        return $null
    }
    $ssid = Get-WlanSsid
    $adapters = Get-NetAdapter -ErrorAction SilentlyContinue | Where-Object { $_.Status -eq 'Up' }
    foreach ($a in $adapters) {
        if ($campus -and $a.InterfaceIndex -eq $campus.InterfaceIndex) { continue }
        if (Test-VirtualAdapter $a) { continue }
        $def = Get-NetRoute -InterfaceIndex $a.InterfaceIndex -AddressFamily IPv4 `
                    -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $def) { continue }

        $isWlan = $a.InterfaceDescription -match 'Wi-?Fi|Wireless|802\.11|WLAN'
        if ($isWlan) {
            if (-not $ssid) { continue }
            $isCampusWifi = $false
            foreach ($p in $cfg.campus_wifi_patterns) {
                if ($ssid -match [regex]::Escape($p)) { $isCampusWifi = $true; break }
            }
            if ($isCampusWifi) { continue }
            return $a
        }
        # USB 共享 / RNDIS / 其他物理网卡
        $desc = $a.InterfaceDescription
        foreach ($h in $cfg.hotspot_hints) {
            if ($desc -match [regex]::Escape($h)) { return $a }
        }
        # 名字像 "以太网 2" 的 USB 网卡
        if ($a.Name -match '以太网\s*\d+') { return $a }
    }
    return $null
}

function Get-IfMetric([int]$ifIndex, [string]$family) {
    $x = Get-NetIPInterface -InterfaceIndex $ifIndex -AddressFamily $family -ErrorAction SilentlyContinue
    if ($x) { return @{ Metric = [int]$x.InterfaceMetric; Auto = [string]$x.AutomaticMetric } }
    return $null
}

function Get-CampusGateway([int]$ifIndex) {
    $r = Get-NetRoute -InterfaceIndex $ifIndex -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($r) { return $r.NextHop }
    return $null
}

function Show-Inventory($cfg, $campus, $hotspot) {
    Write-Host ''
    Write-Host '===== 网卡识别 =====' -ForegroundColor Cyan
    if ($campus) {
        $m4 = Get-IfMetric $campus.InterfaceIndex 'IPv4'
        $m6 = Get-IfMetric $campus.InterfaceIndex 'IPv6'
        $gw = Get-CampusGateway $campus.InterfaceIndex
        $m4v = if ($m4) { $m4.Metric } else { '?' }
        $m6v = if ($m6) { $m6.Metric } else { '?' }
        Write-Host ("  校园网：{0}（{1}）IPv4 metric={2} IPv6 metric={3} 网关={4}" -f `
            $campus.Name, $campus.InterfaceDescription, $m4v, $m6v, $gw)
    } else {
        Write-Host '  校园网：未识别到' -ForegroundColor Yellow
    }
    if ($hotspot) {
        $m4 = Get-IfMetric $hotspot.InterfaceIndex 'IPv4'
        $m4v = if ($m4) { $m4.Metric } else { '?' }
        Write-Host ("  手机热点：{0}（{1}）IPv4 metric={2}" -f `
            $hotspot.Name, $hotspot.InterfaceDescription, $m4v)
    } else {
        Write-Host '  手机热点：未连接' -ForegroundColor DarkGray
    }
    $state = Read-State
    Write-Host ("  当前分流状态：{0}" -f $(if ($state -and $state.applied) { '已应用（热点接管 IPv4）' } else { '未应用（校园网默认）' })) `
        -ForegroundColor $(if ($state -and $state.applied) { 'Green' } else { 'DarkGray' })
    Write-Host ''
}

# ------------------------------------------------------------------ 应用 / 还原
function Invoke-Apply($cfg, $campus, $hotspot, [bool]$dry) {
    if (-not $campus -or -not $hotspot) { throw '缺少校园网或热点网卡，无法分流。' }
    $campusGw = Get-CampusGateway $campus.InterfaceIndex
    if (-not $campusGw) { throw '读不到校园网 IPv4 网关。' }

    $campusM4 = Get-IfMetric $campus.InterfaceIndex 'IPv4'
    $campusM6 = Get-IfMetric $campus.InterfaceIndex 'IPv6'
    $hotM4 = Get-IfMetric $hotspot.InterfaceIndex 'IPv4'
    $hotV6 = Get-NetAdapterBinding -Name $hotspot.Name -ComponentID ms_tcpip6 -ErrorAction SilentlyContinue
    $v6WasEnabled = if ($hotV6) { [bool]$hotV6.Enabled } else { $false }

    Write-Host ''
    Write-Host '===== 将执行的分流操作 =====' -ForegroundColor Cyan
    Write-Host ("  1. 热点 {0}：IPv4 metric {1} -> {2}" -f $hotspot.Name, $hotM4.Metric, $cfg.hotspot_v4_metric)
    Write-Host ("  2. 校园网 {0}：IPv4 metric {1} -> {2}（IPv4 让位给热点）" -f $campus.Name, $campusM4.Metric, $cfg.campus_v4_metric)
    Write-Host ("  3. 校园网 IPv6 metric {0} -> {1}（IPv6 仍走免费校园线）" -f $campusM6.Metric, $cfg.campus_v6_metric)
    foreach ($cidr in $cfg.campus_cidrs) {
        Write-Host ("  4. 校园网段 {0} 走校园网关 {1}（认证/内网不受影响）" -f $cidr, $campusGw)
    }
    if ($cfg.disable_hotspot_ipv6) {
        Write-Host ("  5. 关闭热点网卡 {0} 的 IPv6（避免抢校园 IPv6）" -f $hotspot.Name)
    }
    Write-Host ''

    if ($dry) {
        Write-Host '（DryRun：以上操作未执行）' -ForegroundColor Yellow
        return
    }
    if (-not (Test-Admin)) { throw '需要管理员权限才能修改路由/网卡设置。请用 .bat 以管理员身份运行。' }

    $state = [ordered]@{
        applied = $true
        time    = (Get-Date).ToString('s')
        campus  = [ordered]@{
            name = $campus.Name; ifIndex = $campus.InterfaceIndex
            v4metric = $campusM4.Metric; v4auto = $campusM4.Auto
            v6metric = $campusM6.Metric; v6auto = $campusM6.Auto
        }
        hotspot = [ordered]@{
            name = $hotspot.Name; ifIndex = $hotspot.InterfaceIndex
            v4metric = $hotM4.Metric; v4auto = $hotM4.Auto
            v6binding = $v6WasEnabled
        }
        routes  = @()
    }

    try {
        if ($cfg.disable_hotspot_ipv6 -and $v6WasEnabled) {
            Disable-NetAdapterBinding -Name $hotspot.Name -ComponentID ms_tcpip6 -ErrorAction SilentlyContinue
        }
        Set-NetIPInterface -InterfaceIndex $hotspot.InterfaceIndex -AddressFamily IPv4 -InterfaceMetric ([int]$cfg.hotspot_v4_metric)
        Set-NetIPInterface -InterfaceIndex $campus.InterfaceIndex -AddressFamily IPv4 -InterfaceMetric ([int]$cfg.campus_v4_metric)
        if ($campusM6) {
            Set-NetIPInterface -InterfaceIndex $campus.InterfaceIndex -AddressFamily IPv6 -InterfaceMetric ([int]$cfg.campus_v6_metric)
        }
        foreach ($cidr in $cfg.campus_cidrs) {
            $existing = Get-NetRoute -DestinationPrefix $cidr -ErrorAction SilentlyContinue
            if ($existing) { continue }
            New-NetRoute -DestinationPrefix $cidr -InterfaceIndex $campus.InterfaceIndex `
                -NextHop $campusGw -RouteMetric 1 -ErrorAction SilentlyContinue | Out-Null
            $state.routes += [ordered]@{ prefix = $cidr; ifIndex = $campus.InterfaceIndex; nextHop = $campusGw }
        }
        Save-State $state
        $script:Applied = $true
        ipconfig /flushdns | Out-Null
        Write-Info '已应用热点分流：IPv4 -> 手机热点，IPv6 -> 校园网（免费线）。' 'Green'
    } catch {
        Write-Info ("应用失败，回滚：" + $_.Exception.Message) 'Red'
        Restore-Original $cfg
        throw
    }
}

function Restore-Original($cfg) {
    $state = Read-State
    if (-not $state -or -not $state.applied) {
        Write-Host '  当前没有需要还原的分流状态。' -ForegroundColor DarkGray
        return
    }
    if (-not (Test-Admin)) {
        Write-Host '  还原需要管理员权限。请用「热点分流-停止并恢复.bat」以管理员运行。' -ForegroundColor Yellow
        return
    }
    Write-Host '  正在还原网络设置...' -ForegroundColor Cyan
    foreach ($r in $state.routes) {
        Remove-NetRoute -DestinationPrefix $r.prefix -InterfaceIndex $r.ifIndex -NextHop $r.nextHop -Confirm:$false -ErrorAction SilentlyContinue
    }
    $campus = Get-NetAdapter -InterfaceIndex $state.campus.ifIndex -ErrorAction SilentlyContinue
    if ($campus) {
        Set-NetIPInterface -InterfaceIndex $campus.InterfaceIndex -AddressFamily IPv4 -InterfaceMetric ([int]$state.campus.v4metric) -ErrorAction SilentlyContinue
        if ($state.campus.v4auto -eq 'Enabled') {
            Set-NetIPInterface -InterfaceIndex $campus.InterfaceIndex -AddressFamily IPv4 -AutomaticMetric Enabled -ErrorAction SilentlyContinue
        }
        if ($state.campus.v6metric) {
            Set-NetIPInterface -InterfaceIndex $campus.InterfaceIndex -AddressFamily IPv6 -InterfaceMetric ([int]$state.campus.v6metric) -ErrorAction SilentlyContinue
            if ($state.campus.v6auto -eq 'Enabled') {
                Set-NetIPInterface -InterfaceIndex $campus.InterfaceIndex -AddressFamily IPv6 -AutomaticMetric Enabled -ErrorAction SilentlyContinue
            }
        }
    }
    $hotspot = Get-NetAdapter -InterfaceIndex $state.hotspot.ifIndex -ErrorAction SilentlyContinue
    if ($hotspot) {
        Set-NetIPInterface -InterfaceIndex $hotspot.InterfaceIndex -AddressFamily IPv4 -InterfaceMetric ([int]$state.hotspot.v4metric) -ErrorAction SilentlyContinue
        if ($state.hotspot.v4auto -eq 'Enabled') {
            Set-NetIPInterface -InterfaceIndex $hotspot.InterfaceIndex -AddressFamily IPv4 -AutomaticMetric Enabled -ErrorAction SilentlyContinue
        }
        if ($state.hotspot.v6binding) {
            Enable-NetAdapterBinding -Name $hotspot.Name -ComponentID ms_tcpip6 -ErrorAction SilentlyContinue
        }
    }
    Remove-State
    $script:Applied = $false
    ipconfig /flushdns | Out-Null
    Write-Info '已还原：默认流量回到校园网，热点网卡 IPv6 绑定恢复。' 'Green'
}

# ------------------------------------------------------------------ 主流程
$cfg = Read-Config

function Update-State {
    $campus = Get-CampusAdapter $cfg
    $hotspot = Get-HotspotAdapter $cfg $campus
    $state = Read-State
    $applied = [bool]($state -and $state.applied)
    return @{ campus = $campus; hotspot = $hotspot; applied = $applied }
}

switch ($Action) {
    'status' {
        $x = Update-State
        Show-Inventory $cfg $x.campus $x.hotspot
        if ($x.hotspot) {
            Write-Host '  检测到热点：下次 apply/watch 会把 IPv4 切到热点。' -ForegroundColor Green
        }
        exit 0
    }
    'apply' {
        $x = Update-State
        if ($x.applied) { Write-Host '  已经处于分流状态，无需重复应用。' -ForegroundColor DarkGray; exit 0 }
        Invoke-Apply $cfg $x.campus $x.hotspot $DryRun.IsPresent
        exit 0
    }
    'restore' {
        Restore-Original $cfg
        exit 0
    }
    'once' {
        $x = Update-State
        if ($x.hotspot -and -not $x.applied) { Invoke-Apply $cfg $x.campus $x.hotspot $DryRun.IsPresent }
        elseif (-not $x.hotspot -and $x.applied) { Restore-Original $cfg }
        else { Show-Inventory $cfg $x.campus $x.hotspot }
        exit 0
    }
    'watch' {
        if (-not $DryRun -and -not (Test-Admin)) {
            Write-Host '需要管理员权限。请双击「热点分流-开始监控.bat」运行。' -ForegroundColor Red
            exit 1
        }
        Write-Host ''
        Write-Host '===== 热点分流监控中（Ctrl+C 退出并还原） =====' -ForegroundColor Cyan
        Write-Host '  规则：检测到手机热点 -> IPv4 走热点；热点断开 -> 自动还原。' -ForegroundColor DarkGray
        Write-Host ''
        $lastState = ''
        try {
            while ($true) {
                try {
                    $x = Update-State
                    $desc = if ($x.hotspot) { "热点=$($x.hotspot.Name)" } else { '无热点' }
                    if ($desc -ne $lastState) {
                        Write-Info ("状态变化：{0}，校园网={1}，已分流={2}" -f $desc, $(if ($x.campus) { $x.campus.Name } else { '无' }), $x.applied) 'Cyan'
                        $lastState = $desc
                    }
                    if ($x.hotspot -and -not $x.applied) {
                        Invoke-Apply $cfg $x.campus $x.hotspot $DryRun.IsPresent
                    } elseif (-not $x.hotspot -and $x.applied) {
                        Restore-Original $cfg
                    }
                } catch {
                    Write-Info ("本次切换失败：" + $_.Exception.Message) 'Red'
                }
                Start-Sleep -Seconds ([int]$cfg.poll_seconds)
            }
        } finally {
            $state = Read-State
            if ($state -and $state.applied) {
                Write-Host ''
                Write-Info '监控退出，正在还原网络设置...' 'Yellow'
                Restore-Original $cfg
            }
        }
        exit 0
    }
}
