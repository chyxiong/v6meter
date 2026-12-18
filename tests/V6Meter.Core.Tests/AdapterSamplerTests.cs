using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using V6Meter.Core.Aggregation;
using V6Meter.Core.Interfaces;

namespace V6Meter.Core.Tests;

public sealed class AdapterSamplerTests
{
    private static readonly InterfaceInfo Lan = new(7, "WLAN", "", InterfaceKind.Physical);
    private static readonly InterfaceInfo Tun = new(9, "Tunnel", "", InterfaceKind.Virtual);
    private static readonly InterfaceMap Both = new([(Lan, [IPAddress.Parse("192.168.1.2")]),
        (Tun, [IPAddress.Parse("198.18.0.1")])]);

    private sealed class Source
    {
        private readonly Dictionary<int, IfCounters.MibIfRow2> _rows = new();

        public void Set(int index, ulong down, ulong up, Guid id = default, bool connected = true) =>
            _rows[index] = new IfCounters.MibIfRow2
            {
                InterfaceGuid = id,
                InOctets = down,
                OutOctets = up,
                OperStatus = (int)(connected ? OperationalStatus.Up : OperationalStatus.Down),
            };

        public bool Read(int index, out IfCounters.MibIfRow2 row) => _rows.TryGetValue(index, out row);
    }

    private static long At(double seconds) => (long)(seconds * Stopwatch.Frequency);

    [Fact]
    public void VirtualRatesAreVisibleButOnlyPhysicalBytesReachTheEstimator()
    {
        var source = new Source();
        var sampler = new AdapterSampler(source.Read);
        source.Set(7, 1_000, 500);
        source.Set(9, 500, 200);
        var baseline = sampler.Capture(Both, out var first, At(1));
        Assert.All(baseline, r => Assert.Equal((0L, 0L), (r.Down, r.Up)));
        source.Set(7, 4_000, 800);
        source.Set(9, 3_500, 500);
        var rates = sampler.Capture(Both, out var second, At(2.5));
        Assert.Equal([new AdapterRate(7, "WLAN", InterfaceKind.Physical, 2000, 200),
            new AdapterRate(9, "Tunnel", InterfaceKind.Virtual, 2000, 200)], rates);
        Assert.Single(second);
        var reconciler = new Reconciler();
        reconciler.Update(first, new Dictionary<int, InterfaceBytes>());
        var deltas = reconciler.Update(second, new Dictionary<int, InterfaceBytes>());
        Assert.Equal((3000L, 300L), (deltas.NicIn, deltas.NicOut));
    }

    [Fact]
    public void CounterDropResumeLongGapAndReconnectAllNeedFreshBaselines()
    {
        var source = new Source();
        var sampler = new AdapterSampler(source.Read);
        (long, long) Rates(int second, ulong received, ulong sent)
        {
            source.Set(7, received, sent);
            var rate = Assert.Single(sampler.Capture(Both, out _, At(second)));
            return (rate.Down, rate.Up);
        }

        Assert.Equal((0L, 0L), Rates(0, 100, 100));
        Assert.Equal((10L, 50L), Rates(1, 110, 150));
        Assert.Equal((0L, 0L), Rates(2, 70, 200));
        Assert.Equal((0L, 0L), Rates(3, 200, 120));
        sampler.Invalidate();
        Assert.Equal((0L, 0L), Rates(4, 900, 900));
        Assert.Equal((0L, 0L), Rates(180, 1300, 1200));
        Assert.Equal((20L, 10L), Rates(181, 1320, 1210));
        source.Set(7, 1400, 1210, connected: false);
        Assert.Empty(sampler.Capture(Both, out _, At(182)));
        Assert.Equal((0L, 0L), Rates(183, 3000, 1800));
        Assert.Empty(sampler.Capture(InterfaceMap.Empty, out _, At(184)));
        Assert.Equal((0L, 0L), Rates(185, 3500, 2200));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PhysicalDeltasRestartAfterDisconnectEvenIfIndexIsReused(bool replaceAdapter)
    {
        var source = new Source();
        var sampler = new AdapterSampler(source.Read);
        var reconciler = new Reconciler();
        var id = Guid.NewGuid();
        ReconcileBytes Tick(int second)
        {
            sampler.Capture(Both, out var physical, At(second));
            return reconciler.Update(physical, new Dictionary<int, InterfaceBytes>());
        }

        source.Set(7, 1_000_000, 500_000, id);
        Tick(1);
        source.Set(7, 0, 0, id, connected: false);
        Assert.Equal(default, Tick(2));
        if (replaceAdapter) id = Guid.NewGuid();
        source.Set(7, 1_000_000, 500_000, id);
        Assert.Equal(default, Tick(3));
        source.Set(7, 1_000_120, 500_045, id);
        Assert.Equal(new ReconcileBytes(120, 45, 0, 0), Tick(4));
        Assert.Equal(new ReconcileBytes(120, 45, 0, 0), reconciler.Total);
    }

    [Fact]
    public void RecycledIndexDoesNotSubtractAnUnrelatedPhysicalCounter()
    {
        var source = new Source();
        var sampler = new AdapterSampler(source.Read);
        source.Set(7, 200, 100, Guid.NewGuid());
        sampler.Capture(Both, out _, At(1));
        var id = Guid.NewGuid();
        source.Set(7, 2_000_000_000, 10_000, id);
        Assert.Equal(0, Assert.Single(sampler.Capture(Both, out var physical, At(2))).Down);
        Assert.Empty(physical);
        source.Set(7, 2_000_000_100, 10_005, id);
        Assert.Equal(100, Assert.Single(sampler.Capture(Both, out physical, At(3))).Down);
        Assert.Single(physical);
    }

    [Fact]
    public void LoopbackAndUnaddressedPhysicalSwitchPortsAreExcluded()
    {
        var source = new Source();
        foreach (int index in new[] { 1, 7, 9, 11 }) source.Set(index, 10, 10);
        var sampler = new AdapterSampler(source.Read);
        var host = new InterfaceInfo(11, "vEthernet", "", InterfaceKind.Physical, IsHyperVExternal: true);
        var loop = new InterfaceInfo(1, "loop", "", InterfaceKind.Loopback);
        var map = new InterfaceMap([(Lan, []), (host, [IPAddress.Parse("10.1.0.9")]), (Tun, []),
            (loop, [IPAddress.Loopback])]);
        Assert.Equal([11, 9], sampler.Capture(map, out var physical, At(1)).Select(r => r.Index));
        Assert.Equal([11], physical.Keys);
    }
}
