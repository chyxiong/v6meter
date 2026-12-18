using System.Diagnostics;
using System.Runtime.InteropServices;
using V6Meter.Core.Etw;
using V6Meter.Core.Hotspot;
using V6Meter.Core.Interfaces;

namespace V6Meter.Core.Aggregation;

// Reference identity keeps the flow key stable when a pending refresh completes.
internal sealed class InterfacePeriod(long start)
{
    public long Start { get; } = start;
    public InterfaceMap? Map { get; set; }
}

/// <summary>One (process, direction, local, remote) tuple, with addresses as raw ETW bytes.</summary>
public readonly record struct FlowKey(uint Pid, NetDirection Direction, bool IsV6, UInt128 Saddr, UInt128 Daddr)
{
    internal HotspotPeriod? Hotspot { get; init; }
    internal InterfacePeriod? Interfaces { get; init; }
    internal UsageScope Scope { get; init; }
    // Set only when a late or skipped second is folded into another display second.
    internal long? OriginalSecond { get; init; }
}

/// <summary>
/// The only thing the ETW callback touches: sums bytes per flow, in one bucket per second of the event's own
/// timestamp. Real-time ETW delivers events in batches 1–3 s late, so bucketing by arrival time made some
/// seconds empty and the next one double; by timestamp every second gets its own traffic. The aggregation
/// thread closes a second with <see cref="Take"/> once its events have arrived; anything arriving later
/// for a closed second goes into the next open one, so no bytes are lost.
/// </summary>
public sealed class FlowAccumulator
{
    private readonly object _lock = new();
    private readonly HotspotHistory _hotspot = new();
    private readonly List<InterfacePeriod> _interfaces = [];
    private readonly List<(long Start, UsageScope Value)> _scopes = [];

    // The UI confirms a network after probing it. Earlier bytes must never acquire
    // a new billing identity just because the ETW batch arrived after confirmation.
    internal void SetScope(UsageScope scope, long? timestampQpc = null)
    {
        lock (_lock)
        {
            if ((_scopes.Count == 0 ? default : _scopes[^1].Value) == scope) return;
            if (_scopes.Count == 128) _scopes.RemoveAt(0);
            _scopes.Add((timestampQpc ?? Stopwatch.GetTimestamp(), scope));
        }
    }

    private UsageScope ScopeAt(long qpc)
    {
        for (int i = _scopes.Count - 1; i >= 0; i--)
            if (_scopes[i].Start <= qpc) return _scopes[i].Value;
        return default;
    }

    // Keep old maps for out-of-order ETW batches even after sleep. Already bucketed
    // flows hold their own reference, so pruning history cannot change their owner.
    private InterfacePeriod PendingInterfaces(long? timestampQpc)
    {
        if (_interfaces.Count > 0 && _interfaces[^1].Map == null) return _interfaces[^1];
        if (_interfaces.Count == 32) _interfaces.RemoveAt(0);
        var period = new InterfacePeriod(timestampQpc ?? Stopwatch.GetTimestamp());
        _interfaces.Add(period);
        return period;
    }

    // Stamp the first notification even if ETW delivers data before the next tick
    // can enumerate adapters. The aggregation thread completes the map before Take.
    internal void MarkInterfacesChanged(long? timestampQpc = null)
    {
        lock (_lock) PendingInterfaces(timestampQpc);
    }

    internal void SetInterfaces(InterfaceMap map, long? timestampQpc = null)
    {
        lock (_lock) PendingInterfaces(timestampQpc).Map = map;
    }

    private InterfacePeriod? InterfacesAt(long qpc)
    {
        for (int i = _interfaces.Count - 1; i >= 0; i--)
            if (_interfaces[i].Start <= qpc) return _interfaces[i];
        return null;
    }

    internal void SetHotspot(HotspotLink? target, bool recovering, long? timestampQpc = null)
    {
        lock (_lock)
            _hotspot.Change(timestampQpc ?? Stopwatch.GetTimestamp(), target, recovering);
    }

    private readonly Dictionary<long, Dictionary<FlowKey, long>> _buckets = new();
    private readonly Stack<Dictionary<FlowKey, long>> _free = new();
    private Dictionary<FlowKey, long>? _handedOut;
    private long _closedThrough = long.MinValue;
    private long _cachedSecond = long.MinValue;
    private Dictionary<FlowKey, long>? _cached;
    private long _events;

    public long TotalEvents => Interlocked.Read(ref _events);

    /// <summary>Whole seconds on the QPC clock, which ETW real-time timestamps use (verified with --clock).</summary>
    public static long SecondOf(long qpcTicks) => qpcTicks / Stopwatch.Frequency;

    public static long CurrentSecond => SecondOf(Stopwatch.GetTimestamp());

    public void Add(in KernelNetEvent e)
    {
        if (e.Size == 0)
            return;
        long qpc = e.TimestampQpc != 0 ? e.TimestampQpc : Stopwatch.GetTimestamp();
        Add(SecondOf(qpc), new FlowKey(e.Pid, e.Direction, e.IsV6, e.SaddrRaw, e.DaddrRaw), e.Size, qpc);
    }

    internal void Add(long second, FlowKey key, long bytes, long? timestampQpc = null)
    {
        lock (_lock)
        {
            // Attribute before moving late bytes to a different display second.
            long qpc = timestampQpc ?? second * Stopwatch.Frequency;
            key = key with { Hotspot = _hotspot.At(qpc), Interfaces = InterfacesAt(qpc), Scope = ScopeAt(qpc) };
            if (second <= _closedThrough)
            {
                key = key with { OriginalSecond = second };
                second = _closedThrough + 1; // late for a closed second: count it in the next one
            }
            if (second != _cachedSecond || _cached == null)
            {
                if (!_buckets.TryGetValue(second, out var bucket))
                    _buckets[second] = bucket = Rent();
                (_cachedSecond, _cached) = (second, bucket);
            }
            CollectionsMarshal.GetValueRefOrAddDefault(_cached, key, out _) += bytes;
            _events++;
        }
    }

    /// <summary>
    /// Closes <paramref name="second"/>: returns its flows plus those of any earlier second still pending
    /// (after a gap they are merged rather than dropped). The returned dictionary is reused on the next call.
    /// </summary>
    public Dictionary<FlowKey, long> Take(long second)
    {
        lock (_lock)
        {
            if (_handedOut != null)
                Return(_handedOut);

            if (!_buckets.Remove(second, out var result)) result = Rent();
            foreach (var s in _buckets.Keys.Where(s => s < second).ToList())
            {
                var bucket = _buckets[s];
                _buckets.Remove(s);
                foreach (var (k, v) in bucket)
                {
                    var key = k.OriginalSecond != null ? k : k with { OriginalSecond = s };
                    CollectionsMarshal.GetValueRefOrAddDefault(result, key, out _) += v;
                }
                Return(bucket);
            }

            _closedThrough = Math.Max(_closedThrough, second);
            if (_cachedSecond <= _closedThrough)
                (_cachedSecond, _cached) = (long.MinValue, null);
            return _handedOut = result;
        }
    }

    private Dictionary<FlowKey, long> Rent() => _free.TryPop(out var d) ? d : new Dictionary<FlowKey, long>();

    private void Return(Dictionary<FlowKey, long> d)
    {
        d.Clear();
        if (_free.Count < 8)
            _free.Push(d);
    }
}
