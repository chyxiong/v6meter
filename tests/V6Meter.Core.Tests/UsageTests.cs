using System.Net;
using System.Text.Json;
using V6Meter.App.Ui;
using V6Meter.Core.Aggregation;
using V6Meter.Core.Alerts;
using V6Meter.Core.Config;
using V6Meter.Core.Etw;
using V6Meter.Core.Interfaces;
using V6Meter.Core.Model;

namespace V6Meter.Core.Tests;

public class UsageTests
{
    private static readonly DateTime Start = new(2026, 12, 17, 23, 59, 50);
    private static readonly DateOnly Day = DateOnly.FromDateTime(Start);
    private static readonly UsageScope Ordinary = new(UsageNetwork.Ordinary);
    private static readonly UsageScope Campus = new(UsageNetwork.Campus);
    private static MeterSnapshot Snap(TrafficCounters total, int second = 0, MeterMode mode = MeterMode.Admin)
        => new(Start.AddSeconds(second), new(), total.Clone(), [], default, default, 0, 0, InterfaceMap.Empty, mode);

    [Fact]
    public void DailyTotalsExcludeVirtualDuplicatesAndPartitionAllBytes()
    {
        var all = new TrafficCounters();
        all.Add(TrafficCategory.V4Billed, NetDirection.Recv, 600);
        all.Add(TrafficCategory.V6, NetDirection.Recv, 400);
        all.Add(TrafficCategory.V6Nat64, NetDirection.Recv, 30);
        all.Add(TrafficCategory.V6Nat64Hotspot, NetDirection.Send, 20);
        all.Add(TrafficCategory.V4Hotspot, NetDirection.Recv, 100);
        all.Add(TrafficCategory.Virtual, NetDirection.Recv, 999);
        var home = new TrafficCounters();
        home.Add(TrafficCategory.V4Billed, NetDirection.Recv, 600);
        var campus = new TrafficCounters();
        campus.Add(TrafficCategory.V6, NetDirection.Recv, 400);
        var snap = Snap(all) with { OrdinaryTotal = home, CampusTotal = campus };
        var meter = new UsageTracker(DailyUsage.Empty(Day));
        meter.Observe(snap, Campus);
        meter.Observe(snap, Ordinary);
        var d = meter.Today;
        Assert.Equal(1130, d.Download);
        Assert.Equal(20, d.Upload);
        Assert.Equal(400, d.V6Download);
        Assert.Equal(400, d.CampusBytes);
        Assert.Equal(600, d.OrdinaryBytes);
        Assert.Equal(120, d.HotspotDown + d.HotspotUp);
        Assert.Equal(30, d.UnassignedBytes);
        Assert.True(d.Valid);
    }

    [Fact]
    public void UserSamplesNeverReclassifyThePreviousNetworkOrAnAmbiguousInterval()
    {
        var meter = new UsageTracker(DailyUsage.Empty(Day));
        var data = new TrafficCounters();
        void Tick(int s, int bytes, UsageScope scope)
        {
            data.Add(TrafficCategory.V4Billed, NetDirection.Recv, bytes);
            meter.Observe(Snap(data, s, MeterMode.User), scope);
        }
        Tick(0, 0, Ordinary);
        Tick(1, 50000, Ordinary);
        Tick(2, 250, Campus);
        Tick(3, 400, Campus);
        meter.InvalidateNetwork();
        Tick(4, 50, Campus);
        Assert.True(meter.Today.Estimated);
        Assert.Equal(50000, meter.Today.OrdinaryBytes);
        Assert.Equal(300, meter.Today.UnassignedBytes);
        Assert.Equal(400, meter.Today.CampusBytes);
        Assert.Equal(400, meter.EstimatedCampusV4);
        Tick(10, 7, Campus);
        Assert.Equal(7, meter.Today.Download);
        Assert.Equal(7, meter.Today.CampusBytes);
        Assert.Equal(407, meter.EstimatedCampusV4);
    }

    [Fact]
    public void UserAlertsSkipTheFirstIntervalAfterSwitchingOrRevalidatingNetworks()
    {
        var meter = new UsageTracker(DailyUsage.Empty(Day));
        var rate = new RateAlerter(1, 1, TimeSpan.Zero);
        var config = new AppConfig();
        var total = new TrafficCounters();
        var high = new TrafficCounters();
        high.Add(TrafficCategory.V4Billed, NetDirection.Recv, 12L << 20);
        RateAlert? Tick(int second, UsageScope scope)
        {
            total.Add(TrafficCategory.V4Billed, NetDirection.Recv, 12L << 20);
            var snap = Snap(total, second, MeterMode.User) with { LastSecond = high };
            return rate.Update(snap, config, meter.Observe(snap, scope));
        }
        Assert.Null(Tick(0, Ordinary));
        Assert.Null(Tick(1, Campus));
        Assert.False(rate.IsAbove);
        Assert.NotNull(Tick(2, Campus));
        meter.InvalidateNetwork();
        Assert.Null(Tick(3, Campus));
        Assert.False(rate.IsAbove);
        Assert.NotNull(Tick(4, Campus));
        Assert.Null(Tick(5, Ordinary));
        Assert.Null(Tick(6, Ordinary));
        Assert.False(rate.IsAbove);
    }

