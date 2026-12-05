# 热点分流引擎（Hotspot Split）

v6meter 的「热点分流」功能依赖这个 PowerShell 脚本执行真正的网络切换。
它随发布被复制到 `v6meter.exe` 同目录的 `热点分流\` 文件夹。

## 行为

- 检测到手机热点（Wi-Fi 热点或 USB 共享）已连接时：
  - 把 IPv4 默认流量切到热点（`hotspot_v4_metric`），
  - 校园网 IPv4 metric 提高（`campus_v4_metric`），IPv6 保持优先（`campus_v6_metric`），
  - 给 `campus_cidrs` 加明细路由，校园认证页/内网仍走校园网，
  - 可选关闭热点网卡的 IPv6，避免抢校园免费 IPv6；
- 热点断开后自动还原 metric / 路由 / IPv6 绑定；
- v6meter 退出时会调用 `-Action restore` 还原。

## 手动使用（不经 v6meter）

```powershell
# 只看状态（不需要管理员）
powershell -ExecutionPolicy Bypass -File 热点分流.ps1 -Action status

# 预览会做哪些改动（不执行）
powershell -ExecutionPolicy Bypass -File 热点分流.ps1 -Action apply -DryRun

# 常驻监控（需要管理员）：热点出现自动切换，断开自动还原
powershell -ExecutionPolicy Bypass -File 热点分流.ps1 -Action watch

# 手动还原
powershell -ExecutionPolicy Bypass -File 热点分流.ps1 -Action restore
```

## 配置

首次运行会在脚本目录生成 `hotspot-split.config.json`（可参考 `config.example.json`）：

| 字段 | 说明 |
|---|---|
| `campus_adapter` | 校园网网卡名，`auto` = 自动识别（带 IPv6 默认路由、非虚拟网卡） |
| `hotspot_adapter` | 热点网卡名，`auto` = 自动识别（非校园 WiFi 的 WLAN / RNDIS / 以太网 2） |
| `campus_cidrs` | 需要保持走校园网的地址段（默认 172.18.0.0/16、210.45.0.0/16） |
| `campus_v4_metric` / `hotspot_v4_metric` | 分流时两块网卡的 IPv4 metric |
| `campus_v6_metric` | 校园网 IPv6 metric |
| `disable_hotspot_ipv6` | 是否关闭热点网卡 IPv6 |
| `poll_seconds` | 监控轮询间隔 |
| `campus_wifi_patterns` | 视为校园 WiFi 的 SSID 关键字（不当热点） |
| `hotspot_hints` | USB 共享网卡描述特征词 |

## 说明

- 改 metric / 路由 / 网卡绑定需要管理员权限。
- 脚本只在状态文件 `state.json`（`applied=true`）中记录“已分流”，
  v6meter 据此在分流期间不再把 IPv4 计入校园网计费。
- 与 TUN 类代理共存时已排除 TUN 虚拟网卡，不会误认。
