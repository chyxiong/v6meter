using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using V6Meter.Core.Aggregation;
using V6Meter.Core.Billing;
using V6Meter.Core.Hotspot;
using V6Meter.Core.Etw;
using V6Meter.Core.Interfaces;
using V6Meter.Core.Model;
using V6Meter.Core.Processes;

namespace V6Meter.Core.Tests;

public class AggregatorTests
{
    [Fact]
    public void LateBytesAtAConnectionBoundaryKeepTheirOriginalScope()
    {
        long second = 10 * Stopwatch.Frequency;
        var acc = new FlowAccumulator();
        acc.SetScope(new(UsageNetwork.Ordinary), second);
        acc.SetScope(default, second + 200);
        acc.SetScope(new(UsageNetwork.Campus, Eth.Index), second + 500);
        acc.SetScope(default, second + 900);
        var flow = Flow(100, NetDirection.Recv, "192.168.100.111", "1.1.1.1", 1);
        // One PID and one address, same second, reverse arrival after the closed bucket.
        Assert.Empty(acc.Take(10));
        acc.Add(10, flow.Key, 200, second + 600);
        acc.Add(10, flow.Key, 300, second + 400);
        acc.Add(10, flow.Key, 50000, second + 100);
        var agg = NewAggregator();
        var result = agg.AddSecond(acc.Take(11), Map, Resolver, 11);
        Assert.Equal(50500, result.Traffic.V4(NetDirection.Recv));
        Assert.Equal(50000, agg.OrdinaryTotal.V4(NetDirection.Recv));
        Assert.Equal(200, BillingRules.BilledBytes(agg.CampusTotal, new Config.AppConfig()));
        Assert.Equal(200, result.Campus!.V4(NetDirection.Recv));
        Assert.Equal(200, Assert.Single(agg.Processes).CampusSecond!.V4(NetDirection.Recv));
        agg.AddSecond(acc.Take(12), Map, Resolver, 12);
        Assert.Null(Assert.Single(agg.Processes).CampusSecond);
    }

    [Fact]
    public void SplitNeverAddsHotspotOrThirdInterfaceToCampus()
    {
        const string subnet = "192.168.100.111";
        var phoneIp = IPAddress.Parse("192.168.50.8");
        var phone = new HotspotLink("phone", 8, "USB", "192.168.50.1", true, new HashSet<IPAddress> { phoneIp });
        var scope = new UsageScope(UsageNetwork.Campus, Eth.Index);
        var map = new InterfaceMap([(Eth, [IPAddress.Parse(subnet)]),
            (Eth with { Index = 8 }, [phoneIp]), (Eth with { Index = 9 }, [IPAddress.Parse("10.0.0.3")])]);
        var acc = new FlowAccumulator();
        acc.SetScope(scope, 1);
        acc.SetHotspot(phone, false, 1);
        foreach (var source in new[] { subnet, phoneIp.ToString(), "10.0.0.3" })
            acc.Add(10, Flow(100, NetDirection.Recv, source, "1.1.1.1", 1).Key, 100);
        var agg = NewAggregator();
        var second = agg.AddSecond(acc.Take(10), map, Resolver, 10);
        Assert.Equal(100, second.Traffic.Hotspot(NetDirection.Recv));
        Assert.Equal(100, agg.CampusTotal.V4(NetDirection.Recv));
        Assert.Equal(300, agg.Total.V4(NetDirection.Recv));
        Assert.Equal(0, agg.OrdinaryTotal.V4(NetDirection.Recv));
    }

    [Fact]
    public void ReindexedPhoneKeepsEarlierTrafficOnHotspot()
    {
        var acc = new FlowAccumulator();
        const string local = "192.168.43.10";
        var ip = IPAddress.Parse(local);
        var phone = new HotspotLink("phone", 8, "USB", "192.168.43.1", true, new HashSet<IPAddress> { ip });
        var usb = new InterfaceInfo(8, "USB", "USB", InterfaceKind.Physical);
        acc.SetInterfaces(new InterfaceMap([(usb, [ip])]), 10 * Stopwatch.Frequency);
        acc.SetHotspot(phone, false, 10 * Stopwatch.Frequency);
        var live = new InterfaceMap([(usb with { Index = 18 }, [ip])]);
        acc.SetInterfaces(live, 11 * Stopwatch.Frequency);
        acc.SetHotspot(phone with { Index = 18 }, false, 11 * Stopwatch.Frequency);
        var flow = Flow(100, NetDirection.Recv, local, "1.1.1.1", 6L << 20);
        acc.Add(10, flow.Key, flow.Value, 10 * Stopwatch.Frequency + 1);
        var sec = NewAggregator().AddSecond(acc.Take(10), live, Resolver, 10);
        Assert.Equal(6L << 20, sec.Traffic.Hotspot(NetDirection.Recv));
        Assert.Equal(0, BillingRules.BilledDown(sec.Traffic, new Config.AppConfig()));
        Assert.Equal(6L << 20, sec.EtwByInterface[8].In);
        Assert.False(sec.EtwByInterface.ContainsKey(18));
    }

