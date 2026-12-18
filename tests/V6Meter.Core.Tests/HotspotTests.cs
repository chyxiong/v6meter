using System.Diagnostics;
using System.Net;
using V6Meter.Core.Aggregation;
using V6Meter.Core.Billing;
using V6Meter.Core.Etw;
using V6Meter.Core.Interfaces;
using V6Meter.Core.Processes;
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

    [Fact]
    public void SelectingAnAdapterDoesNotEnableAnIdleOrStoppingSplit()
    {
        var intent = new HotspotIntent();
        var check = intent.Begin(HotspotAction.Check);
        Assert.False(intent.Requested);
        var apply = intent.Begin(HotspotAction.Apply);
        Assert.True(intent.Requested);
        intent.Complete(check, false); // cancelled check must not override an explicit apply
        Assert.True(intent.Requested);
        intent.Complete(apply, true);
        check = intent.Begin(HotspotAction.Check);
        Assert.True(intent.Requested); // target switch while manually split
        apply = intent.Begin(HotspotAction.Apply);
        int stop = intent.Begin(HotspotAction.Stop);
        Assert.False(intent.Requested);
        Assert.False(intent.IsCurrent(apply));
        intent.Complete(check, true);
        Assert.False(intent.Requested);
        intent.Complete(stop, false);
        intent.Begin(HotspotAction.Check); // rechecking a phone warning
        Assert.False(intent.Requested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewManualShouldNotSwitchToAnotherNetworkOnSameAdapter(bool addressOnly)
    {
        var f = new Fake();
        f.Adapters[1] = f.Adapters[1] with { Name = "WLAN" };
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.Adapters[1] = f.Adapters[1] with
        {
            Gateway = addressOnly ? f.Adapters[1].Gateway : "192.168.99.1",
            Addresses = new HashSet<IPAddress> { IPAddress.Parse("192.168.99.5") }
        };
        await c.EvaluateAsync(HotspotAction.Check.ShouldApply(false, c.Active != null), Phone,
             allowMissingTarget: true, automatic: false);
        Assert.Null(c.Active);
        Assert.Null(f.Load());
        Assert.Empty(f.Routes);
        Assert.Equal(new Metric(25, true), f.V4Metric);
        // The same connection change is allowed when the user opts into automatic switching.
        await c.EvaluateAsync(true, Phone, allowMissingTarget: true, automatic: true);
        Assert.Equal(f.Adapters[1], c.Active!.Target);
    }

    [Theory]
    [InlineData(",\"Applied\":9000")]
    [InlineData(",\"Automatic\":true")]
    [InlineData("\"Value\":25,")]
    public async Task ReviewMissingAppliedDoesNotLoseUndoRecord(string missing)
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        Assert.Contains(missing, f.Json);
        f.Json = f.Json!.Replace(missing, "");
        var snapshot = (f.Json, f.Writes);
        var restarted = new HotspotController(f, f);
        Assert.Throws<InvalidDataException>(() => restarted.Restore());
        Assert.Equal(snapshot, (f.Json, f.Writes));
    }

    [Fact]
    public async Task ReviewWakePhoneReturnsOnlyAfterTransientAbsence()
    {
        var f = new Fake();
        long now = 0;
        var c = new HotspotController(f, f, () => now);
        await c.EvaluateAsync(true, Phone, automatic: true);
        var recovery = new HotspotRecovery();
        recovery.Begin(0);
        var phone = f.Adapters[1];
        f.Adapters.Clear();
        now = 2500;
        await c.EvaluateAsync(true, Phone, allowMissingTarget: true, automatic: true);
        Assert.Null(c.CheckAfterStop(Phone));
        Assert.Equal(RecoveryDecision.Retry, recovery.Check(2500, c.Active != null));
        f.Adapters.Add(phone);
        f.ResolveRoute = _ => 11;
        foreach (var ms in new[] { 5000, 7500, 10000 })
        {
            now = ms;
            var ex = await Assert.ThrowsAsync<HotspotNetworkNotReadyException>(() =>
                c.EvaluateAsync(true, Phone, allowMissingTarget: true, automatic: true));
            var risk = c.CheckAfterStop(Phone);
            if (recovery.Check(ms, c.Active != null, ex) == RecoveryDecision.Retry) continue;
            Assert.NotNull(HotspotWarning.Check(f, Phone));
            Assert.NotNull(risk);
        }
    }

    [Fact]
    public async Task TransientNoRouteRetainsOriginalTargetForOneGracePeriodOnly()
    {
        long now = 0;
        var f = new Fake();
        var c = new HotspotController(f, f, () => now);
        await c.EvaluateAsync(true, Phone);
        f.Adapters.RemoveAt(0);
        f.ResolveRoute = _ => throw new System.ComponentModel.Win32Exception(1168);
        await Assert.ThrowsAsync<HotspotNetworkNotReadyException>(() =>
            c.EvaluateAsync(true, Phone, allowMissingTarget: true, automatic: true));
        Assert.Null(c.CheckAfterStop(Other));
        now = 9000;
        f.ResolveRoute = _ => 11;
        Assert.Contains("USB Ethernet", c.CheckAfterStop(Other)!.Message);
        now = 11_000;
        f.ResolveRoute = _ => 7;
        Assert.Null(c.CheckAfterStop(Other));
        f.ResolveRoute = _ => 11;
        Assert.Null(c.CheckAfterStop(Phone));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewTargetStartsReturningCampusPortalWhileUnchanged(bool automatic)
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        HotspotLink? accounting = null;
        c.AccountingChanged += (l, _) => accounting = l;
        await c.EvaluateAsync(true, Phone, automatic: true);
        Assert.NotNull(accounting);
        f.TargetIsCampus = true;
        Assert.True(await f.IsCampusAsync(f.Adapters[1], default));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            c.EvaluateAsync(true, Phone, allowMissingTarget: automatic, automatic: automatic));
        Assert.Contains("所选热点网卡", error.Message);
        Assert.Null(accounting);
        Assert.Null(c.Active);
        Assert.Null(f.Json);
        Assert.Null(c.CheckAfterStop(Phone));
    }

    [Fact]
    public async Task RotatingTemporaryIpv6AddressesUpdatesAccountingWithoutRestartingSplit()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        int transitions = 0;
        c.Changed += _ => transitions++;
        HotspotLink? accounting = null;
        c.AccountingChanged += (l, _) => accounting = l;
        await c.EvaluateAsync(true, Phone);
        var before = (f.Json, f.Writes);
        var ip = IPAddress.Parse("2001:db8::123");
        f.Adapters[1] = f.Adapters[1] with { Addresses = new HashSet<IPAddress> { ip } };
        await c.EvaluateAsync(true, Phone, allowMissingTarget: true);
        Assert.Equal(1, transitions);
        Assert.Contains(ip, accounting!.Addresses);
        Assert.Contains(ip, c.Active!.Target.Addresses);
        Assert.Equal(before, (f.Json, f.Writes));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReviewTargetChangesDuringApply(int index)
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        f.BeforeAdd = _ => f.Adapters[index] = f.Adapters[index] with { Gateway = "192.168.99.1" };
        await Assert.ThrowsAsync<HotspotNetworkNotReadyException>(() => c.EvaluateAsync(true, Phone));
        Assert.Null(c.Active);
        Assert.Null(f.Load());
        Assert.Empty(f.Routes);
        Assert.Equal(new Metric(25, true), f.V4Metric);
        Assert.Equal(new Metric(53, false), f.V6Metric);
    }

    [Fact]
    public async Task SameIpv4OnBothLinksRejectsSplitBeforeWriting()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        var ip = IPAddress.Parse("10.0.0.2");
        f.Adapters[0] = f.Adapters[0] with { Addresses = new HashSet<IPAddress> { ip } };
        f.Adapters[1] = f.Adapters[1] with { Addresses = new HashSet<IPAddress> { ip } };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => c.EvaluateAsync(true, Phone));
        Assert.Contains("相同的 IPv4", error.Message);
        Assert.Equal(0, f.Writes);
        Assert.Null(f.Load());
    }

    private sealed class Fake : IHotspotNetwork, IHotspotStore
    {
        public bool TargetIsCampus;
        public Action<CampusRoute>? BeforeAdd;
        public bool FailConfirm;
        public bool Elevated { get; set; } = true;
        public bool? SystemProxy = false;
        public HashSet<int> Virtual = [];
        public IReadOnlySet<int> VirtualInterfaces() => Virtual;
        public bool HasSystemProxy() => SystemProxy ?? throw new IOException("proxy settings unavailable");
        public bool Portal = true, FailSave, FailRead, FailDelete, FailRestore, FailCreate, IgnoreV6;
        public int Preferred = 11;
        public Func<string, int>? ResolveRoute;
        public int AdapterChecks;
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
            if (FailSave || (FailConfirm && plan is { PendingRoute: null, Routes.Count: > 0 })) throw new IOException();
            Json = plan == null ? null : JsonSerializer.Serialize(plan);
        }
        public IReadOnlyList<HotspotLink> Links() => Adapters;
        public (int Index, string Name)? ConnectedAdapter(string id)
        {
            AdapterChecks++;
            var link = Adapters.Find(l => l.Id == id);
            return link == null ? null : (link.Index, link.Name);
        }
        public Task<bool> IsCampusAsync(HotspotLink l, CancellationToken ct) => Task.FromResult(Portal && (l.Id == Campus || (l.Id == Phone && TargetIsCampus)));
        public int BestInterface(string dest)
        {
            if (ResolveRoute != null) return ResolveRoute(dest);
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
        public bool HasRoute(CampusRoute route) => route.AppliedMetric == null
            ? Routes.Any(r => (r with { AppliedMetric = null }) == route)
            : Routes.Contains(route);
        public void AddRoute(CampusRoute route)
        {
            Assert.Equal(route, Load()!.PendingRoute);
            BeforeAdd?.Invoke(route);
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
    public async Task UsbReconnectCanLeaveBothFamiliesOnPhoneAfterRestoring()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        Assert.Null(c.CheckAfterStop(Phone));
        await c.EvaluateAsync(true, Phone);
        Assert.Null(c.CheckAfterStop(Phone));
        Assert.Equal(0, f.AdapterChecks);
        // Windows now prefers the USB adapter regardless of our temporary metric.
        f.Adapters[1] = f.Adapters[1] with { Index = 18 };
        f.ResolveRoute = _ => 18;
        await c.EvaluateAsync(false, Phone);
        Assert.Empty(f.Routes);
        Assert.Null(f.Json);
        var writes = f.Writes;
        var risk = c.CheckAfterStop(Other);
        Assert.NotNull(risk);
        Assert.Contains("IPv4 和 IPv6", risk.Message);
        Assert.Contains("USB Ethernet", risk.Message);
        Assert.Equal(risk, c.CheckAfterStop(Other));
        f.ResolveRoute = _ => 7;
        Assert.Null(c.CheckAfterStop(Other));
        Assert.Equal(writes, f.Writes);
    }

    [Theory]
    [InlineData("1.1.1.1", "IPv4", "IPv6")]
    [InlineData("8.8.8.8", "IPv4", "IPv6")]
    [InlineData("2606:4700:4700::1111", "IPv6", "IPv4")]
    [InlineData("2001:4860:4860::8888", "IPv6", "IPv4")]
    public void AnyPublicSampleThroughPhoneWarnsOnlyForAffectedFamily(string dest, string family, string other)
    {
        var f = new Fake { ResolveRoute = d => d == dest ? 11 : 7 };
        var risk = new HotspotController(f, f).CheckAfterStop(Phone, explicitStop: true);
        Assert.NotNull(risk);
        Assert.Contains(family, risk.Message);
        Assert.DoesNotContain(other, risk.Message);
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public async Task UnpluggedPhoneDoesNotWarnEvenIfItsIndexWasReused()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.Adapters[1] = f.Adapters[1] with { Id = Other };
        await c.EvaluateAsync(true, Phone, allowMissingTarget: true);
        Assert.Null(c.CheckAfterStop(Phone));
        Assert.Null(f.Json);
    }

    [Fact]
    public async Task StopCheckDistinguishesNoRouteFromLookupFailureAndKeepsKnownRisk()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.ResolveRoute = _ => throw new IOException("route lookup failed");
        c.Restore();
        Assert.Contains("未能确认", c.CheckAfterStop(Phone)!.Title);
        Assert.Null(f.Json);
        f.ResolveRoute = d => d.Contains(':') ? 11 : throw new IOException();
        Assert.Contains("IPv6", c.CheckAfterStop(Phone)!.Message);
        f.ResolveRoute = d => d.Contains(':') ? throw new System.ComponentModel.Win32Exception(1168) : 7;
        Assert.Null(c.CheckAfterStop(Phone));
    }

    [Fact]
    public async Task CampusLossWarnsEvenWhenAutomaticReapplyFails()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.Adapters.RemoveAt(0);
        f.ResolveRoute = _ => 11;
        await Assert.ThrowsAsync<HotspotNetworkNotReadyException>(() =>
            c.EvaluateAsync(true, Phone, allowMissingTarget: true));
        Assert.Null(f.Json);
        Assert.Contains("手机流量", c.CheckAfterStop(Phone)!.Title);
    }

    [Fact]
    public async Task FailedRestoreIsNotReportedAsSuccessfulStop()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.FailRestore = true;
        Assert.Throws<InvalidOperationException>(() => c.Restore());
        Assert.NotNull(f.Json);
        Assert.Null(c.CheckAfterStop(Phone));
        f.FailRestore = false;
        Assert.True(c.Restore());
        Assert.NotNull(c.CheckAfterStop(Phone));
    }

    [Fact]
    public async Task ReapplyingDoesNotWarnAboutTemporaryRestore()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.Adapters[1] = f.Adapters[1] with { Name = "Reconnected", Gateway = "192.168.42.2" };
        await c.EvaluateAsync(true, Phone);
        Assert.NotNull(c.Active);
        Assert.Null(c.CheckAfterStop(Phone));
        Assert.Equal(0, f.AdapterChecks);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("repair")]
    public async Task CliUsesOriginalPhoneEvenIfSelectionChanged(string action)
    {
        var f = new Fake();
        await HotspotCommands.RunAsync("start", Phone, f, f);
        var result = await HotspotCommands.RunAsync(action, Other, f, f);
        Assert.Contains("已还原", result);
        Assert.Contains("IPv6", result);
        Assert.Contains("手机流量", result);
        Assert.Null(f.Json);
    }

    [Fact]
    public void OldRestorePlanWithoutTargetUsesSelectedAdapter()
    {
        var f = new Fake { Json = """{"Routes":[],"Metrics":[]}""" };
        var c = new HotspotController(f, f);
        Assert.True(c.Restore());
        Assert.Contains("IPv6", c.CheckAfterStop(Phone)!.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task StartRemindsOnlyWhenSystemProxyIsDetected(bool? proxy)
    {
        var f = new Fake { SystemProxy = proxy };
        var message = await HotspotCommands.RunAsync("start", Phone, f, f);
        Assert.Contains("USB Ethernet", message);
        if (proxy == true)
            Assert.Contains("代理可能复用旧连接", message);
        else
            Assert.Equal("已分流到 USB Ethernet。", message);
        Assert.NotNull(f.Load());
    }

    [Fact]
    public void ActivationChecksProxyAgainAfterSettingsChange()
    {
        var f = new Fake { SystemProxy = true };
        const string message = "公网 IPv4 → USB Ethernet，IPv6 → 校园网。";
        Assert.Contains("代理可能复用旧连接", HotspotCommands.WithProxyReminder(message, f));
        f.SystemProxy = false;
        Assert.Equal(message, HotspotCommands.WithProxyReminder(message, f));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("2001:4860:4860::8888")]
    public async Task TunOnOnePublicRouteBlocksRepeatedWritesAndClearsWhenReleased(string sample)
    {
        var f = new Fake { Virtual = [100], ResolveRoute = ip => ip == sample ? 100 : 7 };
        var c = new HotspotController(f, f);
        for (int i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                c.EvaluateAsync(true, Phone, allowMissingTarget: true));
            Assert.Contains("虚拟网卡", error.Message);
            Assert.Null(c.Active);
            Assert.Null(f.Json);
            Assert.Equal(0, f.Writes);
        }
        var warning = c.CheckAfterStop(Phone, explicitStop: true);
        Assert.Contains("虚拟网卡", warning!.Message);
        Assert.Contains("USB Ethernet", warning.Message);
        f.ResolveRoute = _ => 7;
        Assert.Null(c.CheckAfterStop(Phone));
        // A running virtual adapter alone must not block a split.
        f.ResolveRoute = null;
        await c.EvaluateAsync(true, Phone, allowMissingTarget: true);
        Assert.NotNull(c.Active);
    }

    [Fact]
    public async Task TunTakingOverActiveSplitRestoresOnceAndPreservesKnownPhoneRisk()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        f.Virtual.Add(100);
        f.ResolveRoute = ip => ip.Contains(':') ? 100 : 11;
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.EvaluateAsync(true, Phone));
        Assert.Null(c.Active);
        Assert.Null(f.Json);
        Assert.Empty(f.Routes);
        Assert.Equal(new Metric(25, true), f.V4Metric);
        Assert.Equal(new Metric(53, false), f.V6Metric);
        Assert.Contains("IPv4", c.CheckAfterStop(Phone)!.Message);
        int writes = f.Writes;
        f.ResolveRoute = _ => 100;
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.EvaluateAsync(true, Phone));
        Assert.Equal(writes, f.Writes);
        Assert.Contains("虚拟网卡", c.CheckAfterStop(Phone)!.Message);
        f.Adapters.RemoveAt(1);
        Assert.Null(c.CheckAfterStop(Phone));
    }

    [Theory]
    [InlineData(AddressFamily.InterNetwork)]
    [InlineData(AddressFamily.InterNetworkV6)]
    public async Task SecondSampleOnWrongAdapterRequiresMetricChange(AddressFamily family)
    {
        var f = new Fake { V6Metric = new(25, true) };
        f.ResolveRoute = ip => ip switch
        {
            "8.8.8.8" when family == V4 && f.V4Metric.Value != 9000 => 7,
            "2001:4860:4860::8888" when family == V6 && f.V6Metric.Value != 1 => 11,
            "1.1.1.1" or "8.8.8.8" => 11,
            _ => 7
        };
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        Assert.NotNull(c.Active);
        Assert.Equal(family, Assert.Single(f.Load()!.Metrics).Family);
        int writes = f.Writes;
        await c.EvaluateAsync(true, Phone);
        Assert.Equal(writes, f.Writes);
        c.Restore();
        Assert.Equal(new Metric(25, true), f.V4Metric);
        Assert.Equal(new Metric(25, true), f.V6Metric);
        Assert.Empty(f.Routes);
        Assert.Null(f.Load());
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
        await Assert.ThrowsAsync<HotspotNetworkNotReadyException>(() => c.EvaluateAsync(true, Phone));
        Assert.Null(c.Active);
        Assert.Equal(new Metric(33, false), f.V4Metric);
        Assert.Empty(f.Routes);
    }

    [Fact]
    public async Task MissingCampusPortalCannotApplyEvenIfBothLinksAreDualStack()
    {
        var f = new Fake { Portal = false };
        await Assert.ThrowsAsync<HotspotNetworkNotReadyException>(() => new HotspotController(f, f).EvaluateAsync(true, Phone));
        Assert.Equal(0, f.Writes);
        Assert.Null(f.Json);
    }

    [Fact]
    public async Task ResumeRetriesWhileCampusIsUnavailableAndKeepsRiskVisible()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        var recovery = new HotspotRecovery();
        recovery.Begin(0);
        var campus = f.Adapters[0];
        f.Adapters.RemoveAt(0);
        f.ResolveRoute = _ => 11;
        var error = await Assert.ThrowsAsync<HotspotNetworkNotReadyException>(() =>
            c.EvaluateAsync(true, Phone, allowMissingTarget: true));
        Assert.Null(f.Load());
        Assert.Contains("手机流量", c.CheckAfterStop(Phone)!.Message);
        Assert.Equal(RecoveryDecision.Retry, recovery.Check(500, c.Active != null, error));
        Assert.True(recovery.Pending);

        f.Adapters.Insert(0, campus);
        f.ResolveRoute = null;
        await c.EvaluateAsync(true, Phone, allowMissingTarget: true);
        Assert.NotNull(c.Active);
        Assert.Null(c.CheckAfterStop(Phone));
        Assert.Equal(RecoveryDecision.Normal, recovery.Check(5400, c.Active != null));
        Assert.False(recovery.Pending);
        Assert.Equal(RecoveryDecision.Normal, recovery.Check(11_000, false, error));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoveryDeadlineReportsOnceEvenAfterRepeatedNetworkChanges(bool phoneMissing)
    {
        var recovery = new HotspotRecovery();
        var error = phoneMissing ? null : new HotspotNetworkNotReadyException("campus offline");
        Assert.Equal(RecoveryDecision.Normal, recovery.Check(0, false, error));
        recovery.Begin(100);
        foreach (long now in new[] { 2600, 5100, 7600, 10_099 })
            Assert.Equal(RecoveryDecision.Retry, recovery.Check(now, false, error));
        Assert.Equal(RecoveryDecision.Report, recovery.Check(10_100, false, error));
        Assert.False(recovery.Pending);
        Assert.Equal(RecoveryDecision.Normal, recovery.Check(10_101, false, error));
    }

    [Fact]
    public void ManualActionCancelsRecoveryAndMissingRouteCanRetry()
    {
        var recovery = new HotspotRecovery();
        recovery.Begin(0);
        var error = new System.ComponentModel.Win32Exception(1231);
        Assert.Equal(RecoveryDecision.Retry, recovery.Check(500, false, error));
        recovery.Cancel();
        Assert.Equal(RecoveryDecision.Normal, recovery.Check(800, false, error));
        Assert.False(recovery.Pending);
    }

    [Fact]
    public async Task FailedRestoreDuringWakeIsReportedImmediately()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        var recovery = new HotspotRecovery();
        recovery.Begin(0);
        f.FailRestore = true;
        f.Adapters.RemoveAt(0);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            c.EvaluateAsync(true, Phone, allowMissingTarget: true));
        Assert.Equal(RecoveryDecision.Report, recovery.Check(300, false, error));
        Assert.False(recovery.Pending);
        Assert.NotNull(f.Load());
    }

    [Theory]
    [InlineData("172.18.0.0")]
    [InlineData("210.45.0.0")]
    public async Task FirstAddFailureNeverDeletesAnExternalRoute(string network)
    {
        var f = new Fake();
        var external = new CampusRoute(Campus, network, "172.18.0.1", 1);
        f.BeforeAdd = _ =>
        {
            f.Routes.Add(external);
            throw new IOException("concurrent route change");
        };
        var c = new HotspotController(f, f);
        await Assert.ThrowsAsync<IOException>(() => c.EvaluateAsync(true, Phone));
        Assert.Equal(external, Assert.Single(f.Routes));
        Assert.Null(f.Json);
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public async Task FailedConfirmationRollsBackTheSuccessfulNativeAdd()
    {
        var f = new Fake { FailConfirm = true };
        var c = new HotspotController(f, f);
        await Assert.ThrowsAsync<IOException>(() => c.EvaluateAsync(true, Phone));
        Assert.Empty(f.Routes);
        Assert.Null(f.Load());
    }

    [Fact]
    public void CrashDuringAddRestoresConfirmedRoutesOnly()
    {
        var f = new Fake();
        var confirmed = new CampusRoute(Campus, "172.18.0.0", "172.18.0.1", 1);
        var pending = confirmed with { Network = "210.45.0.0" };
        f.Routes.UnionWith([confirmed, pending]);
        f.Save(new RestorePlan([], [confirmed], Phone, pending));
        var c = new HotspotController(f, f);
        var error = Assert.Throws<InvalidOperationException>(() => c.Restore());
        Assert.Contains("210.45.0.0", error.Message);
        Assert.Equal(pending, Assert.Single(f.Routes));
        Assert.Null(f.Load());
        Assert.False(c.Restore());
    }

    [Fact]
    public async Task ReplacementWithChangedRouteMetricSurvivesStop()
    {
        var f = new Fake();
        var c = new HotspotController(f, f);
        await c.EvaluateAsync(true, Phone);
        var original = f.Routes.First();
        var replacement = original with { AppliedMetric = 77 };
        f.Routes.Remove(original);
        f.Routes.Add(replacement);
        c.Restore();
        Assert.Equal(replacement, Assert.Single(f.Routes));
        Assert.Null(f.Json);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TargetThatAlsoReachesCampusPortalCannotBeExempted(bool hasV6)
    {
        var f = new Fake { TargetIsCampus = true };
        f.Adapters[1] = f.Adapters[1] with { HasV6Gateway = hasV6 };
        var c = new HotspotController(f, f);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            c.EvaluateAsync(true, Phone, automatic: true));
        Assert.Contains("所选热点网卡", error.Message);
        Assert.Null(c.Active);
        Assert.Null(f.Json);
        Assert.Equal(0, f.Writes);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("diag")]
    public async Task DiagnosticsCoverEveryVerificationSampleEvenAfterLookupErrors(string action)
    {
        var f = new Fake { ResolveRoute = ip => ip switch
        {
            "8.8.8.8" => throw new IOException("unavailable"),
            "2001:4860:4860::8888" => 11,
            _ => 7
        }};
        var result = await HotspotCommands.RunAsync(action, Phone, f, f);
        foreach (var ip in new[] { "1.1.1.1", "8.8.8.8", "2606:4700:4700::1111", "2001:4860:4860::8888",
                     "172.18.3.3", "172.18.2.2", "210.45.0.1" })
            Assert.Contains(ip + " → ", result);
        Assert.Contains("8.8.8.8 → unavailable", result);
        Assert.Contains("2001:4860:4860::8888 → [11]", result);
        Assert.Equal(0, f.Writes);
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("stop")]
    [InlineData("gateway")]
    [InlineData("unplug")]
    [InlineData("campus")]
    [InlineData("manual")]
    public async Task RecoveryOnlyExemptsConfirmedPhoneUntilExpiryOrIdentityChange(string scenario)
    {
        var f = new Fake();
        var address = IPAddress.Parse("192.168.42.10");
        f.Adapters[1] = f.Adapters[1] with { Addresses = new HashSet<IPAddress> { address } };
        var c = new HotspotController(f, f);
        var acc = new FlowAccumulator();
        long second = 10;
        c.AccountingChanged += (link, recovering) => acc.SetHotspot(link, recovering, second * Stopwatch.Frequency);
        await c.EvaluateAsync(true, Phone);
        second = 12;
        f.Adapters.RemoveAt(0);
        f.ResolveRoute = _ => 11;
        await Assert.ThrowsAsync<HotspotNetworkNotReadyException>(() =>
            c.EvaluateAsync(true, Phone, allowMissingTarget: true, automatic: scenario != "manual"));
        Assert.Null(c.Active);
        Assert.NotNull(c.CheckAfterStop(Phone));
        second = 15;
        switch (scenario)
        {
            case "expiry":
                await Assert.ThrowsAsync<HotspotNetworkNotReadyException>(() =>
                    c.EvaluateAsync(true, Phone, allowMissingTarget: true, automatic: true));
                break;
            case "stop":
                await c.EvaluateAsync(false, Phone);
                break;
            case "gateway":
                f.Adapters[0] = f.Adapters[0] with { Gateway = "192.168.42.2" };
                await Assert.ThrowsAsync<HotspotNetworkNotReadyException>(() =>
                    c.EvaluateAsync(true, Phone, automatic: true));
                break;
            case "unplug":
                f.Adapters.Clear();
                await c.EvaluateAsync(true, Phone, allowMissingTarget: true, automatic: true);
                break;
            case "campus":
                f.TargetIsCampus = true;
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    c.EvaluateAsync(true, Phone, automatic: true));
                break;
        }
        var map = new InterfaceMap([(new InterfaceInfo(11, "USB", "USB", InterfaceKind.Physical), [address])]);
        var config = new Config.AppConfig();
        var agg = new Aggregator(config.ToClassifierOptions(out _));
        var key = new FlowKey(101, NetDirection.Recv, false, BitConverter.ToUInt32(address.GetAddressBytes()), 0x01010101);
        acc.Add(14, key, 10000);
        acc.Add(16, key, 1000);
        acc.Add(22, key, 100);
        var result = agg.AddSecond(acc.Take(22), map, new SimpleResolver(), 22);
        Assert.Equal(scenario switch { "manual" => 11100, "expiry" => 100, _ => 1100 },
            BillingRules.BilledDown(result.Traffic, config));
        Assert.Equal(11100, result.Traffic.V4(NetDirection.Recv));
    }

    private sealed class SimpleResolver : IProcessResolver
    {
        public ProcessIdentity Resolve(uint pid, long second) => ProcessNaming.Unknown(pid);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ColdStartReportsRestoreAndTunErrorsOnce(bool restore)
    {
        var f = new Fake();
        if (restore)
        {
            await new HotspotController(f, f).EvaluateAsync(true, Phone);
            f.FailRestore = true;
        }
        else
        {
            f.Virtual.Add(100);
            f.ResolveRoute = _ => 100;
        }
        var c = new HotspotController(f, f);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            c.EvaluateAsync(true, Phone, allowMissingTarget: true, automatic: true));
        Assert.True(HotspotAction.Check.ShouldNotifyFailure(error, false, false, false, RecoveryDecision.Normal));
        Assert.False(HotspotAction.Check.ShouldNotifyFailure(error, false, false, true, RecoveryDecision.Normal));
        Assert.True(HotspotAction.Apply.ShouldNotifyFailure(error, false, false, true, RecoveryDecision.Normal));
        Assert.Equal(restore, f.Load() != null);
    }

    [Fact]
    public void BackgroundWaitIsQuietButPersistentOrRiskyLossIsVisible()
    {
        var error = new HotspotNetworkNotReadyException("campus disconnected");
        Assert.False(HotspotAction.Check.ShouldNotifyFailure(error, false, false, false, RecoveryDecision.Normal));
        Assert.True(HotspotAction.Check.ShouldNotifyFailure(error, true, false, false, RecoveryDecision.Normal));
        Assert.True(HotspotAction.Check.ShouldNotifyFailure(error, false, true, false, RecoveryDecision.Normal));
        Assert.False(HotspotAction.Check.ShouldNotifyFailure(error, true, true, false, RecoveryDecision.Retry));
        Assert.True(HotspotAction.Check.ShouldNotifyFailure(error, false, false, true, RecoveryDecision.Report));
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
