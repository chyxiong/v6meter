namespace V6Meter.Core.Hotspot;

/// <summary>ETW closes buckets a few seconds late. Retain the address snapshot even after unplug.</summary>
internal sealed class HotspotHistory
{
    private readonly Queue<(long Second, HotspotLink? Target)> _changes = new();
    private HotspotLink? _current;

    public void Change(long second, HotspotLink? target)
    {
        lock (_changes)
            _changes.Enqueue((second, target));
    }

    // Called once per bucket, in chronological order, never per packet.
    public HotspotLink? At(long second)
    {
        lock (_changes)
        {
            while (_changes.TryPeek(out var change) && change.Second <= second)
                _current = _changes.Dequeue().Target;
            return _current;
        }
    }
}
