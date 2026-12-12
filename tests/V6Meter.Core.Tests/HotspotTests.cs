using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using V6Meter.Core.Hotspot;

namespace V6Meter.Core.Tests;

public sealed class HotspotTests
{
    private const string Campus = "{00000000-0000-0000-0000-000000000001}";
    private const string Phone = "{00000000-0000-0000-0000-000000000002}";
    private const string Other = "{00000000-0000-0000-0000-000000000003}";
    private const AddressFamily V4 = AddressFamily.InterNetwork;
    private const AddressFamily V6 = AddressFamily.InterNetworkV6;

    private sealed class Fake : IHotspotNetwork, IHotspotStore
    {
        public bool Elevated { get; set; } = true;
        public bool Portal = true, FailSave, FailRead, FailDelete, FailRestore, FailCreate, IgnoreV6;
        public int Preferred = 11;
        public int Writes;
        public string? Json;
        public List<HotspotLink> Adapters =
        [
            new(Campus, 7, "校园 Wi-Fi", "172.18.0.1", true, new HashSet<IPAddress>()),
            new(Phone, 11, "USB Ethernet", "192.168.42.1", true, new HashSet<IPAddress>())
        ];
        public readonly HashSet<CampusRoute> Routes = [];
        public Metric V4Metric = new(25, true), V6Metric = new(53, false);
        public RestorePlan? Load() => Json == null ? null : HotspotStore.Decode(Json);
        public void Save(RestorePlan? plan)
        {
            if (FailSave) throw new IOException();
            Json = plan == null ? null : JsonSerializer.Serialize(plan);
        }
        public IReadOnlyList<HotspotLink> Links() => Adapters;
        public Task<bool> IsCampusAsync(HotspotLink l, CancellationToken ct) => Task.FromResult(Portal && l.Id == Campus);
        public int BestInterface(string dest)
        {
            if (dest.Contains(':')) return V6Metric.Value == 1 ? 7 : 11;
            if (Routes.Any(r => IPNetwork.Parse(r.Network + "/16").Contains(IPAddress.Parse(dest)))) return 7;
            return V4Metric.Value == 9000 ? Preferred : 7;
        }
        public Metric ReadMetric(string id, AddressFamily family) =>
            FailRead && family == V6 ? throw new IOException() : family == V4 ? V4Metric : V6Metric;
        public void WriteMetric(string id, AddressFamily family, Metric metric)
        {
            Assert.NotNull(Json);
            Assert.Equal(Campus, id);
            Writes++;
            if (FailRestore && metric.Automatic) throw new IOException("unplugged");
            if (family == V4) V4Metric = metric;
            else if (!IgnoreV6) V6Metric = metric;
        }
        public bool HasRoute(CampusRoute route) => Routes.Contains(route);
        public void AddRoute(CampusRoute route)
        {
            Assert.Contains(route, Load()!.Routes);
            Writes++;
            if (FailCreate && Routes.Count == 1) throw new IOException("route failed");
            Assert.True(Routes.Add(route));
        }
        public void DeleteRoute(CampusRoute route)
        {
            Assert.NotNull(Json);
            Writes++;
            if (FailDelete) throw new IOException("delete failed");
            Assert.True(Routes.Remove(route));
        }
    }

    [Theory]
    [InlineData("status")]
    [InlineData("diag")]
    public async Task ReadOnlyCliDoesNotDisturbLiveSession(string action)
    {
        var f = new Fake();
        var tray = new HotspotController(f, f);
        await tray.EvaluateAsync(true, Phone);
        var snapshot = (f.Json, f.Writes);
        f.Elevated = false;
        Assert.False(HotspotCommands.IsWriter(action));
        await HotspotCommands.RunAsync(action, Phone, f, f);
        Assert.Equal(snapshot, (f.Json, f.Writes));
        Assert.NotNull(tray.Active);
    }

    [Theory]
    [InlineData("repair")]
    [InlineData("stop")]
    public async Task CliRestoresOnceAndNeverResetsUnrelatedMetrics(string action)
    {
        var f = new Fake();
        await HotspotCommands.RunAsync("start", Phone, f, f);
        Assert.Equal(2, f.Routes.Count);
        Assert.True(HotspotCommands.IsWriter(action));
        var result = await HotspotCommands.RunAsync(action, Phone, f, f);
        Assert.Contains("已还原", result);
        Assert.Null(f.Json);
        Assert.Empty(f.Routes);
        Assert.Equal(new Metric(25, true), f.V4Metric);
        Assert.Equal(new Metric(53, false), f.V6Metric);
        int writes = f.Writes;
        await HotspotCommands.RunAsync(action, Phone, f, f);
        Assert.Equal(writes, f.Writes);
    }

    [Fact]
    public async Task AlreadyPreferredPhoneStillNeedsIpv6AndCampusRoutes()
    {
        var f = new Fake { V4Metric = new(9000, false) };
        var existing = new CampusRoute(Campus, "172.18.0.0", "172.18.0.1");
        f.Routes.Add(existing);
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        Assert.Equal(2, f.Routes.Count);
        Assert.Equal(V6, Assert.Single(f.Load()!.Metrics).Family);
        Assert.Equal(new Metric(1, false), f.V6Metric);
        c.Restore();
        Assert.Equal(existing, Assert.Single(f.Routes));
        Assert.Equal(new Metric(9000, false), f.V4Metric);
        Assert.Equal(new Metric(53, false), f.V6Metric);
    }

