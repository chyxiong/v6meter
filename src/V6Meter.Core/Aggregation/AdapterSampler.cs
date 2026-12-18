using System.Diagnostics;
using System.Net.NetworkInformation;
using V6Meter.Core.Interfaces;

namespace V6Meter.Core.Aggregation;

/// <summary>Current bytes/s on one interface. Virtual and physical rows can describe the same traffic.</summary>
public sealed record AdapterRate(int Index, string Name, InterfaceKind Kind, long Down, long Up);

/// <summary>
/// Read each NIC once. Only addressed physical NICs contribute to the reconciler or estimates.
/// Per-adapter rates are a separate, live view, even while ETW is closing an earlier second.
/// </summary>
internal sealed class AdapterSampler
{
    internal delegate bool ReadCounters(int index, out IfCounters.MibIfRow2 row);
    private readonly ReadCounters _read;
    private readonly record struct Sample(Guid Id, InterfaceInfo Info, NicCounters Counters);
    private Dictionary<int, Sample> _previous = new();
    private long _lastTime;
    private int _reset;

    internal AdapterSampler(ReadCounters? read = null) => _read = read ?? IfCounters.TryRead;

    // Address notifications and resume arrive on other threads. Only the sampling thread owns the maps.
    internal void Invalidate() => Interlocked.Exchange(ref _reset, 1);

    internal IReadOnlyList<AdapterRate> Capture(InterfaceMap map, out Dictionary<int, NicCounters> physical,
        long? timestamp = null)
    {
        long now = timestamp ?? Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(_lastTime, now).TotalSeconds;
        _lastTime = now;
        bool continuous = Interlocked.Exchange(ref _reset, 0) == 0 && seconds is > 0 and <= 5;
        physical = new();
        var current = new Dictionary<int, Sample>();
        var rates = new List<AdapterRate>();
        var virtualNics = map.Interfaces.Where(i => i.Kind is InterfaceKind.Virtual or InterfaceKind.Tunnel4in6);
        foreach (var nic in map.AddressedPhysical.Concat(virtualNics))
        {
            int index = nic.Index;
            if (index <= 0 || current.ContainsKey(index) || !_read(index, out var row)) continue;
            // A disconnected adapter can report temporary zeros. Drop its baseline
            // from both series so reconnecting cannot replay its lifetime counters.
            if (row.OperStatus != (int)OperationalStatus.Up) continue;
            var counters = new NicCounters(row.InOctets, row.OutOctets);
            bool seen = _previous.TryGetValue(index, out var last);
            bool recycled = seen && last.Id != row.InterfaceGuid;
            // Leave a gap in the physical series rather than subtracting unrelated counters.
            if (nic.Kind == InterfaceKind.Physical && !recycled)
                physical[index] = counters;
            current[index] = new Sample(row.InterfaceGuid, nic, counters);

            long down = 0, up = 0;
            if (continuous && seen && !recycled && last.Info == nic &&
                row.InOctets >= last.Counters.InOctets && row.OutOctets >= last.Counters.OutOctets)
            {
                down = (long)Math.Round((row.InOctets - last.Counters.InOctets) / seconds);
                up = (long)Math.Round((row.OutOctets - last.Counters.OutOctets) / seconds);
            }
            rates.Add(new AdapterRate(index, nic.Name, nic.Kind, down, up));
        }
        _previous = current;
        return rates;
    }
}
