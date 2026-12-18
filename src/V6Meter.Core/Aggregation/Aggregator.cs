using V6Meter.Core.Classification;
using V6Meter.Core.Etw;
using V6Meter.Core.Interfaces;
using V6Meter.Core.Model;
using V6Meter.Core.Processes;

namespace V6Meter.Core.Aggregation;

public sealed class ProcessStats(ProcessIdentity identity)
{
    public ProcessIdentity Identity { get; internal set; } = identity;
    public TrafficCounters Total { get; } = new();
    public TrafficCounters LastSecond { get; internal set; } = new();
    internal TrafficCounters? CampusSecond { get; set; }
}

/// <summary>Per-interface ETW-attributed bytes for one second.</summary>
public readonly record struct InterfaceBytes(long In, long Out)
{
    public static InterfaceBytes operator +(InterfaceBytes a, InterfaceBytes b) => new(a.In + b.In, a.Out + b.Out);
}

public sealed record SecondResult(
    TrafficCounters Traffic,
    IReadOnlyDictionary<int, InterfaceBytes> EtwByInterface,
    int FlowsWithUnknownLocal)
{
    internal TrafficCounters? Campus { get; init; }
}

/// <summary>Turns one second of flows into category and per-process totals. Single-threaded.</summary>
public sealed class Aggregator(ClassifierOptions options)
{
    private readonly Dictionary<string, ProcessStats> _processes = new();

    public ClassifierOptions Options { get; set; } = options;
    public TrafficCounters Total { get; } = new();
    internal TrafficCounters CampusTotal { get; } = new();
    internal TrafficCounters OrdinaryTotal { get; } = new();
    public IReadOnlyCollection<ProcessStats> Processes => _processes.Values;

    /// <param name="atSecond">QPC second the flows happened in; lets the resolver pick the right owner of a reused PID.</param>
    public SecondResult AddSecond(IEnumerable<KeyValuePair<FlowKey, long>> flows, InterfaceMap map, IProcessResolver resolver, long atSecond = long.MaxValue)
    {
        foreach (var p in _processes.Values)
        {
            p.LastSecond = new TrafficCounters();
            p.CampusSecond = null;
        }

        var second = new TrafficCounters();
        var campus = new TrafficCounters();
        var byIf = new Dictionary<int, InterfaceBytes>();
        int unknownLocal = 0;

        foreach (var (key, bytes) in flows)
        {
            var observed = key.Interfaces?.Map ?? map;
            var e = NetEventFactory.FromFlow(key, bytes, observed.IsLocal);
            // A new address may have appeared just before its first map refresh.
            bool known = observed.TryFindLocal(e.LocalAddr, out var iface)
                || (observed != map && map.TryFindLocal(e.LocalAddr, out iface));
            if (!known) unknownLocal++;

            // An unplugged adapter can already be missing when the final ETW bucket closes.
            // A shared address is local, but cannot prove that the phone carried the bytes.
            var target = key.Hotspot?.Target;
            bool viaHotspot = target != null && (!known || iface?.Index == target.Index)
                && target.Addresses.Contains(IpRanges.Normalize(e.LocalAddr));
            var c = Classifier.Classify(e, iface?.Kind ?? InterfaceKind.Unknown, Options, viaHotspot);
            if (c.Category == TrafficCategory.Loopback)
                continue;

            second.Add(c, e.Direction, bytes);

            var id = resolver.Resolve(e.Pid, key.OriginalSecond ?? atSecond);
            if (!_processes.TryGetValue(id.Key, out var ps))
                _processes[id.Key] = ps = new ProcessStats(id);
            ps.Identity = id;
            ps.LastSecond.Add(c, e.Direction, bytes);
            ps.Total.Add(c, e.Direction, bytes);

            // When a delayed home download and new campus traffic share a display
            // second, only the latter may determine the process named in an alert.
            if (c.Category is not (TrafficCategory.V4Hotspot or TrafficCategory.V6Nat64Hotspot))
            {
                if (key.Scope.Network == UsageNetwork.Ordinary)
                    OrdinaryTotal.Add(c, e.Direction, bytes);
                else if (key.Scope.Network == UsageNetwork.Campus && iface != null &&
                    (key.Scope.CampusIndex == 0 || key.Scope.CampusIndex == iface.Index))
                {
                    campus.Add(c, e.Direction, bytes);
                    if (e.Direction == NetDirection.Recv && c.Category is TrafficCategory.V4Billed or TrafficCategory.V6Nat64)
                        (ps.CampusSecond ??= new()).Add(c, e.Direction, bytes);
                }
            }

            if (iface != null)
            {
                byIf.TryGetValue(iface.Index, out var ib);
                byIf[iface.Index] = e.Direction == NetDirection.Recv ? ib with { In = ib.In + bytes } : ib with { Out = ib.Out + bytes };
            }
        }

        Total.Add(second);
        CampusTotal.Add(campus);
        return new SecondResult(second, byIf, unknownLocal) { Campus = campus };
    }
}
