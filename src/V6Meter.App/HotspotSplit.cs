using System.Diagnostics;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using V6Meter.Core.Campus;
using V6Meter.Core.Interfaces;

namespace V6Meter.App;

/// <summary>
/// 热点分流：把 IPv4 默认流量切到用户**显式选定**的第二出口（手机热点），
/// 校园网保留 IPv6。这里不猜 SSID、不猜地址段——第二出口由用户在托盘菜单里选择，
/// 选择结果按网卡 GUID 持久化；打印机之类没有 IPv4 网关的网卡不会进入候选列表。
/// 全部使用系统 API（CIM + iphlpapi），不启动常驻子进程、不轮询脚本文件。
/// </summary>
internal sealed class HotspotSplitService
{
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int AutoDisabled = 0;
    private const string RegKeyPath = @"Software\v6meter";
    private const string StateValueName = "HotspotSplitState";
    private const uint MibIprotoNetMgmt = 3;
    private const uint MibIprotoNetMgmt2 = 4;
    private const int ErrorObjectAlreadyExists = 5010;

    private static readonly (string Network, string Mask)[] CampusRoutes =
    {
        ("172.18.0.0", "255.255.0.0"),
        ("210.45.0.0", "255.255.0.0"),
    };

    private AppliedState? _applied;
    private List<AdapterLink>? _cachedLinks;
    private DateTime _cachedAt;

    /// <summary>分流是否正在生效（v6meter 据此不再把 IPv4 计入校园网计费）。</summary>
    public bool IsApplied => _applied != null;

    public string? LastError { get; private set; }

    /// <summary>分流状态变化时触发（已切到热点 / 已还原）。</summary>
    public event Action? AppliedChanged;

    public static bool IsElevated
    {
        get
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
    }

    public sealed record AdapterLink(
        string Id, string Name, string Description, int Index,
        bool IsWired, bool HasV4Gateway, bool HasV6Gateway,
        string? V4Gateway, string? V6Gateway, string? V4Address = null)
    {
        public string Display => $"{Name}（{Description}）";
    }

    private sealed record MetricSnapshot(int InterfaceIndex, int Family, int Metric, int Automatic);

    private sealed class RouteRecord
    {
        public string Network { get; set; } = "";
        public string Mask { get; set; } = "";
        public string NextHop { get; set; } = "";
        public int InterfaceIndex { get; set; }
        public bool Added { get; set; }
    }

    private sealed class AppliedState
    {
        public string CampusId { get; set; } = "";
        public string CampusName { get; set; } = "";
        public int CampusIndex { get; set; }
        public string? CampusV4 { get; set; }
        public string TargetId { get; set; } = "";
        public string TargetName { get; set; } = "";
        /// <summary>接管的是系统上已经存在的分流（例如旧版残留），还原时让 Windows 重算自动 metric。</summary>
        public bool Adopted { get; set; }
        public List<MetricSnapshot> Originals { get; set; } = new();
        public List<RouteRecord> Routes { get; set; } = new();
    }

    /// <summary>校园网网卡索引（仅分流生效期间有值，供核心计费分类使用）。</summary>
    public int? CampusIndex => _applied?.CampusIndex;
    /// <summary>校园网网卡的 IPv4 地址（给 CampusHttp 绑源地址用）。</summary>
    public string? CampusV4Address => _applied?.CampusV4;

    // ---------------------------------------------------------------- adapters

    private List<(string Name, string Description, string Reason)> _excluded = new();

    /// <summary>当前可以参与分流的网卡（只读，供菜单/状态使用）。</summary>
    public List<AdapterLink> GetLinks(bool force = false)
    {
        if (!force && _cachedLinks != null && (DateTime.UtcNow - _cachedAt).TotalSeconds < 5)
            return _cachedLinks;

        var excluded = new List<(string, string, string)>();
        var kinds = BuildInterfaceKinds();

        var list = new List<AdapterLink>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }

