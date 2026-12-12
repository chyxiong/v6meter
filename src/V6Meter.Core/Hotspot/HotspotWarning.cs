using System.ComponentModel;

namespace V6Meter.Core.Hotspot;

/// <summary>Read-only check of the paths Windows would use for new public connections.</summary>
internal sealed record HotspotWarning(string Title, string Message)
{
    public static HotspotWarning? Check(IHotspotNetwork net, string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return null;
        bool incomplete = false;
        try
        {
            if (net.ConnectedAdapter(targetId) is not { } target) return null;

            var exits = new HashSet<int>();
            bool ViaTarget(string destination)
            {
                try
                {
                    int index = net.BestInterface(destination);
                    exits.Add(index);
                    return index == target.Index;
                }
                // A missing route is normal on single-stack networks.
                catch (Win32Exception ex) when (ex.NativeErrorCode is 1168 or 1231) { return false; }
                catch (Exception) { incomplete = true; return false; }
            }

            bool v4 = HotspotController.PublicV4.Any(ViaTarget);
            bool v6 = HotspotController.PublicV6.Any(ViaTarget);
            if (v4 || v6)
            {
                string families = v4 && v6 ? "IPv4 和 IPv6" : v4 ? "IPv4" : "IPv6";
                return new("分流已停止，仍可能消耗手机流量",
                    $"部分公网 {families} 连接仍会走「{target.Name}」。如需停止使用手机流量，请断开热点或 USB 共享。");
            }
            if (exits.Count > 0 && net.VirtualInterfaces().Overlaps(exits))
                return new("分流已停止，未能确认网络出口",
                    $"部分公网连接经过虚拟网卡，无法确认是否仍走「{target.Name}」。如需停止使用手机流量，请断开热点或 USB 共享。");
            if (!incomplete) return null;
        }
        catch (Exception)
        {
            // An adapter can disappear during enumeration. Never turn this into a restore failure.
        }

        return new("分流已停止，未能确认网络出口",
            "无法确认是否仍会使用手机流量。请检查网络连接，或断开热点和 USB 共享。");
    }
}
