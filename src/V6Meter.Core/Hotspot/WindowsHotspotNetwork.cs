using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using V6Meter.Core.Campus;
using V6Meter.Core.Interfaces;

namespace V6Meter.Core.Hotspot;

internal sealed class WindowsHotspotNetwork : IHotspotNetwork
{
    public bool Elevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    // Read the active Windows connection's settings afresh. Auto-detect alone does
    // not establish that a proxy exists. Do not run PAC scripts or contact the network.
    public bool HasSystemProxy()
    {
        if (!WinHttpGetIEProxyConfigForCurrentUser(out var config)) return false;
        try
        {
            return !string.IsNullOrWhiteSpace(Marshal.PtrToStringUni(config.Proxy))
                || !string.IsNullOrWhiteSpace(Marshal.PtrToStringUni(config.AutoConfigUrl));
        }
        finally
        {
            if (config.Proxy != 0) GlobalFree(config.Proxy);
            if (config.ProxyBypass != 0) GlobalFree(config.ProxyBypass);
            if (config.AutoConfigUrl != 0) GlobalFree(config.AutoConfigUrl);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProxyConfig
    {
        public int AutoDetect;
        public nint AutoConfigUrl, Proxy, ProxyBypass;
    }

    [DllImport("winhttp.dll")]
    private static extern bool WinHttpGetIEProxyConfigForCurrentUser(out ProxyConfig config);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);

    public IReadOnlySet<int> VirtualInterfaces() => InterfaceMapBuilder.Build().Interfaces
        .Where(i => i.Kind is InterfaceKind.Virtual or InterfaceKind.Tunnel4in6)
        .Select(i => i.Index).ToHashSet();

    public IReadOnlyList<HotspotLink> Links()
    {
        var map = InterfaceMapBuilder.Build();
        var result = new List<HotspotLink>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            try
            {
                var props = nic.GetIPProperties();
                if (props.GetIPv4Properties()?.Index is not int index) continue;
                var info = map.AddressedPhysical.FirstOrDefault(i => i.Index == index);
                if (info == null) continue;
                // Do not change routes based solely on a guess made while CIM was unavailable.
                if (map.Degraded && !info.IsHyperVExternal) continue;
                var gateways = props.GatewayAddresses.Select(g => g.Address).ToList();
                var gateway = gateways.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
                if (gateway == null) continue;
                bool v6 = gateways.Any(a => a.AddressFamily == AddressFamily.InterNetworkV6 && !a.Equals(IPAddress.IPv6Any));
                var addresses = props.UnicastAddresses.Select(a => a.Address).ToHashSet();
                if (!addresses.Any(a => a.AddressFamily == AddressFamily.InterNetwork)) continue;
                result.Add(new(nic.Id, index, nic.Name, gateway.ToString(), v6, addresses));
            }
            catch (NetworkInformationException) { } // e.g. a USB device just detached
        }
        return result;
    }

