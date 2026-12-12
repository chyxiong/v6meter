using System.Diagnostics;

namespace V6Meter.Core.Hotspot;

/// <summary>Identity in the flow key keeps bytes on opposite sides of a switch separate.</summary>
internal sealed class HotspotPeriod(HotspotLink target)
{
    public HotspotLink Target { get; } = target;
}

/// <summary>Accessed under FlowAccumulator's lock. ETW batches can arrive out of order.</summary>
internal sealed class HotspotHistory
{
    // Bound memory by switch count, not elapsed time: sleeping can leave old events in flight.
    private const int MaxChanges = 128;
    private readonly List<(long Start, long End, HotspotPeriod? Period)> _changes = [];

    public void Change(long qpc, HotspotLink? target, bool recovering)
    {
        if (_changes.Count == MaxChanges) _changes.RemoveAt(0);
        long end = recovering ? qpc + Stopwatch.Frequency * HotspotRecovery.GraceSeconds : long.MaxValue;
        _changes.Add((qpc, end, target == null ? null : new HotspotPeriod(target)));
    }

    public HotspotPeriod? At(long qpc)
    {
        // Normally zero or one iteration. Never destructively consume history on lookup.
        for (int i = _changes.Count - 1; i >= 0; i--)
        {
            var change = _changes[i];
            if (change.Start <= qpc) return qpc < change.End ? change.Period : null;
        }
        return null;
    }
}
