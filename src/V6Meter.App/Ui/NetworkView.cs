using V6Meter.Core.Aggregation;
using V6Meter.Core.Etw;
using V6Meter.Core.Formatting;
using V6Meter.Core.Hotspot;
using V6Meter.Core.Interfaces;

namespace V6Meter.App.Ui;

internal enum CampusState { Checking, Undetected, Detected }

internal sealed record NetworkView(string State, string IPv4, string IPv6, bool Campus, bool SplitActive,
    bool Multiple, long HotspotDown, long HotspotUp)
{
    public bool CanAlert { get; private init; }
    public bool VirtualExit { get; private init; }
    public bool PhysicalExit { get; private init; }
    public bool PortalVerified { get; private init; }
    public UsageScope Scope { get; private init; }
    public bool HasHotspotData => SplitActive || HotspotDown + HotspotUp > 0;
    public bool ShowHotspot => Multiple || HasHotspotData;
    public string HotspotText => HasHotspotData ? ByteFormat.Size(HotspotDown + HotspotUp) : "未区分";

    public static NetworkView Create(InterfaceMap map, PublicRoutes? routes, CampusState detection,
        Split? split, bool recovering, TrafficCounters total)
    {
        bool active = !recovering && split != null && routes?.Matches(split) == true;
        bool campus = detection == CampusState.Detected || active;
        bool multiple = split != null || routes?.Multiple(map) == true;
        int[] exits = routes == null ? [] : routes.V4.Indices.Concat(routes.V6.Indices).Distinct().ToArray();
        var kinds = exits.Select(i => map.Interfaces.FirstOrDefault(n => n.Index == i)?.Kind).ToArray();
        bool canAlert = detection == CampusState.Detected && !recovering && (active ||
            (!multiple && exits.Length > 0));
        var scope = canAlert ? new UsageScope(UsageNetwork.Campus, active ? split!.Campus.Index : 0)
            : !multiple && !recovering && detection == CampusState.Undetected && exits.Length > 0
                ? new UsageScope(UsageNetwork.Ordinary) : default;
        long down = total.Hotspot(NetDirection.Recv), up = total.Hotspot(NetDirection.Send);
        string state = recovering ? "分流恢复中"
            : routes == null ? "检查出口中"
            : active ? "热点分流中"
            : split != null ? "分流出口待确认"
            : routes.V4.Missing && routes.V6.Missing ? "无公网路由"
            : multiple ? "多网连接 · 未分流"
            : down + up > 0 ? "分流已停止"
            : campus ? "校园网"
            : detection == CampusState.Checking ? "检测网络中" : "普通网络";

        string ExitName(RouteSample sample)
        {
            if (sample.Missing) return "无路由";
            string Name(int index)
            {
                var adapter = map.Interfaces.FirstOrDefault(i => i.Index == index);
                return adapter == null ? $"网卡 #{index}" : adapter.Kind is InterfaceKind.Virtual or InterfaceKind.Tunnel4in6
                    ? $"{adapter.Name}（虚拟）" : adapter.Name;
            }
            var names = string.Join(" / ", sample.Indices.Select(Name));
            if (names.Length == 0) return "未知";
            return sample.First is null or 0 || sample.Second is null or 0 ? names + "（部分）" : names;
        }

        string v4 = routes == null ? "…" : ExitName(routes.V4);
        string v6 = routes == null ? "…" : ExitName(routes.V6);
        return new(state, active ? $"热点 · {v4}" : v4, active ? $"校园网 · {v6}" : v6,
            campus, active, multiple, down, up)
        {
            // A previous split may still match the route indices while the new network is being probed.
            CanAlert = canAlert,
            PortalVerified = detection == CampusState.Detected,
            Scope = scope,
            VirtualExit = kinds.Any(k => k is InterfaceKind.Virtual or InterfaceKind.Tunnel4in6),
            PhysicalExit = kinds.Length > 0 && kinds.All(k => k == InterfaceKind.Physical),
        };
    }
}