            int index = TryIndex(props);
            if (index < 0) continue;
            if (!props.UnicastAddresses.Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork)) continue;

            // 物理网卡判定：优先用 MSFT_NetAdapter 的 ConnectorPresent（与 Get-NetAdapter -Physical 同源）。
            bool kindKnown = kinds.TryGetValue(index, out var kind);
            if (kindKnown && kind is InterfaceKind.Virtual or InterfaceKind.Tunnel4in6 or InterfaceKind.Loopback)
            {
                excluded.Add((nic.Name, nic.Description, kind == InterfaceKind.Virtual ? "虚拟网卡" : "隧道/回环"));
                continue;
            }
            // 名称关键字只作为兜底：系统已明确判定为物理网卡时不要因为名字（如 "Hyper-V ..."）误杀。
            if (!kindKnown && IsVirtual(nic))
            {
                excluded.Add((nic.Name, nic.Description, "虚拟网卡（名称匹配）"));
                continue;
            }

            var v4 = props.GatewayAddresses
                .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                .Select(g => g.Address.ToString()).FirstOrDefault();
            var v4Addr = props.UnicastAddresses
                .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
            var v6 = props.GatewayAddresses
                .Where(g => g.Address.AddressFamily == AddressFamily.InterNetworkV6
                            && !g.Address.Equals(IPAddress.IPv6Any)
                            && !g.Address.Equals(IPAddress.IPv6None))
                .Select(g => g.Address.ToString()).FirstOrDefault();

            bool wired = nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                or NetworkInterfaceType.GigabitEthernet
                or NetworkInterfaceType.FastEthernetFx
                or NetworkInterfaceType.FastEthernetT;

            list.Add(new AdapterLink(nic.Id, nic.Name, nic.Description, index, wired,
                v4 != null, v6 != null, v4, v6, v4Addr));
        }
        _excluded = excluded;
        _cachedLinks = list;
        _cachedAt = DateTime.UtcNow;
        return list;
    }

    private static bool IsVirtual(NetworkInterface nic)
    {
        string text = (nic.Name + " " + nic.Description).ToLowerInvariant();
        string[] markers =
        {
            "tailscale", "radmin", "tap-", "tap windows", "hyper-v", "vethernet", "wsl",
            "bluetooth", "vpn", "loopback", "virtual", "vmware", "virtualbox",
            "wintun", "sing-box", "wireguard", "teredo", "6to4", "isatap",
        };
        return markers.Any(text.Contains);
    }

    private static int TryIndex(IPInterfaceProperties props)
    {
        try { return props.GetIPv4Properties()?.Index ?? props.GetIPv6Properties()?.Index ?? -1; }
        catch (NetworkInformationException) { return -1; }
    }

    private static Dictionary<int, InterfaceKind> BuildInterfaceKinds()
    {
        try
        {
            return InterfaceMapBuilder.Build().Interfaces
                .GroupBy(i => i.Index)
                .ToDictionary(g => g.Key, g => g.First().Kind);
        }
        catch
        {
            return new Dictionary<int, InterfaceKind>();
        }
    }

    private (int Index, DateTime At)? _campusProbe;

    /// <summary>
    /// 校园网网卡：先用“绑定各网卡源地址访问学校认证网关”实测，成功的那块就是校园网；
    /// 实测不可用时退回原有启发式（有线 + IPv6 网关 → 排除目标后唯一候选 → 当前默认路由）。
    /// </summary>
    private AdapterLink? FindCampus(List<AdapterLink> links, string? selectedId = null, bool allowProbe = false)
    {
        if (IsApplied)
        {
            var saved = links.FirstOrDefault(l => IdEquals(l.Id, _applied!.CampusId));
            if (saved != null) return saved;
        }

        var probed = ProbeCampusCached(links, selectedId, allowProbe);
        if (probed != null) return probed;

        var wiredV6 = links.FirstOrDefault(l => l.IsWired && l.HasV6Gateway && !IdEquals(l.Id, selectedId));
        if (wiredV6 != null) return wiredV6;

        if (!string.IsNullOrWhiteSpace(selectedId))
        {
            var others = links.Where(l => !IdEquals(l.Id, selectedId)).ToList();
            var otherV6 = others.FirstOrDefault(l => l.HasV6Gateway);
            if (otherV6 != null) return otherV6;
            if (others.Count == 1) return others[0];
        }

        int? defaultIndex = GetActiveDefaultV4Index();
        if (defaultIndex is { } di)
        {
            var byDefault = links.FirstOrDefault(l => l.Index == di && !IdEquals(l.Id, selectedId));
            if (byDefault != null) return byDefault;
        }
        return links.FirstOrDefault(l => l.IsWired && !IdEquals(l.Id, selectedId))
               ?? links.FirstOrDefault(l => l.HasV6Gateway && !IdEquals(l.Id, selectedId));
    }

    /// <summary>后台刷新校园网探测结果（菜单打开时调用，避免 UI 线程等待）。</summary>
    public void RefreshCampusProbe()
    {
        var links = GetLinks(force: true);
        _campusProbe = null;
        ProbeCampusCached(links, null, allowProbe: true);
    }

    private AdapterLink? ProbeCampusCached(List<AdapterLink> links, string? selectedId, bool allowProbe)
    {
        var now = DateTime.UtcNow;
        if (_campusProbe is { } cached && (now - cached.At).TotalSeconds < 60)
        {
            var hit = links.FirstOrDefault(l => l.Index == cached.Index && !IdEquals(l.Id, selectedId));
            if (hit != null) return hit;
        }
        if (!allowProbe) return null;

        foreach (var l in links
                     .Where(l => l.V4Address != null && !IdEquals(l.Id, selectedId))
                     .OrderByDescending(l => l.IsWired))
        {
            if (!ProbeCampusPortal(l)) continue;
            _campusProbe = (l.Index, now);
            Log($"campus probed: {l.Name}({l.Index}) {l.V4Address}");
            return l;
        }
        return null;
    }

    /// <summary>把 TCP 连接绑定到该网卡的 IPv4 源地址，再连学校认证网关；能连上才算校园网。</summary>
    private static bool ProbeCampusPortal(AdapterLink link, int timeoutMs = 600)
    {
        if (link.V4Address == null) return false;
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Parse(link.V4Address), 0));
            var task = socket.ConnectAsync(new IPEndPoint(IPAddress.Parse(CampusPortal.Gateways[0]), 80));
            if (!task.Wait(timeoutMs)) return false;
            return socket.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>菜单用：只用缓存的网卡列表，不触发 WMI/探测，保证右键菜单不卡。</summary>
    public List<AdapterLink> GetCandidatesCached(string? selectedId)
    {
        var links = _cachedLinks;
        if (links == null) return new List<AdapterLink>();
        var campus = FindCampus(links, selectedId, allowProbe: false);
        return links
            .Where(l => l.HasV4Gateway && (campus == null || l.Index != campus.Index))
            .ToList();
    }

    /// <summary>菜单用：只用缓存判断状态，不做网络探测。</summary>
    public string DescribeFast(string? selectedId, bool enabled)
    {
        if (!IsElevated) return "需要以管理员身份运行（完整模式）";
        if (IsApplied) return $"已分流：IPv4 → {_applied!.TargetName}，IPv6 → {_applied.CampusName}";
        if (!enabled) return "未开启（IPv4 走校园网）";
        var links = _cachedLinks;
        if (links == null) return "正在检测网卡…";
        var campus = FindCampus(links, selectedId, allowProbe: false);
        if (campus == null) return "正在识别校园网…";
        if (string.IsNullOrWhiteSpace(selectedId)) return "还没有选择手机热点网卡";
        var target = links.FirstOrDefault(l => IdEquals(l.Id, selectedId));
        if (target == null) return "选中的手机热点当前未连接";
        if (target.Index == campus.Index) return "选中的是校园网网卡，请改选手机热点";
        if (!target.HasV4Gateway) return "选中的网卡没有 IPv4 网关";
        return "已开启，等待目标网卡连接";
    }

    /// <summary>可选为目标出口的网卡：有 IPv4 网关、且不是校园网网卡。</summary>
    public List<AdapterLink> GetCandidates(string? selectedId)
    {
        var links = GetLinks(force: false);
        var campus = FindCampus(links, selectedId, allowProbe: false);
        return links
            .Where(l => l.HasV4Gateway && (campus == null || l.Index != campus.Index))
            .ToList();
    }

    public (AdapterLink? Campus, AdapterLink? Target, string? Error) Resolve(string? selectedId)
    {
        if (!IsElevated)
            return (null, null, "需要以管理员身份运行 v6meter（完整模式）才能修改路由。");

        var links = GetLinks(force: true);
        var campus = FindCampus(links, selectedId, allowProbe: true);
        if (campus == null)
            return (null, null, "找不到校园网网卡（认证网关不可达，且没有可用的有线 IPv6 网卡）。");

        if (string.IsNullOrWhiteSpace(selectedId))
            return (campus, null, "还没有选择手机热点网卡：托盘菜单 → 热点分流 → 目标网卡。");

        var target = links.FirstOrDefault(l => IdEquals(l.Id, selectedId));
        if (target == null)
            return (campus, null, "选中的手机热点当前没有连接。");
        if (target.Index == campus.Index)
            return (campus, null, "选中的网卡就是校园网网卡，请改选手机热点。");
        if (!target.HasV4Gateway)
            return (campus, null, "选中的网卡没有 IPv4 网关，可能不是联网出口。");

        return (campus, target, null);
    }

    private static bool IdEquals(string? a, string? b) =>
        a != null && b != null && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- apply / restore

    /// <summary>按当前开关与选择决定是否切换。返回 true 表示状态发生了变化。</summary>
    public bool Evaluate(bool enabled, string? selectedId, out string? message)
    {
        message = null;
        try
        {
            if (!IsElevated)
            {
                if (IsApplied) Restore(out _);
                message = "需要以管理员身份运行 v6meter（完整模式）。";
                return false;
            }

            if (!enabled)
            {
                if (!IsApplied) return false;
                Restore(out message);
                return true;
            }

            if (IsApplied)
            {
                // 目标或校园网掉线就自动还原；网卡换了也重建。
                var links = GetLinks(force: true);
                var target = links.FirstOrDefault(l => IdEquals(l.Id, _applied!.TargetId));
                var campus = links.FirstOrDefault(l => IdEquals(l.Id, _applied!.CampusId));
                if (target == null || !target.HasV4Gateway || campus == null)
                {
                    Restore(out message);
                    return true;
                }
                return false;
            }

            var (campusLink, targetLink, error) = Resolve(selectedId);
            if (error != null)
            {
                message = error;
                return false;
            }
            if (targetLink == null || campusLink == null)
            {
                message = "找不到可用的第二出口。";
                return false;
            }
            if (!ApplyState(campusLink, targetLink, out error))
            {
                message = error;
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            LastError = ex.Message;
            return false;
        }
    }

    private bool ApplyState(AdapterLink campus, AdapterLink target, out string? error)
    {
        error = null;
        var state = new AppliedState
        {
            CampusId = campus.Id, CampusName = campus.Name,
            CampusIndex = campus.Index, CampusV4 = campus.V4Address,
            TargetId = target.Id, TargetName = target.Name,
        };
        try
        {
            // 只记录/修改校园网网卡：热点网卡的 metric 完全不动，这样即使还原失败，
            // 拔掉热点后单用校园网也照常能上网。
            var originals = new List<MetricSnapshot>();
            foreach (int family in new[] { AfInet, AfInet6 })
            {
                var m = ReadMetric(campus.Index, family);
                if (m != null) originals.Add(m);
            }
            state.Originals = originals;

            // 系统已经走目标网卡（旧版/手动留下的分流）：直接接管，不再重复改 metric，
            // 让计费抑制立刻生效；还原时改回自动 metric，交给 Windows 重算。
            if (GetActiveDefaultV4Index() == target.Index)
            {
                state.Adopted = true;
                _applied = state;
                SaveState(state);
                LastError = null;
                Log($"adopt existing split: target={target.Name}({target.Index})");
                AppliedChanged?.Invoke();
                return true;
            }

            // 1) 只抬高校园网 IPv4 metric（500 足够让热点胜出），IPv6 保持优先；热点网卡不动。
            bool campusV4 = WriteMetric(campus.Index, AfInet, 500, 0);
            bool campusV6 = WriteMetric(campus.Index, AfInet6, 10, 0);

            // 2) 校园网段仍走校园网关（认证页/内网不受影响）。
            if (campus.V4Gateway != null)
            {
                foreach (var (network, mask) in CampusRoutes)
                {
                    var rec = AddRoute(network, mask, campus.V4Gateway, campus.Index);
                    if (rec != null) state.Routes.Add(rec);
                }
            }

            // 3) 路由表刷新有延迟，重试几次；仍不成功就回滚并给出可诊断的信息。
            if (!WaitForDefaultRoute(target.Index, out int? current))
            {
                var campusMetric = ReadMetric(campus.Index, AfInet);
                string detail = $"目标网卡 {target.Index}，当前默认 {current?.ToString() ?? "未知"}；" +
                                $"校园 v4={campusMetric?.Metric}/{campusMetric?.Automatic}；" +
                                $"写入 campusV4={campusV4} campusV6={campusV6}；{_metricError}";
                Rollback(state);
                Log("apply failed: " + detail);
                error = "IPv4 默认路由没有切换成功（" + detail + "）。" +
                        $"如果当前默认接口 {current?.ToString() ?? "?"} 是 VPN/TUN 虚拟网卡，请先关闭它的全局模式再试。";
                return false;
            }

            _applied = state;
            SaveState(state);
            LastError = null;
            Log($"apply ok: campus={campus.Name}({campus.Index}) target={target.Name}({target.Index})");
            AppliedChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            Rollback(state);
            Log("apply exception: " + ex);
            error = "切换失败：" + ex.Message;
            return false;
        }
    }

    private static bool WaitForDefaultRoute(int targetIndex, out int? current)
    {
        current = null;
        for (int i = 0; i < 8; i++)
        {
            current = GetActiveDefaultV4Index();
            if (current == targetIndex) return true;
            System.Threading.Thread.Sleep(300);
        }
        return false;
    }

    private void Rollback(AppliedState state)
    {
        foreach (var r in state.Routes)
            if (r.Added) DeleteRoute(r.Network, r.Mask, r.NextHop, r.InterfaceIndex);
        foreach (var m in state.Originals)
            WriteMetric(m.InterfaceIndex, m.Family, m.Metric, m.Automatic);
        _applied = null;
        DeleteState();
    }

    /// <summary>还原网络设置。返回 true 表示确实做了还原。</summary>
    public bool Restore(out string? message)
    {
        message = null;
        var state = _applied ?? LoadState();
        if (state == null) return false;
        try
        {
            foreach (var r in state.Routes)
                if (r.Added) DeleteRoute(r.Network, r.Mask, r.NextHop, r.InterfaceIndex);
            foreach (var m in state.Originals)
            {
                // 接管来的分流不知道原始 metric，直接把自动 metric 打开让 Windows 重算。
                WriteMetric(m.InterfaceIndex, m.Family, m.Metric, state.Adopted ? 1 : m.Automatic);
            }
            _applied = null;
            DeleteState();
            Log("restored");
            AppliedChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            message = "还原失败：" + ex.Message;
            LastError = message;
            return false;
        }
    }

    /// <summary>v6meter 上次被强制结束时可能留下了改过的 metric/路由，启动时先还原。</summary>
    public void RecoverStaleState()
    {
        // 普通模式没有权限改 metric：此时绝不能删备份，否则下次管理员启动也还原不了。
        if (!IsElevated)
        {
            Log("skip stale recovery: not elevated");
            return;
        }
        var state = LoadState();
        if (state == null) return;
        bool ok = true;
        try
        {
            foreach (var r in state.Routes)
                if (r.Added) DeleteRoute(r.Network, r.Mask, r.NextHop, r.InterfaceIndex);
            foreach (var m in state.Originals)
                ok &= WriteMetric(m.InterfaceIndex, m.Family, m.Metric, m.Automatic);
        }
        catch (Exception ex)
        {
            ok = false;
            Log("stale recovery failed: " + ex.Message);
        }
        if (ok)
        {
            DeleteState();
            _applied = null;
        }
        else
        {
            Log("stale recovery incomplete; keeping state for the next elevated run");
        }
    }

    public string Describe(string? selectedId, bool enabled)
    {
        if (!IsElevated) return "需要以管理员身份运行（完整模式）";
        if (IsApplied) return $"已分流：IPv4 → {_applied!.TargetName}，IPv6 → {_applied.CampusName}";
        if (!enabled) return "未开启（IPv4 走校园网）";
        var (_, _, error) = Resolve(selectedId);
        return error ?? "已开启，等待目标网卡连接";
    }

    public string DescribeLinks(string? selectedId)
    {
        var sb = new StringBuilder();
        var links = GetLinks(force: true);
        var campus = FindCampus(links, selectedId, allowProbe: true);
        sb.AppendLine("网卡：");
        foreach (var l in links)
        {
            string role = campus != null && l.Index == campus.Index ? "校园网"
                : IdEquals(l.Id, selectedId) ? "已选目标"
                : l.HasV4Gateway ? "候选"
                : "忽略";
            sb.AppendLine($"  [{l.Index}] {l.Name} / {l.Description}  网关v4={(l.V4Gateway ?? "-")}  v6={(l.HasV6Gateway ? "有" : "无")}  {role}");
        }
        if (_excluded.Count > 0)
        {
            sb.AppendLine("已排除：");
            foreach (var e in _excluded)
                sb.AppendLine($"  - {e.Name} / {e.Description}：{e.Reason}");
        }
        sb.AppendLine($"分流状态：{Describe(selectedId, true)}");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- CIM: interface metrics / default route

    private static MetricSnapshot? ReadMetric(int ifIndex, int family)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                new ManagementScope(@"root\StandardCimv2"),
                new ObjectQuery($"SELECT InterfaceIndex, AddressFamily, InterfaceMetric, AutomaticMetric FROM MSFT_NetIPInterface WHERE InterfaceIndex = {ifIndex} AND AddressFamily = {family}"));
            foreach (ManagementObject mo in searcher.Get())
                using (mo)
                    return new MetricSnapshot(ifIndex, family,
                        Convert.ToInt32(mo["InterfaceMetric"] ?? 0),
                        Convert.ToInt32(mo["AutomaticMetric"] ?? 0));
        }
        catch { }
        return null;
    }

    private static string _metricError = "";

    private static bool MetricMatches(MetricSnapshot? s, int metric, int wantAuto) =>
        s != null && (wantAuto == 1 ? s.Automatic == 1 : s.Metric == metric && s.Automatic == 0);

    private static bool WriteMetric(int ifIndex, int family, int metric, int? automatic = null)
    {
        _metricError = "";
        int wantAuto = automatic ?? AutoDisabled;
        string iface = family == AfInet ? "ipv4" : "ipv6";
        string metricArg = wantAuto == 1 ? "metric=automatic" : $"metric={metric}";
        try
        {
            var psi = new ProcessStartInfo("netsh", $"interface {iface} set interface {ifIndex} {metricArg}")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(8000);
            string output = p == null ? "" : (p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()).Trim();
            var after = ReadMetric(ifIndex, family);
            if (MetricMatches(after, metric, wantAuto))
                return true;
            _metricError = $"netsh {iface} 后读回 {after?.Metric}/{after?.Automatic}，期望 {metric}/{wantAuto}" +
                           (output.Length > 0 ? "；" + output : "");
        }
        catch (Exception ex)
        {
            _metricError = "netsh: " + ex.Message;
        }
        return false;
    }
    private static int? GetActiveDefaultV4Index()
    {
        try
        {
            // 不在 WQL 里过滤 DestinationPrefix，避免不同系统上的查询差异；取回后在代码里筛。
            using var searcher = new ManagementObjectSearcher(
                new ManagementScope(@"root\StandardCimv2"),
                new ObjectQuery("SELECT InterfaceIndex, AddressFamily, DestinationPrefix, RouteMetric, InterfaceMetric FROM MSFT_NetRoute"));
            int bestIndex = -1;
            long best = long.MaxValue;
            foreach (ManagementObject mo in searcher.Get())
                using (mo)
                {
                    if (Convert.ToInt32(mo["AddressFamily"] ?? 0) != AfInet) continue;
                    if (!string.Equals(Convert.ToString(mo["DestinationPrefix"]), "0.0.0.0/0", StringComparison.Ordinal)) continue;
                    long cost = Convert.ToInt64(mo["RouteMetric"] ?? 0) + Convert.ToInt64(mo["InterfaceMetric"] ?? 0);
                    int idx = Convert.ToInt32(mo["InterfaceIndex"] ?? 0);
                    if (cost < best) { best = cost; bestIndex = idx; }
                }
            return bestIndex >= 0 ? bestIndex : null;
        }
        catch (Exception ex)
        {
            Log("default route query failed: " + ex.Message);
            return null;
        }
    }

    private static void Log(string message)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "v6meter-hotspot.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\r\n", Encoding.UTF8);
        }
        catch { }
    }
    // ---------------------------------------------------------------- routes

    private RouteRecord? AddRoute(string network, string mask, string nextHop, int ifIndex)
    {
        var row = BuildRow(network, mask, nextHop, ifIndex);
        int rc = CreateIpForwardEntry(ref row);
        if (rc == 0)
            return new RouteRecord { Network = network, Mask = mask, NextHop = nextHop, InterfaceIndex = ifIndex, Added = true };
        if (rc == ErrorObjectAlreadyExists)
            return new RouteRecord { Network = network, Mask = mask, NextHop = nextHop, InterfaceIndex = ifIndex, Added = false };
        return null;
    }

    private void DeleteRoute(string network, string mask, string nextHop, int ifIndex)
    {
        var row = BuildRow(network, mask, nextHop, ifIndex);
        DeleteIpForwardEntry(ref row);
    }

    private static MibIpForwardRow BuildRow(string network, string mask, string nextHop, int ifIndex) => new()
    {
        Destination = ToUInt32(network),
        Mask = ToUInt32(mask),
        Policy = 0,
        NextHop = ToUInt32(nextHop),
        InterfaceIndex = (uint)ifIndex,
        Type = 4,          // MIB_IPROUTE_TYPE_INDIRECT
        Proto = 3,         // MIB_IPPROTO_NETMGMT
        Age = 0,
        NextHopAs = 0,
        Metric1 = 1,
        Metric2 = 0,
        Metric3 = 0,
        Metric4 = 0,
        Metric5 = 0,
    };

    private static uint ToUInt32(string ip) =>
        BitConverter.ToUInt32(IPAddress.Parse(ip).GetAddressBytes(), 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpForwardRow
    {
        public uint Destination;
        public uint Mask;
        public uint Policy;
        public uint NextHop;
        public uint InterfaceIndex;
        public uint Type;
        public uint Proto;
        public uint Age;
        public uint NextHopAs;
        public uint Metric1;
        public uint Metric2;
        public uint Metric3;
        public uint Metric4;
        public uint Metric5;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int CreateIpForwardEntry(ref MibIpForwardRow row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int DeleteIpForwardEntry(ref MibIpForwardRow row);

    // ---------------------------------------------------------------- persistence

    private static void SaveState(AppliedState state)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegKeyPath, writable: true);
            key?.SetValue(StateValueName, JsonSerializer.Serialize(state), RegistryValueKind.String);
        }
        catch { }
    }

    private static AppliedState? LoadState()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegKeyPath);
            if (key?.GetValue(StateValueName) is not string json) return null;
            return JsonSerializer.Deserialize<AppliedState>(json);
        }
        catch { return null; }
    }

    private static void DeleteState()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegKeyPath, writable: true);
            key?.DeleteValue(StateValueName, throwOnMissingValue: false);
        }
        catch { }
    }

    // ---------------------------------------------------------------- CLI (smoke test)

    public static int RunCli(string action)
    {
        var svc = new HotspotSplitService();
        string result;
        switch ((action ?? "status").ToLowerInvariant())
        {
            case "start":
            {
                svc.RecoverStaleState();
                bool ok = svc.Evaluate(true, AppSettings.HotspotAdapterId, out string? message);
                result = svc.IsApplied ? "OK: 已应用热点分流" : ("失败：" + (message ?? svc.LastError ?? "未知原因"));
                break;
            }
            case "stop":
            {
                svc.RecoverStaleState();
                bool ok = svc.Restore(out string? message);
                result = ok ? "OK: 已停止并还原" : ("没有需要还原的分流状态" + (message != null ? "：" + message : ""));
                break;
            }
            case "diag":
            {
                svc.RecoverStaleState();
                var sb = new StringBuilder(svc.DescribeLinks(AppSettings.HotspotAdapterId));
                var links = svc.GetLinks(force: true);
                foreach (var l in links)
                {
                    MetricSnapshot? v4 = ReadMetric(l.Index, AfInet);
                    MetricSnapshot? v6 = ReadMetric(l.Index, AfInet6);
                    sb.AppendLine($"[{l.Index}] {l.Name}: v4={v4?.Metric}/{v4?.Automatic} v6={v6?.Metric}/{v6?.Automatic}");
                }
                sb.AppendLine("默认 IPv4 网卡：" + (GetActiveDefaultV4Index()?.ToString() ?? "未知"));
                var campus = svc.FindCampus(links, AppSettings.HotspotAdapterId);
                if (campus != null)
                {
                    var m = ReadMetric(campus.Index, AfInet);
                    if (m != null)
                    {
                        int probe = m.Metric == 9000 ? 8999 : m.Metric + 1;
                        bool w1 = WriteMetric(campus.Index, AfInet, probe, 0);
                        string err1 = _metricError;
                        var r1 = ReadMetric(campus.Index, AfInet);
                        bool w2 = WriteMetric(campus.Index, AfInet, m.Metric, m.Automatic);
                        sb.AppendLine($"写测试：{m.Metric} → {probe} {(w1 ? "OK" : "失败")}（读回 {r1?.Metric}），还原 {(w2 ? "OK" : "失败")}；{err1}");
                    }
                }
                sb.AppendLine("管理员：" + (IsElevated ? "是" : "否"));
                result = sb.ToString();
                break;
            }
            case "repair":
            {
                svc.RecoverStaleState();
                var links = svc.GetLinks(force: true);
                int n = 0;
                foreach (var l in links)
                    foreach (int family in new[] { AfInet, AfInet6 })
                    {
                        var m = ReadMetric(l.Index, family);
                        if (m != null && WriteMetric(l.Index, family, m.Metric, 1)) n++;
                    }
                result = $"OK: 已把 {n} 项网卡 metric 恢复为自动（让 Windows 重新选择默认路由）";
                break;
            }
            default:
            {
                svc.RecoverStaleState();
                result = svc.DescribeLinks(AppSettings.HotspotAdapterId) +
                         $"\n选择：{(string.IsNullOrEmpty(AppSettings.HotspotAdapterId) ? "（未选择）" : AppSettings.HotspotAdapterId)}" +
                         $"\n开关：{(AppSettings.HotspotSplitEnabled ? "开" : "关")}";
                break;
            }
        }

        try
        {
            string log = Path.Combine(Path.GetTempPath(), "v6meter-hotspot-split.log");
            File.WriteAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] action={action}\r\n{result}\r\n", Encoding.UTF8);
        }
        catch { }

        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine(result);
        return result.StartsWith("失败") || result.StartsWith("没有需要") ? 2 : 0;
    }
}
