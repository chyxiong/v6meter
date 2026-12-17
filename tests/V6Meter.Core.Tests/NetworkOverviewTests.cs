using System.ComponentModel;
using System.Net;
using V6Meter.Core.Aggregation;
using V6Meter.Core.Campus;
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
