using System.Diagnostics;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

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
        string? V4Gateway, string? V6Gateway)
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
        public string TargetId { get; set; } = "";
        public string TargetName { get; set; } = "";
        public List<MetricSnapshot> Originals { get; set; } = new();
        public List<RouteRecord> Routes { get; set; } = new();
    }

    // ---------------------------------------------------------------- adapters

    /// <summary>当前可以参与分流的网卡（只读，供菜单/状态使用）。</summary>
    public List<AdapterLink> GetLinks(bool force = false)
    {
        if (!force && _cachedLinks != null && (DateTime.UtcNow - _cachedAt).TotalSeconds < 5)
            return _cachedLinks;

        var list = new List<AdapterLink>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (IsVirtual(nic)) continue;

            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }

            int index = TryIndex(props);
            if (index < 0) continue;
            if (!props.UnicastAddresses.Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork)) continue;

            var v4 = props.GatewayAddresses
                .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                .Select(g => g.Address.ToString()).FirstOrDefault();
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
                v4 != null, v6 != null, v4, v6));
        }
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

    /// <summary>
    /// 校园网网卡：优先“有 IPv6 网关的有线网卡”（校园有线在本场景），其次在排除目标网卡后
    /// 找 IPv6 网关/唯一候选，最后才看当前 IPv4 默认路由。这样即使上一次分流留下的 metric
    /// 还没还原，也能正确认出校园网，而不是把热点当校园网。
    /// </summary>
    private AdapterLink? FindCampus(List<AdapterLink> links, string? selectedId = null)
    {
        if (IsApplied)
        {
            var saved = links.FirstOrDefault(l => IdEquals(l.Id, _applied!.CampusId));
            if (saved != null) return saved;
        }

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

    /// <summary>可选为目标出口的网卡：有 IPv4 网关、且不是校园网网卡。</summary>
    public List<AdapterLink> GetCandidates(string? selectedId)
    {
        var links = GetLinks(force: true);
        var campus = FindCampus(links, selectedId);
        return links
            .Where(l => l.HasV4Gateway && (campus == null || l.Index != campus.Index))
            .ToList();
    }

    public (AdapterLink? Campus, AdapterLink? Target, string? Error) Resolve(string? selectedId)
    {
        if (!IsElevated)
            return (null, null, "需要以管理员身份运行 v6meter（完整模式）才能修改路由。");

        var links = GetLinks(force: true);
        var campus = FindCampus(links, selectedId);
        if (campus == null)
            return (null, null, "找不到校园网网卡（需要一块有网关的有线网卡）。");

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
            TargetId = target.Id, TargetName = target.Name,
        };
        try
        {
            var originals = new List<MetricSnapshot>();
            foreach ((int index, int family) in new[] { (campus.Index, AfInet), (campus.Index, AfInet6), (target.Index, AfInet), (target.Index, AfInet6) })
            {
                var m = ReadMetric(index, family);
                if (m != null) originals.Add(m);
            }
            state.Originals = originals;

            // 1) 校园网 IPv4 让位、IPv6 保持优先；目标网卡 IPv4 优先、IPv6 让位。
            WriteMetric(campus.Index, AfInet, 9000);
            WriteMetric(campus.Index, AfInet6, 10);
            WriteMetric(target.Index, AfInet, 5);
            WriteMetric(target.Index, AfInet6, 9000);

            // 2) 校园网段仍走校园网关（认证页/内网不受影响）。
            if (campus.V4Gateway != null)
            {
                foreach (var (network, mask) in CampusRoutes)
                {
                    var rec = AddRoute(network, mask, campus.V4Gateway, campus.Index);
                    if (rec != null) state.Routes.Add(rec);
                }
            }

            // 3) 校验默认路由确实切到了目标网卡；没切成功就回滚。
            if (GetActiveDefaultV4Index() != target.Index)
            {
                Rollback(state);
                error = "IPv4 默认路由没有切换成功（可能被其它策略/VPN 抢占）。";
                return false;
            }

            _applied = state;
            SaveState(state);
            LastError = null;
            AppliedChanged?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            Rollback(state);
            error = "切换失败：" + ex.Message;
            return false;
        }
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
                WriteMetric(m.InterfaceIndex, m.Family, m.Metric, m.Automatic);
            _applied = null;
            DeleteState();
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
        var state = LoadState();
        if (state == null) return;
        try
        {
            foreach (var r in state.Routes)
                if (r.Added) DeleteRoute(r.Network, r.Mask, r.NextHop, r.InterfaceIndex);
            foreach (var m in state.Originals)
                WriteMetric(m.InterfaceIndex, m.Family, m.Metric, m.Automatic);
        }
        catch { }
        DeleteState();
        _applied = null;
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
        var campus = FindCampus(links, selectedId);
        sb.AppendLine("网卡：");
        foreach (var l in links)
        {
            string role = campus != null && l.Index == campus.Index ? "校园网"
                : IdEquals(l.Id, selectedId) ? "已选目标"
                : l.HasV4Gateway ? "候选"
                : "忽略";
            sb.AppendLine($"  [{l.Index}] {l.Name} / {l.Description}  网关v4={(l.V4Gateway ?? "-")}  v6={(l.HasV6Gateway ? "有" : "无")}  {role}");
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

    private static bool WriteMetric(int ifIndex, int family, int metric, int? automatic = null)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                new ManagementScope(@"root\StandardCimv2"),
                new ObjectQuery($"SELECT InterfaceMetric, AutomaticMetric FROM MSFT_NetIPInterface WHERE InterfaceIndex = {ifIndex} AND AddressFamily = {family}"));
            foreach (ManagementObject mo in searcher.Get())
            {
                using (mo)
                {
                    mo["InterfaceMetric"] = (uint)metric;
                    mo["AutomaticMetric"] = (byte)(automatic ?? AutoDisabled);
                    mo.Put();
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static int? GetActiveDefaultV4Index()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                new ManagementScope(@"root\StandardCimv2"),
                new ObjectQuery("SELECT InterfaceIndex, RouteMetric, InterfaceMetric FROM MSFT_NetRoute WHERE AddressFamily = 2 AND DestinationPrefix = '0.0.0.0/0'"));
            int bestIndex = -1;
            long best = long.MaxValue;
            foreach (ManagementObject mo in searcher.Get())
                using (mo)
                {
                    long cost = Convert.ToInt64(mo["RouteMetric"] ?? 0) + Convert.ToInt64(mo["InterfaceMetric"] ?? 0);
                    int idx = Convert.ToInt32(mo["InterfaceIndex"] ?? 0);
                    if (cost < best) { best = cost; bestIndex = idx; }
                }
            return bestIndex >= 0 ? bestIndex : null;
        }
        catch { return null; }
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
        Metric2 = uint.MaxValue,
        Metric3 = uint.MaxValue,
        Metric4 = uint.MaxValue,
        Metric5 = uint.MaxValue,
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