    [Fact]
    public async Task NoPermissionKeepsBackupForNextElevatedStart()
    {
        var f = new Fake();
        await new HotspotController(f, f).EvaluateAsync(true, Phone);
        var before = (f.Json, f.Writes);
        f.Elevated = false;
        var restarted = new HotspotController(f, f);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.EvaluateAsync(false, Phone));
        Assert.Equal(before, (f.Json, f.Writes));
        f.Elevated = true;
        await restarted.EvaluateAsync(false, Phone);
        Assert.Null(f.Json);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IncompleteSnapshotNeverStartsWriting(bool read)
    {
        var f = new Fake { FailRead = read, FailSave = !read };
        await Assert.ThrowsAsync<IOException>(() => new HotspotController(f, f).EvaluateAsync(true, Phone));
        Assert.Equal(0, f.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RouteOrIpv6FailureRollsBackAllPreviouslyCompletedWork(bool route)
    {
        var f = new Fake { FailCreate = route, IgnoreV6 = !route };
        var c = new HotspotController(f, f);
        var ex = await Record.ExceptionAsync(() => c.EvaluateAsync(true, Phone));
        Assert.IsType(route ? typeof(IOException) : typeof(InvalidOperationException), ex);
        Assert.Null(c.Active);
        Assert.Null(f.Json);
        Assert.Empty(f.Routes);
        Assert.Equal(new Metric(25, true), f.V4Metric);
        Assert.Equal(new Metric(53, false), f.V6Metric);
    }

    [Fact]
    public async Task PartialRestorePersistsOnlyRemainingWorkAndDoesNotOverwriteManualChanges()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.FailDelete = f.FailRestore = true;
        Assert.Throws<InvalidOperationException>(() => c.Restore());
        Assert.Null(c.Active);
        Assert.Equal(V4, Assert.Single(f.Load()!.Metrics).Family);
        Assert.Equal(2, f.Load()!.Routes.Count);
        f.FailDelete = f.FailRestore = false;
        f.V6Metric = new(40, false);
        new HotspotController(f, f).Restore();
        Assert.Null(f.Json);
        Assert.Empty(f.Routes);
        Assert.Equal(new Metric(40, false), f.V6Metric);
    }

    [Fact]
    public async Task ReselectAndLossOfTargetReevaluateImmediately()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.Adapters.Add(f.Adapters[1] with { Id = Other, Index = 12 });
        f.Preferred = 12;
        await c.EvaluateAsync(true, Other);
        Assert.Equal(Other, c.Active!.Target.Id);
        f.Adapters.RemoveAt(2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.EvaluateAsync(true, Other));
        Assert.Null(c.Active);
        Assert.Null(f.Json);
    }

    [Fact]
    public async Task BackgroundCheckRestoresOnDisconnectAndReappliesOnReconnect()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        var phone = f.Adapters[1];
        await c.EvaluateAsync(true, Phone);
        f.Adapters.Remove(phone);
        await c.EvaluateAsync(true, Phone, allowMissingTarget: true);
        Assert.Null(c.Active);
        Assert.Null(f.Load());
        Assert.Empty(f.Routes);
        Assert.Equal(new Metric(25, true), f.V4Metric);
        Assert.Equal(new Metric(53, false), f.V6Metric);
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.EvaluateAsync(true, Phone));
        f.Adapters.Add(phone);
        await c.EvaluateAsync(true, Phone, allowMissingTarget: true);
        Assert.Equal(phone, c.Active!.Target);
    }

    [Fact]
    public async Task BackgroundCheckStillReportsFailedRestoreOnDisconnect()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.Adapters.RemoveAt(1);
        f.FailRestore = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            c.EvaluateAsync(true, Phone, allowMissingTarget: true));
        Assert.NotNull(f.Load());
        Assert.Null(c.Active);
    }

    [Fact]
    public async Task ChangedRouteIsNotTreatedAsActiveBasedOnlyOnAdapterPresence()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.V4Metric = new(33, false);
        f.Portal = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.EvaluateAsync(true, Phone));
        Assert.Null(c.Active);
        Assert.Equal(new Metric(33, false), f.V4Metric);
        Assert.Empty(f.Routes);
    }

    [Fact]
    public async Task MissingCampusPortalCannotApplyEvenIfBothLinksAreDualStack()
    {
        var f = new Fake { Portal = false };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new HotspotController(f, f).EvaluateAsync(true, Phone));
        Assert.Equal(0, f.Writes);
        Assert.Null(f.Json);
    }

    [Fact]
    public void ManualAndAutomaticActionsHaveDifferentLifetimes()
    {
        Assert.True(HotspotAction.Apply.ShouldApply(false, false));
        Assert.True(HotspotAction.Check.ShouldApply(false, true));
        Assert.False(HotspotAction.Stop.ShouldApply(true, true));
        Assert.False(HotspotAction.Check.ShouldApply(false, false));
        Assert.True(HotspotAction.Check.ShouldApply(true, false));
    }
}
