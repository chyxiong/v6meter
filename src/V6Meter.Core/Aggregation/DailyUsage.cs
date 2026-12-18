using System.Text.Json;
using System.Text.Json.Serialization;
using V6Meter.Core.Config;
using V6Meter.Core.Etw;
using V6Meter.Core.Model;

namespace V6Meter.Core.Aggregation;

internal enum UsageNetwork { Unconfirmed, Ordinary, Campus }
internal readonly record struct UsageScope(UsageNetwork Network, int CampusIndex = 0);

// Only the current local day's aggregate is persisted. No process names, adapter
// identifiers, addresses, credentials or campus portal data go into this file.
internal sealed record DailyUsage(long Download, long Upload, long V6Download, long HotspotDown, long HotspotUp)
{
    public DateOnly Day { get; init; }
    public bool Estimated { get; init; }
    public long OrdinaryBytes { get; init; }
    public long CampusBytes { get; init; }
    public int NotifiedBudgetMb { get; init; }
    [JsonIgnore] public long UnassignedBytes =>
        Download + Upload - OrdinaryBytes - CampusBytes - HotspotDown - HotspotUp;

    internal static DailyUsage Empty(DateOnly day) => new(0, 0, 0, 0, 0) { Day = day };

    internal bool Valid => Day != default && Download is >= 0 and <= long.MaxValue / 4 &&
        Upload is >= 0 and <= long.MaxValue / 4 && V6Download >= 0 && V6Download <= Download &&
        HotspotDown >= 0 && HotspotDown <= Download - V6Download && HotspotUp >= 0 && HotspotUp <= Upload &&
        CampusBytes >= 0 && CampusBytes <= Download + Upload && OrdinaryBytes >= 0 &&
        OrdinaryBytes <= Download + Upload && NotifiedBudgetMb >= 0 && UnassignedBytes >= 0;
}

/// <summary>Use cumulative counters, not the last rate. Missing a UI tick must not lose bytes.</summary>
internal sealed class UsageTracker(DailyUsage initial)
{
    public DailyUsage Today { get; private set; } = initial;
    public long EstimatedCampusV4 { get; private set; }
    private UsageScope _previousScope;
    private Reading _last;

    private readonly record struct Reading(long Down, long Up, long V6Down, long PhoneDown, long PhoneUp,
        long Campus, long Ordinary, long V4Down);

    private static long Bytes(TrafficCounters t, NetDirection d) =>
        t.V4(d) + t.V6(d) + t[TrafficCategory.V6Nat64, d] + t[TrafficCategory.V6Nat64Hotspot, d];

    private static long Both(TrafficCounters? t) => t == null ? 0 :
        Bytes(t, NetDirection.Recv) + Bytes(t, NetDirection.Send);

    public void InvalidateNetwork() => _previousScope = default;

    /// <returns>Whether the current rate sample can be used for campus alerts.</returns>
    public bool Observe(MeterSnapshot snap, UsageScope scope)
    {
        var date = DateOnly.FromDateTime(snap.Time);
        if (Today.Day != date) Today = DailyUsage.Empty(date);
        var t = snap.Total;
        var now = new Reading(Bytes(t, NetDirection.Recv), Bytes(t, NetDirection.Send),
            t.V6(NetDirection.Recv), t.Hotspot(NetDirection.Recv), t.Hotspot(NetDirection.Send),
            Both(snap.CampusTotal), Both(snap.OrdinaryTotal), t.V4(NetDirection.Recv));
        var last = _last;
        _last = now;
        bool stable = _previousScope == scope;
        _previousScope = scope;
        long down = now.Down - last.Down, up = now.Up - last.Up;
        if (down < 0 || up < 0) return false;
        // ETW records the network per event. User-mode estimates and alerts both
        // need an entire sampling interval on the confirmed campus network.
        bool canAlert = scope.Network == UsageNetwork.Campus && (snap.Mode == MeterMode.Admin || stable);
        if (down + up == 0) return canAlert;
        long campus = now.Campus - last.Campus, ordinary = now.Ordinary - last.Ordinary;
        // Without ETW an interval straddling a change cannot be split reliably.
        if (snap.Mode == MeterMode.User && stable)
        {
            if (scope.Network == UsageNetwork.Campus)
            {
                campus = down + up;
                EstimatedCampusV4 += now.V4Down - last.V4Down;
            }
            else if (scope.Network == UsageNetwork.Ordinary)
                ordinary = down + up;
        }
        Today = Today with
        {
            Download = Today.Download + down,
            Upload = Today.Upload + up,
            V6Download = Today.V6Download + now.V6Down - last.V6Down,
            HotspotDown = Today.HotspotDown + now.PhoneDown - last.PhoneDown,
            HotspotUp = Today.HotspotUp + now.PhoneUp - last.PhoneUp,
            CampusBytes = Today.CampusBytes + campus,
            OrdinaryBytes = Today.OrdinaryBytes + ordinary,
            Estimated = Today.Estimated || snap.Mode == MeterMode.User,
        };
        return canAlert;
    }

    // Do not consume a pending warning during a fullscreen session. A higher
    // budget set later in the day can still trigger its own notification.
    public bool CheckBudget(int mb, bool muted)
    {
        if (muted || mb <= Today.NotifiedBudgetMb || Today.HotspotDown + Today.HotspotUp < mb * 1048576L)
            return false;
        Today = Today with { NotifiedBudgetMb = mb };
        return true;
    }
}

internal sealed class DailyUsageStore(string directory)
{
    private readonly string _path = Path.Combine(directory, "v6meter.today.json");
    private static readonly JsonSerializerOptions Options = new(AppConfig.JsonOptions) { RespectRequiredConstructorParameters = true };

    public DailyUsage Load(DateOnly day)
    {
        if (!File.Exists(_path)) return DailyUsage.Empty(day);
        var saved = JsonSerializer.Deserialize<DailyUsage>(File.ReadAllText(_path), Options);
        if (saved?.Valid != true) throw new InvalidDataException("今日流量文件内容不完整。");
        return saved.Day == day ? saved : DailyUsage.Empty(day);
    }

    public void Save(DailyUsage today)
    {
        if (!today.Valid) throw new InvalidDataException("今日流量记录不完整。");
        Directory.CreateDirectory(directory);
        AtomicJsonFile.Write(_path, today, overwrite: true);
    }
}