    [Fact]
    public void MissingEventMapMustNotExemptAnAddressOwnedByAnotherAdapter()
    {
        var acc = new FlowAccumulator();
        const string local = "192.168.100.111";
        var phone = new HotspotLink("phone", 8, "USB", "192.168.100.1", true, new HashSet<IPAddress> { IPAddress.Parse(local) });
        acc.SetHotspot(phone, false, 10 * Stopwatch.Frequency);
        var flow = Flow(100, NetDirection.Recv, local, "1.1.1.1", 1000);
        acc.Add(10, flow.Key, flow.Value);
        var sec = NewAggregator().AddSecond(acc.Take(10), Map, Resolver, 10);
        Assert.Equal(0, sec.Traffic.Hotspot(NetDirection.Recv));
        Assert.Equal(1000, BillingRules.BilledDown(sec.Traffic, new Config.AppConfig()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedAddressMustNotHideASecondUplinkOrImplyHotspotUsage(bool phoneFirst)
    {
        var dup = IPAddress.Parse("10.0.0.2");
        var campus = Eth with { IsUplink = true };
        var phone = new InterfaceInfo(11, "WLAN", "Phone", InterfaceKind.Physical) { IsUplink = true };
        var map = new InterfaceMap([(phoneFirst ? phone : campus, [dup]), (phoneFirst ? campus : phone, [dup])]);
        Assert.True(PublicRoutes.Read(_ => campus.Index).Multiple(map));
        Assert.Equal(2, map.AddressedPhysical.Count);
        Assert.Null(map.Find(dup));
        Assert.True(map.IsLocal(dup));
        var acc = new FlowAccumulator();
        acc.SetInterfaces(map, 1);
        acc.SetHotspot(new("phone", phone.Index, "WLAN", "10.0.0.1", true, new HashSet<IPAddress> { dup }), false, 1);
        var flow = Flow(100, NetDirection.Recv, dup.ToString(), "1.1.1.1", 4000);
        acc.Add(10, flow.Key, flow.Value);
        // Even if the conflict clears before settlement, the earlier bytes are ambiguous.
        var live = new InterfaceMap([(phone, [dup])]);
        var sec = NewAggregator().AddSecond(acc.Take(10), live, Resolver, 10);
        Assert.Equal(0, sec.Traffic.Hotspot(NetDirection.Recv));
        Assert.Equal(4000, BillingRules.BilledDown(sec.Traffic, new Config.AppConfig()));
        Assert.Empty(sec.EtwByInterface);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovingTunDoesNotRebillInnerBytesEvenWhenLate(bool late)
    {
        var acc = new FlowAccumulator();
        const string physical = "192.168.100.111", tun = "192.168.195.91";
        long start = 10 * Stopwatch.Frequency;
        var live = new InterfaceMap([(Eth, [IPAddress.Parse(physical)])]);
        acc.SetInterfaces(Map, start);
        acc.SetInterfaces(live, start + 100);
        if (late) Assert.Empty(acc.Take(10));
        foreach (var addr in new[] { physical, tun })
        {
            var flow = Flow(100, NetDirection.Recv, addr, "1.1.1.1", 6L << 20);
            acc.Add(10, flow.Key, flow.Value, start + 50);
        }
        var sec = NewAggregator().AddSecond(acc.Take(late ? 11 : 10), live, Resolver);
        Assert.Equal(6L << 20, BillingRules.BilledDown(sec.Traffic, new Config.AppConfig()));
        Assert.Equal(6L << 20, sec.Traffic[TrafficCategory.Virtual, NetDirection.Recv]);
        Assert.Equal(6L << 20, sec.EtwByInterface[25].In);
    }

    [Fact]
    public void SameFlowWithTwoOwnersWithinASecondUsesEachMap()
    {
        var acc = new FlowAccumulator();
        const string local = "192.168.195.91";
        long start = 10 * Stopwatch.Frequency;
        var live = new InterfaceMap([(Eth, [IPAddress.Parse(local)])]);
        acc.SetInterfaces(Map, start);
        acc.MarkInterfacesChanged(start + 100);
        acc.MarkInterfacesChanged(start + 200);
        var flow = Flow(100, NetDirection.Recv, local, "1.1.1.1", 1);
        acc.Add(10, flow.Key, 2000, start + 100);
        acc.SetInterfaces(live, start + 300);
        acc.Add(10, flow.Key, 1000, start + 99);
        var sec = NewAggregator().AddSecond(acc.Take(10), live, Resolver);
        Assert.Equal(2000, sec.Traffic[TrafficCategory.V4Billed, NetDirection.Recv]);
        Assert.Equal(1000, sec.Traffic[TrafficCategory.Virtual, NetDirection.Recv]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateAndSkippedBytesUseEventTimeForRecycledPid(bool late)
    {
        var acc = new FlowAccumulator();
        var resolver = new ProcessResolver();
        var t = new DateTime(2026, 10, 10, 1, 0, 0, DateTimeKind.Utc);
        const uint pid = 0xffffffce;
        resolver.OnProcessStart(new(pid, t, @"C:\dummy\old.exe") { TimestampQpc = 100 * Stopwatch.Frequency });
        resolver.OnProcessStart(new(pid, t.AddSeconds(2), @"C:\dummy\new.exe") { TimestampQpc = 102 * Stopwatch.Frequency });
        var flow = Flow(pid, NetDirection.Recv, "192.168.100.111", "1.1.1.1", 1000);
        if (late) acc.Take(101);
        acc.Add(101, flow.Key, flow.Value, 101 * Stopwatch.Frequency + 1);
        acc.Add(102, flow.Key, 2000, 102 * Stopwatch.Frequency + 1);
        var agg = NewAggregator();
        agg.AddSecond(acc.Take(102), Map, resolver, 102);
        Assert.Equal(1000, agg.Processes.Single(p => p.Identity.ExePath == @"C:\dummy\old.exe").Total.V4(NetDirection.Recv));
        Assert.Equal(2000, agg.Processes.Single(p => p.Identity.ExePath == @"C:\dummy\new.exe").Total.V4(NetDirection.Recv));
    }

    private sealed class FakeResolver(Dictionary<uint, ProcessIdentity> ids) : IProcessResolver
    {
        public ProcessIdentity Resolve(uint pid, long second = long.MaxValue) => ids.TryGetValue(pid, out var id) ? id : ProcessNaming.Unknown(pid);
    }

    private static readonly InterfaceInfo Eth = new(7, "以太网", "Realtek", InterfaceKind.Physical);
    private static readonly InterfaceInfo Zt = new(25, "ZeroTier", "ZeroTier Virtual Port", InterfaceKind.Virtual);

    private static readonly InterfaceMap Map = new([
        (Eth, [IPAddress.Parse("192.168.100.111"), IPAddress.Parse("fd00:1::e83")]),
        (Zt, [IPAddress.Parse("192.168.195.91")]),
        (new InterfaceInfo(1, "Loopback", "Software Loopback Interface 1", InterfaceKind.Loopback), [IPAddress.Loopback, IPAddress.IPv6Loopback]),
    ]);

    private static readonly FakeResolver Resolver = new(new()
    {
        [100] = new ProcessIdentity(@"c:\windows\system32\curl.exe", "curl", @"C:\Windows\System32\curl.exe"),
        [200] = new ProcessIdentity(@"c:\clash\verge-mihomo.exe", "verge-mihomo.exe", @"C:\clash\verge-mihomo.exe"),
        [201] = new ProcessIdentity(@"c:\windows\system32\curl.exe", "curl", @"C:\Windows\System32\curl.exe"), // second curl process
    });

    private static UInt128 Raw(string ip)
    {
        Span<byte> b = stackalloc byte[16];
        b.Clear();
        IPAddress.Parse(ip).GetAddressBytes().CopyTo(b);
        return MemoryMarshal.Read<UInt128>(b);
    }

    private static KeyValuePair<FlowKey, long> Flow(uint pid, NetDirection dir, string s, string d, long bytes) =>
        new(new FlowKey(pid, dir, s.Contains(':'), Raw(s), Raw(d)), bytes);

    private static Aggregator NewAggregator() => new(new Config.AppConfig().ToClassifierOptions(out _));

    [Fact]
    public void DelayedFlowsUseTheirOwnHotspotWindowAndKeepCampusAlertsAndTotals()
    {
        var cfg = new Config.AppConfig { BillingCountsUpload = true };
        var agg = NewAggregator();
        const string phone = "192.168.43.10", campus = "192.168.100.111", remote = "101.6.15.130";
        var wlan = new InterfaceInfo(11, "WLAN", "Intel", InterfaceKind.Physical);
        var both = new InterfaceMap([(Eth, [IPAddress.Parse(campus)]), (wlan, [IPAddress.Parse(phone)])]);
        HotspotLink target = new("phone", 11, "WLAN", "192.168.43.1", true, new HashSet<IPAddress> { IPAddress.Parse(phone) });

        // The UI has already stopped the split by the time ETW delivers these buckets.
        var acc = new FlowAccumulator();
        acc.SetHotspot(target, false, 10 * Stopwatch.Frequency);
        acc.SetHotspot(null, false, 12 * Stopwatch.Frequency);
        void Add(long second, KeyValuePair<FlowKey, long> flow) => acc.Add(second, flow.Key, flow.Value);
        Add(9, Flow(100, NetDirection.Recv, campus, remote, 1000));
        Add(10, Flow(100, NetDirection.Recv, phone, remote, 10000));
        Add(10, Flow(100, NetDirection.Send, phone, remote, 500));
        Add(10, Flow(200, NetDirection.Recv, campus, remote, 200));
        agg.AddSecond(acc.Take(9), both, Resolver, 9);
        var second = agg.AddSecond(acc.Take(10), both, Resolver, 10);
        Assert.Equal(200, BillingRules.BilledDown(second.Traffic, cfg));
        Assert.Equal(1200, BillingRules.BilledBytes(agg.Total, cfg));
        Assert.Equal(11200, agg.Total.V4(NetDirection.Recv));
        Assert.Equal(10000, agg.Total[TrafficCategory.V4Hotspot, NetDirection.Recv]);
        Assert.Equal(1000, BillingRules.BilledBytes(agg.Processes.Single(p => p.Identity.DisplayName == "curl").Total, cfg));
        // The unplugged phone address is no longer in the live map.
        Add(11, Flow(100, NetDirection.Recv, phone, remote, 800));
        agg.AddSecond(acc.Take(11), Map, Resolver, 11);
        Assert.Equal(1200, BillingRules.BilledBytes(agg.Total, cfg));
        Add(12, Flow(100, NetDirection.Recv, phone, remote, 100));
        agg.AddSecond(acc.Take(12), both, Resolver, 12);
        Assert.Equal(1300, BillingRules.BilledBytes(agg.Total, cfg));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameFlowAcrossSubsecondSwitchesKeepsItsOriginalBillingEvenWhenLate(bool late)
    {
        var acc = new FlowAccumulator();
        var agg = NewAggregator();
        const string ip = "192.168.43.10";
        var addr = IPAddress.Parse(ip);
        var map = new InterfaceMap([(new InterfaceInfo(11, "USB", "USB", InterfaceKind.Physical), [addr])]);
        var target = new HotspotLink("phone", 11, "USB", "192.168.43.1", true, new HashSet<IPAddress> { addr });
        var e = new KernelNetEvent
        {
            EventId = 11, HeaderPid = 4, Pid = 100, Size = 10000, IsV6 = false, Proto = NetProto.Tcp,
            Direction = NetDirection.Recv, SaddrRaw = Raw(ip), DaddrRaw = Raw("1.1.1.1"), Sport = 1000, Dport = 443
        };
        long start = 10 * Stopwatch.Frequency;
        acc.SetHotspot(target, false, start + 10);
        if (!late) acc.Add(e with { TimestampQpc = start + 15 });
        acc.SetHotspot(null, false, start + 20);
        acc.SetHotspot(target, false, start + 30);
        acc.SetHotspot(null, false, start + 40);
        if (late)
        {
            Assert.Empty(acc.Take(10));
            acc.Add(e with { TimestampQpc = start + 15 });
        }
        acc.Add(e with { TimestampQpc = start + 30, Size = 500 });
        acc.Add(e with { TimestampQpc = start + 20, Size = 100 });
        acc.Add(e with { TimestampQpc = start + 5, Size = 50 });
        var result = agg.AddSecond(acc.Take(11), map, Resolver, 11);
        Assert.Equal(10500, result.Traffic[TrafficCategory.V4Hotspot, NetDirection.Recv]);
        Assert.Equal(150, BillingRules.BilledDown(result.Traffic, new Config.AppConfig()));
        Assert.Equal(10650, result.EtwByInterface[11].In);
    }

    [Fact]
    public void ClassifiesAndSumsPerProcessByExePath()
    {
        var agg = NewAggregator();
        var r = agg.AddSecond([
            Flow(100, NetDirection.Recv, "192.168.100.111", "101.6.15.130", 10_000),
            Flow(201, NetDirection.Recv, "fd00:1::e83", "2402:f000:1:400::2", 20_000),
            Flow(100, NetDirection.Send, "192.168.100.111", "101.6.15.130", 300),
            Flow(100, NetDirection.Recv, "192.168.100.111", "192.168.100.1", 50),
        ], Map, Resolver);

        Assert.Equal(10_000, r.Traffic[TrafficCategory.V4Billed, NetDirection.Recv]);
        Assert.Equal(50, r.Traffic[TrafficCategory.V4Free, NetDirection.Recv]);
        Assert.Equal(20_000, r.Traffic[TrafficCategory.V6, NetDirection.Recv]);
        Assert.Equal(300, r.Traffic[TrafficCategory.V4Billed, NetDirection.Send]);

        var curl = Assert.Single(agg.Processes);
        Assert.Equal(10_050, curl.Total.V4(NetDirection.Recv));
        Assert.Equal(20_000, curl.Total.V6(NetDirection.Recv));
    }

    [Fact]
    public void LoopbackIsDroppedEverywhereAndProxyCarriesTheTraffic()
    {
        var agg = NewAggregator();
        var r = agg.AddSecond([
            Flow(100, NetDirection.Recv, "127.0.0.1", "127.0.0.1", 10_000),          // curl ← local proxy
            Flow(200, NetDirection.Send, "127.0.0.1", "127.0.0.1", 10_000),          // proxy → curl
            Flow(200, NetDirection.Recv, "192.168.100.111", "101.6.15.130", 10_100), // proxy ← internet
        ], Map, Resolver);

        Assert.Equal(0, r.Traffic[TrafficCategory.Loopback, NetDirection.Recv]);
        var proxy = Assert.Single(agg.Processes);
        Assert.Equal("verge-mihomo.exe", proxy.Identity.DisplayName);
        Assert.Equal(10_100, proxy.Total[TrafficCategory.V4Billed, NetDirection.Recv]);
        Assert.Equal(new InterfaceBytes(10_100, 0), r.EtwByInterface[7]);
        Assert.False(r.EtwByInterface.ContainsKey(1));
    }

    [Fact]
    public void LocalEndIsDetectedEvenIfSwapped()
    {
        var agg = NewAggregator();
        var r = agg.AddSecond([Flow(100, NetDirection.Recv, "101.6.15.130", "192.168.100.111", 1000)], Map, Resolver);
        Assert.Equal(1000, r.Traffic[TrafficCategory.V4Billed, NetDirection.Recv]);
        Assert.Equal(0, r.FlowsWithUnknownLocal);
        Assert.Equal(new InterfaceBytes(1000, 0), r.EtwByInterface[7]);
    }

    [Fact]
    public void VirtualInterfaceTrafficIsSeparateAndNotOnPhysicalNic()
    {
        var agg = NewAggregator();
        var r = agg.AddSecond([Flow(100, NetDirection.Recv, "192.168.195.91", "101.6.15.130", 1000)], Map, Resolver);
        Assert.Equal(1000, r.Traffic[TrafficCategory.Virtual, NetDirection.Recv]);
        Assert.Equal(0, r.Traffic.V4(NetDirection.Recv));
        Assert.Equal(new InterfaceBytes(1000, 0), r.EtwByInterface[25]);
        Assert.False(r.EtwByInterface.ContainsKey(7));
    }

    [Fact]
    public void UnknownLocalAddressIsCountedAndReported()
    {
        var agg = NewAggregator();
        var r = agg.AddSecond([Flow(100, NetDirection.Recv, "fd00:1::abcd", "2402:f000:1:400::2", 1000)], Map, Resolver);
        Assert.Equal(1000, r.Traffic.V6(NetDirection.Recv));
        Assert.Equal(1, r.FlowsWithUnknownLocal);
    }

    [Fact]
    public void LastSecondResetsWhileTotalsAccumulate()
    {
        var agg = NewAggregator();
        agg.AddSecond([Flow(100, NetDirection.Recv, "192.168.100.111", "101.6.15.130", 1000)], Map, Resolver);
        agg.AddSecond([], Map, Resolver);
        var curl = Assert.Single(agg.Processes);
        Assert.Equal(0, curl.LastSecond.V4(NetDirection.Recv));
        Assert.Equal(1000, curl.Total.V4(NetDirection.Recv));
        Assert.Equal(1000, agg.Total.V4(NetDirection.Recv));
    }

    [Fact]
    public void TunneledBytesAreTrackedInsideBilled()
    {
        var agg = NewAggregator();
        var r = agg.AddSecond([Flow(100, NetDirection.Recv, "fd00:1::e83", "2002:6506:f82::1", 700)], Map, Resolver);
        Assert.Equal(700, r.Traffic[TrafficCategory.V4Billed, NetDirection.Recv]);
        Assert.Equal(700, r.Traffic.Tunneled(NetDirection.Recv));
        Assert.Equal(700, r.Traffic.V4(NetDirection.Recv));
    }

    [Fact]
    public void FlowAccumulatorSumsPerFlowAndSkipsZeroSize()
    {
        var acc = new FlowAccumulator();
        var e = new KernelNetEvent
        {
            EventId = 11, HeaderPid = 4, Pid = 100, Size = 1440, IsV6 = false, Proto = NetProto.Tcp,
            Direction = NetDirection.Recv, SaddrRaw = Raw("192.168.100.111"), DaddrRaw = Raw("101.6.15.130"), Sport = 1, Dport = 443,
        };
        long t = 1000 * Stopwatch.Frequency; // second 1000
        acc.Add(e with { TimestampQpc = t });
        acc.Add(e with { TimestampQpc = t + Stopwatch.Frequency / 2 });
        acc.Add(e with { TimestampQpc = t, Size = 0 });
        acc.Add(e with { TimestampQpc = t, Sport = 2 }); // ports are not part of the flow key
        Assert.Equal(4320, Assert.Single(acc.Take(1000)).Value);
        Assert.Empty(acc.Take(1001));
        Assert.Equal(3, acc.TotalEvents);
    }

    private static readonly FlowKey KeyA = new(1, NetDirection.Recv, false, 1, 2);
    private static readonly FlowKey KeyB = new(2, NetDirection.Recv, true, 3, 4);

    [Fact]
    public void EventsGoToTheSecondOfTheirTimestampNotOfArrival()
    {
        // Delivered in one late batch, but they happened in two different seconds.
        var acc = new FlowAccumulator();
        acc.Add(10, KeyA, 100);
        acc.Add(11, KeyA, 200);
        acc.Add(10, KeyB, 50);
        var s10 = acc.Take(10);
        Assert.Equal(100, s10[KeyA]);
        Assert.Equal(50, s10[KeyB]);
        Assert.Equal(200, acc.Take(11)[KeyA]);
    }

    [Fact]
    public void LateEventsForAClosedSecondCountInTheNextOne()
    {
        var acc = new FlowAccumulator();
        acc.Add(10, KeyA, 100);
        Assert.Equal(100, acc.Take(10)[KeyA]);
        acc.Add(9, KeyA, 7);   // arrived after second 10 was closed
        acc.Add(10, KeyA, 5);
        acc.Add(11, KeyA, 300);
        var all = acc.Take(11);
        Assert.Equal(312, all.Values.Sum());
        Assert.Equal(7, all[KeyA with { OriginalSecond = 9 }]);
        Assert.Equal(5, all[KeyA with { OriginalSecond = 10 }]);
        Assert.Equal(300, all[KeyA]);
    }

    [Fact]
    public void QuietSecondsAreEmptyAndSkippedSecondsAreMerged()
    {
        var acc = new FlowAccumulator();
        Assert.Empty(acc.Take(5));
        acc.Add(6, KeyA, 1);
        acc.Add(8, KeyA, 2);
        acc.Add(9, KeyA, 4);
        var all = acc.Take(9);
        Assert.Equal(7, all.Values.Sum()); // catching up after a gap includes 6..9
        Assert.Equal(1, all[KeyA with { OriginalSecond = 6 }]);
        Assert.Equal(2, all[KeyA with { OriginalSecond = 8 }]);
        Assert.Equal(4, all[KeyA]);
        Assert.Empty(acc.Take(10));
    }
}
