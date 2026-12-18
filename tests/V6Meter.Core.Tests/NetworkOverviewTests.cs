using System.ComponentModel;
using System.Net;
using V6Meter.App.Ui;
using V6Meter.Core.Aggregation;
using V6Meter.Core.Alerts;
using V6Meter.Core.Campus;
using V6Meter.Core.Config;
using V6Meter.Core.Etw;
using V6Meter.Core.Hotspot;
using V6Meter.Core.Interfaces;
using V6Meter.Core.Model;

namespace V6Meter.Core.Tests;

public sealed class NetworkOverviewTests
{
    private static readonly Split Split = new(
        new("campus", 7, "WLAN", "", true, new HashSet<IPAddress>()),
        new("phone", 9, "USB", "", true, new HashSet<IPAddress>()));

    [Fact]
    public void CampusLossRetriesAreBoundedAndRearmAfterRecovery()
    {
        var s = new CampusRefreshSchedule();
        Assert.Equal(TimeSpan.FromHours(1), s.AfterQuery(true, true));
        Assert.Equal(TimeSpan.FromSeconds(30), s.AfterQuery(false, false));
        Assert.Equal(TimeSpan.FromMinutes(2), s.AfterQuery(false, false));
        Assert.Equal(TimeSpan.FromHours(1), s.AfterQuery(false, false));
        Assert.Equal(TimeSpan.FromHours(1), s.AfterQuery(false, false));
        Assert.Equal(TimeSpan.FromHours(1), s.AfterQuery(true, false)); // recognized login page
        Assert.Equal(TimeSpan.FromSeconds(30), s.AfterQuery(false, false));
        s.NetworkChanged();
        Assert.Equal(TimeSpan.FromSeconds(30), s.AfterQuery(false, false));
        Assert.Equal(TimeSpan.FromHours(1), s.AfterQuery(true, true));
        Assert.Equal(TimeSpan.FromSeconds(30), s.AfterQuery(false, false));
    }

    [Fact]
    public void HistoryShowsOnlyTheLatestMinuteAndLeavesGapsForMissingSamples()
    {
        var history = new RateHistory();
        history.Push(100, 99, 1);
        history.Push(102, 21, 4);
        history.Push(102, 22, 5);
        Assert.Equal(99, history[57]);
        Assert.Equal(0, history[58]);
        Assert.Equal(22, history.Down);
        Assert.Equal(5, history.Up);
        for (int i = 103; i < 160; ++i) history.Push(i, 0, 0);
        Assert.Equal(99, history.Peak);
        history.Push(160, 0, 0);
        Assert.Equal(22, history.Peak);
        history.Push(760, 0, 0);
        Assert.Equal(0, history.Peak);
        Assert.True(history.Changed);
        history.Push(761, 0, 0);
        Assert.False(history.Changed);
    }

    [Theory]
    [InlineData(MeterMode.Admin)]
    [InlineData(MeterMode.User)]
    public void CampusDetectionAndConfirmedRoutesGateTheEntireAlertStreak(MeterMode mode)
    {
        var campus = new InterfaceInfo(7, "WLAN", "", InterfaceKind.Physical) { IsUplink = true };
        var usb = campus with { Index = 9, Name = "USB" };
        var one = new InterfaceMap([(campus, [IPAddress.Parse("10.0.0.2")])]);
        var two = new InterfaceMap([(campus, [IPAddress.Parse("10.0.0.2")]), (usb, [IPAddress.Parse("10.1.0.3")])]);
        var single = PublicRoutes.Read(_ => 7);
        var mixed = PublicRoutes.Read(ip => ip.Contains(':') ? 7 : 9);
        var traffic = new TrafficCounters();
        traffic.Add(TrafficCategory.V4Billed, NetDirection.Recv, 12L << 20);
        var cfg = new AppConfig();
        var a = new RateAlerter(5, 3, TimeSpan.Zero);
        long second = 0;
        void Check(InterfaceMap map, PublicRoutes? routes, CampusState state, bool eligible, bool notify = false,
            Split? split = null, bool recovery = false)
        {
            var network = NetworkView.Create(map, routes, state, split, recovery, traffic);
            var snap = new MeterSnapshot(DateTime.Today, traffic, traffic,
                mode == MeterMode.User ? [] : [new(new("app", "app", null), traffic, traffic)],
                default, default, 0, 0, map, mode) { SampleSecond = ++second };
            Assert.Equal(notify, a.Update(snap, cfg, network.CanAlert) != null);
            Assert.Equal(eligible, a.IsAbove);
        }

        Check(one, single, CampusState.Detected, true);
        Check(one, single, CampusState.Detected, true);
        Check(one, single, CampusState.Undetected, false);
        Check(one, null, CampusState.Detected, false);
        Check(one, PublicRoutes.Read(_ => 0), CampusState.Detected, false);
        Check(two, single, CampusState.Detected, false);
        Check(two, mixed, CampusState.Detected, false);
        Check(two, mixed, CampusState.Checking, false, split: Split);
        Check(two, mixed, CampusState.Undetected, false, split: Split);
        Check(two, mixed, CampusState.Detected, false, split: Split, recovery: true);
        Check(two, single, CampusState.Detected, false, split: Split);
        Check(one, single, CampusState.Detected, true);
        Check(one, single, CampusState.Detected, true);
        Check(one, single, CampusState.Detected, true, notify: true);
        Check(two, mixed, CampusState.Detected, true, notify: true, split: Split);
    }