    [Fact]
    public void AdminAlertsCanUsePerEventCampusRatesImmediately()
    {
        var meter = new UsageTracker(DailyUsage.Empty(Day));
        var high = new TrafficCounters();
        high.Add(TrafficCategory.V4Billed, NetDirection.Recv, 12L << 20);
        Assert.False(meter.Observe(Snap(new()), Ordinary));
        Assert.True(meter.Observe(Snap(high, 1) with { CampusSecond = high, CampusTotal = high }, Campus));
        Assert.False(meter.Observe(Snap(high, 2) with { CampusTotal = high }, default));
    }

    [Fact]
    public void BudgetWaitsForFullscreenToEndAndSurvivesRestartUntilMidnight()
    {
        var meter = new UsageTracker(DailyUsage.Empty(Day));
        var data = new TrafficCounters();
        data.Add(TrafficCategory.V4Hotspot, NetDirection.Recv, 400L << 20);
        data.Add(TrafficCategory.V6Nat64Hotspot, NetDirection.Send, 100L << 20);
        meter.Observe(Snap(data), Campus);
        Assert.False(meter.CheckBudget(0, false));
        Assert.False(meter.CheckBudget(501, false));
        Assert.False(meter.CheckBudget(500, true));
        Assert.True(meter.CheckBudget(500, false));
        Assert.False(meter.CheckBudget(500, false));
        var restarted = new UsageTracker(meter.Today);
        Assert.False(restarted.CheckBudget(500, false));
        restarted.Observe(Snap(data, 2), Campus);
        Assert.True(restarted.CheckBudget(1000, false));
        restarted.Observe(Snap(data, 11), Campus);
        Assert.Equal(DailyUsage.Empty(Day.AddDays(1)), restarted.Today);
        data.Add(TrafficCategory.V4Hotspot, NetDirection.Send, 500L << 20);
        restarted.Observe(Snap(data, 12), Campus);
        Assert.True(restarted.CheckBudget(500, false));
    }

    [Fact]
    public void DailyFileContainsOnlyOneDayAndInvalidInputIsRetained()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new DailyUsageStore(directory.FullName);
            var saved = new DailyUsage(600, 200, 100, 30, 60)
                { Day = Day, CampusBytes = 600, Estimated = true, NotifiedBudgetMb = 1 };
            store.Save(saved);
            store.Save(saved with { OrdinaryBytes = 50 });
            Assert.Equal(saved with { OrdinaryBytes = 50 }, store.Load(Day));
            Assert.Equal(DailyUsage.Empty(Day.AddDays(1)), store.Load(Day.AddDays(1)));
            var file = Assert.Single(directory.GetFiles());
            File.WriteAllText(file.FullName, "{");
            Assert.Throws<JsonException>(() => store.Load(Day));
            Assert.Equal("{", File.ReadAllText(file.FullName));
            Assert.Throws<InvalidDataException>(() => store.Save(saved with { HotspotDown = 999 }));
            Assert.Equal("{", File.ReadAllText(file.FullName));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void QuietSamplesDoNotConsumeTheFirstRealNotificationOrAlertOnLateHomeBytes()
    {
        var rate = new RateAlerter(1, 2, TimeSpan.FromMinutes(5));
        var high = new TrafficCounters();
        high.Add(TrafficCategory.V4Billed, NetDirection.Recv, 1L << 24);
        var cfg = new AppConfig();
        MeterSnapshot Sample(int n) => Snap(high, n) with
        {
            LastSecond = high, CampusSecond = high,
            Processes = [
                new(new("old", "old", null), high, high),
                new(new("task", "task", null), high, high) { CampusSecond = high }
            ]
        };
        Assert.Null(rate.Update(Sample(0) with { CampusSecond = new() }, cfg, true));
        Assert.False(rate.IsAbove);
        Assert.Null(rate.Update(Sample(1), cfg, true));
        Assert.Null(rate.Update(Sample(2), cfg, true, muted: true));
        Assert.True(rate.IsAbove);
        Assert.Equal("task", rate.Update(Sample(3), cfg, true)?.ProcessKey);
        Assert.Null(rate.Update(Sample(4), cfg, true));
    }

    [Fact]
    public void VirtualRoutesAndUnverifiedLinksAreNotPresentedAsDirectCampus()
    {
        var info = new InterfaceInfo(5, "physical", "", InterfaceKind.Physical) { IsUplink = true };
        var map = new InterfaceMap([(info, [IPAddress.Parse("192.168.0.2")]),
            (info with { Name = "VPN", Index = 7, Kind = InterfaceKind.Virtual }, [IPAddress.Parse("198.18.0.2")])]);
        NetworkView View(int index, CampusState state) =>
            NetworkView.Create(map, PublicRoutes.Read(_ => index), state, null, false, new());
        Assert.True(View(7, CampusState.Undetected).VirtualExit);
        Assert.False(View(7, CampusState.Undetected).PhysicalExit);
        Assert.Equal(Ordinary, View(7, CampusState.Undetected).Scope);
        Assert.True(View(5, CampusState.Detected).PhysicalExit);
        Assert.Equal(Campus, View(5, CampusState.Detected).Scope);
        Assert.False(View(5, CampusState.Checking).PortalVerified);
        Assert.Equal(default, View(5, CampusState.Checking).Scope);
        Assert.False(View(100, CampusState.Detected).PhysicalExit);
    }
}
