using System.ComponentModel;
using V6Meter.Core.Hotspot;

namespace V6Meter.Core.Interfaces;

// A missing route is normal for a single-stack link. A failed lookup is inconclusive.
internal readonly record struct RouteSample(int? First, int? Second)
{
    public bool Missing => First == 0 && Second == 0;
    public bool Via(int index) => index > 0 && First == index && Second == index;

    public IEnumerable<int> Indices => new[] { First, Second }.OfType<int>().Where(i => i > 0).Distinct();
}

internal sealed record PublicRoutes(RouteSample V4, RouteSample V6)
{
    public static PublicRoutes Read(Func<string, int> lookup)
    {
        int? ReadOne(string ip)
        {
            try { return lookup(ip); }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 1168 or 1231) { return 0; }
            catch (Win32Exception) { return null; }
        }
        RouteSample Family(string[] ips) => new(ReadOne(ips[0]), ReadOne(ips[1]));
        return new(Family(HotspotController.PublicV4), Family(HotspotController.PublicV6));
    }

    public bool Multiple(InterfaceMap map) =>
        map.AddressedPhysical.Count(i => i.IsUplink) > 1 || V4.Indices.Concat(V6.Indices).Distinct().Skip(1).Any();

    public bool Matches(Split split) => V4.Via(split.Target.Index) && V6.Via(split.Campus.Index);
}