    public (int Index, string Name)? ConnectedAdapter(string id)
    {
        // The phone can be IPv6-only now, or have a new interface index after USB reconnect.
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
            n.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && n.OperationalStatus == OperationalStatus.Up);
        if (nic == null) return null;
        var props = nic.GetIPProperties();
        int index = nic.Supports(NetworkInterfaceComponent.IPv4)
            ? props.GetIPv4Properties().Index : props.GetIPv6Properties().Index;
        return (index, nic.Name);
    }

    public async Task<bool> IsCampusAsync(HotspotLink link, CancellationToken ct)
    {
        // Only read the campus gateways. This check never signs in.
        using var campus = new CampusNetwork(() => link.Index);
        return (await campus.CheckGatewaysAsync(ct).ConfigureAwait(false)).Count > 0;
    }

    private static void Check(int error)
    {
        if (error != 0) throw new Win32Exception(error);
    }

    private static ulong Luid(string id)
    {
        var guid = Guid.Parse(id);
        Check(ConvertInterfaceGuidToLuid(in guid, out ulong luid));
        return luid;
    }

    private static InterfaceRow ReadRow(string id, AddressFamily family)
    {
        var row = new InterfaceRow { Family = (ushort)family, Luid = Luid(id) };
        Check(GetIpInterfaceEntry(ref row));
        return row;
    }

    public Metric ReadMetric(string id, AddressFamily family)
    {
        var row = ReadRow(id, family);
        return new Metric(row.Metric, row.Automatic != 0);
    }

    public void WriteMetric(string id, AddressFamily family, Metric metric)
    {
        var row = ReadRow(id, family);
        if (family == AddressFamily.InterNetwork) row.SitePrefixLength = 0;
        row.Automatic = (byte)(metric.Automatic ? 1 : 0);
        row.Metric = metric.Value;
        Check(SetIpInterfaceEntry(ref row));
    }

    public int BestInterface(string destination)
    {
        var address = SockAddr.Parse(destination);
        Check(GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, in address, 0, out var route, out _));
        return route.Index;
    }

    private static RouteRow Build(CampusRoute route)
    {
        InitializeIpForwardEntry(out var row);
        row.Luid = Luid(route.Id);
        row.Prefix = SockAddr.Parse(route.Network);
        row.PrefixLength = 16;
        row.NextHop = SockAddr.Parse(route.Gateway);
        row.Metric = route.AppliedMetric ?? 1; // MIB_IPFORWARD_ROW2 uses an offset from the interface metric.
        row.Protocol = 3; // MIB_IPPROTO_NETMGMT
        return row;
    }

    public bool HasRoute(CampusRoute route)
    {
        var row = Build(route);
        int rc = GetIpForwardEntry2(ref row);
        if (rc is 1168 or 2) return false; // ERROR_NOT_FOUND / ERROR_FILE_NOT_FOUND
        Check(rc);
        // Preflight and legacy records only have a route key. New records also
        // preserve an administrator's replacement with a different metric or protocol.
        return route.AppliedMetric == null || (row.Metric == route.AppliedMetric && row.Protocol == 3);
    }

    public void AddRoute(CampusRoute route)
    {
        var row = Build(route);
        Check(CreateIpForwardEntry2(in row));
    }

    public void DeleteRoute(CampusRoute route)
    {
        var row = Build(route);
        int rc = DeleteIpForwardEntry2(in row);
        if (rc is not (1168 or 2)) Check(rc);
    }

    // Windows SDK netioapi.h, x64. Keep the entire native row when doing read/modify/write.
    [StructLayout(LayoutKind.Explicit, Size = 168)]
    private struct InterfaceRow
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(8)] public ulong Luid;
        [FieldOffset(44)] public byte Automatic;
        [FieldOffset(144)] public uint SitePrefixLength;
        [FieldOffset(148)] public uint Metric;
    }

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct SockAddr
    {
        [FieldOffset(0)] public ushort Family;
        public static SockAddr Parse(string literal)
        {
            var address = IPAddress.Parse(literal);
            var row = new SockAddr { Family = (ushort)address.AddressFamily };
            var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref row, 1));
            address.GetAddressBytes().CopyTo(bytes[(address.AddressFamily == AddressFamily.InterNetwork ? 4 : 8)..]);
            return row;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private struct RouteRow
    {
        [FieldOffset(0)] public ulong Luid;
        [FieldOffset(8)] public int Index;
        [FieldOffset(12)] public SockAddr Prefix;
        [FieldOffset(40)] public byte PrefixLength;
        [FieldOffset(44)] public SockAddr NextHop;
        [FieldOffset(84)] public uint Metric;
        [FieldOffset(88)] public uint Protocol;
    }

    private const string Lib = "iphlpapi.dll";
    [DllImport(Lib)] private static extern int ConvertInterfaceGuidToLuid(in Guid guid, out ulong luid);
    [DllImport(Lib)] private static extern int GetIpInterfaceEntry(ref InterfaceRow row);
    [DllImport(Lib)] private static extern int SetIpInterfaceEntry(ref InterfaceRow row);
    [DllImport(Lib)] private static extern int GetBestRoute2(IntPtr luid, uint index, IntPtr source,
        in SockAddr destination, uint flags, out RouteRow route, out SockAddr bestSource);
    [DllImport(Lib)] private static extern void InitializeIpForwardEntry(out RouteRow row);
    [DllImport(Lib)] private static extern int GetIpForwardEntry2(ref RouteRow row);
    [DllImport(Lib)] private static extern int CreateIpForwardEntry2(in RouteRow row);
    [DllImport(Lib)] private static extern int DeleteIpForwardEntry2(in RouteRow row);
}
