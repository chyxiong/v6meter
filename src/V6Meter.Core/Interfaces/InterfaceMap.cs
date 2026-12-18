using System.Net;
using V6Meter.Core.Classification;

namespace V6Meter.Core.Interfaces;

/// <summary>Immutable snapshot: local unicast address → interface. Rebuilt on address changes.</summary>
public sealed class InterfaceMap
{
    // A null value means the address is local but belongs to several adapters.
    private readonly Dictionary<IPAddress, InterfaceInfo?> _byAddress;

    /// <param name="degraded">The adapter query failed and some kinds were guessed; callers should rebuild soon.</param>
    public InterfaceMap(IEnumerable<(InterfaceInfo Info, IEnumerable<IPAddress> Addresses)> adapters, bool degraded = false)
    {
        Degraded = degraded;
        _byAddress = new();
        var list = new List<InterfaceInfo>();
        var physical = new List<InterfaceInfo>();
        foreach (var (info, addrs) in adapters)
        {
            list.Add(info);
            bool addressed = false;
            foreach (var a in addrs)
            {
                addressed = true;
                var address = IpRanges.Normalize(a);
                if (!_byAddress.TryAdd(address, info) && _byAddress[address] != info)
                    _byAddress[address] = null;
            }
            // A physical adapter bound to a virtual switch can lack addresses, but two
            // physical uplinks sharing one IP still have separate byte counters.
            if (addressed && info.Kind == InterfaceKind.Physical)
                physical.Add(info);
        }
        Interfaces = list;
        AddressedPhysical = physical;
    }

    public static InterfaceMap Empty { get; } = new([]);

    public IReadOnlyList<InterfaceInfo> Interfaces { get; }
    public IReadOnlyList<InterfaceInfo> AddressedPhysical { get; }
    public bool Degraded { get; }
    public bool HasHyperVExternal => Interfaces.Any(i => i.IsHyperVExternal);

    // False means absent. True with a null owner means the interface is ambiguous.
    internal bool TryFindLocal(IPAddress addr, out InterfaceInfo? owner) =>
        _byAddress.TryGetValue(IpRanges.Normalize(addr), out owner);

    /// <summary>The unique owner, or null if unknown or shared by multiple adapters.</summary>
    public InterfaceInfo? Find(IPAddress localAddr) =>
        TryFindLocal(localAddr, out var i) ? i : null;

    public bool IsLocal(IPAddress addr) => _byAddress.ContainsKey(IpRanges.Normalize(addr));
}