    [Fact]
    public void DistinguishesCampusLoginUsageAndUnrelatedPrivateHost()
    {
        Assert.Null(CampusPortal.ReadPage("portalid='AH0303797_000'"u8));
        Assert.Equal(4096, CampusPortal.ReadPage("portalid='AH0303797_000';time='1';flow='2';fee='0'"u8)!.ActualFlowBytes);
        Assert.Throws<HttpRequestException>(() => CampusPortal.ReadPage("time='1';flow='2';fee='0'"u8));
    }

    [Fact]
    public void EachProtocolRequiresBothSamplesToConfirmSplit()
    {
        var routes = PublicRoutes.Read(ip => ip.Contains(':') ? 7 : 9);
        Assert.True(routes.Matches(Split));
        Assert.True(routes.Multiple(InterfaceMap.Empty));
        var mixed = PublicRoutes.Read(ip => ip == HotspotController.Internet4 ? 9 : 7);
        Assert.False(mixed.Matches(Split));
        Assert.Equal([9, 7], mixed.V4.Indices);
        Assert.True(mixed.Multiple(InterfaceMap.Empty));
    }

    [Theory]
    [InlineData(1168, true)]
    [InlineData(1231, true)]
    [InlineData(5, false)]
    public void MissingAndUnknownDoNotClaimSecondExit(int error, bool missing)
    {
        var routes = PublicRoutes.Read(ip => ip.Contains(':') ? throw new Win32Exception(error) : 9);
        Assert.Equal(missing, routes.V6.Missing);
        Assert.False(routes.Multiple(InterfaceMap.Empty));
        Assert.False(routes.Matches(Split));
    }

    [Fact]
    public void TwoConnectedGatewaysStillCountWhenOnlyOneIsPreferred()
    {
        var routes = PublicRoutes.Read(_ => 7);
        var first = new InterfaceInfo(7, "WLAN", "", InterfaceKind.Physical) { IsUplink = true };
        var second = first with { Index = 9, Name = "USB" };
        InterfaceMap Map(InterfaceInfo other) => new([(first, [IPAddress.Parse("192.168.1.1")]),
            (other, [IPAddress.Parse("10.0.0.2")])]);
        Assert.True(routes.Multiple(Map(second)));
        Assert.False(routes.Multiple(Map(second with { IsUplink = false })));
        Assert.False(routes.Multiple(Map(second with { Kind = InterfaceKind.Virtual })));
    }

    [Fact]
    public void IdentifiedHotspotIncludesNat64ButNotUnrelatedTraffic()
    {
        var data = new TrafficCounters();
        data.Add(TrafficCategory.V4Billed, NetDirection.Recv, 1000);
        data.Add(TrafficCategory.V6, NetDirection.Recv, 100);
        data.Add(TrafficCategory.V4Hotspot, NetDirection.Recv, 300);
        data.Add(TrafficCategory.V6Nat64Hotspot, NetDirection.Recv, 42);
        data.Add(TrafficCategory.V4Hotspot, NetDirection.Send, 50);
        Assert.Equal(342, data.Hotspot(NetDirection.Recv));
        Assert.Equal(50, data.Hotspot(NetDirection.Send));
        Assert.Equal(1400, ProcessRanking.TotalDown(data));
    }
}
