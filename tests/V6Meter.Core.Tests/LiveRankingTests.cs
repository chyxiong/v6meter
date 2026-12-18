using V6Meter.Core.Aggregation;
using V6Meter.Core.Etw;
using V6Meter.Core.Model;

namespace V6Meter.Core.Tests;

public class LiveRankingTests
{
    private static ProcessRow Row(string key, long v4, long v6, long previous = 0)
    {
        var sample = new TrafficCounters();
        sample.Add(TrafficCategory.V4Billed, NetDirection.Recv, v4);
        sample.Add(TrafficCategory.V6, NetDirection.Recv, v6);
        var total = sample.Clone();
        total.Add(TrafficCategory.V4Billed, NetDirection.Recv, previous);
        return new(new(key, key, null), sample, total);
    }

    [Fact]
    public void LiveCombinesBothFamiliesBeforeLimitingAndIgnoresLifetimeBytes()
    {
        ProcessRow[] rows = [Row("idle", 0, 0, 1L << 32), Row("v4", 1024, 0), Row("both", 700, 700), Row("small", 0, 1)];
        Assert.Equal(["both", "v4", "small"], ProcessRanking.Live(rows).Select(p => p.Identity.Key));
        Assert.Equal("both", Assert.Single(ProcessRanking.Live(rows, 1)).Identity.Key);
        Assert.Equal("idle", Assert.Single(ProcessRanking.Visible(rows)).Identity.Key);
    }

    [Fact]
    public void UploadOnlyAndVirtualCopyDoNotMakeAProcessAnActiveDownload()
    {
        var p = Row("copy", 0, 0);
        p.LastSecond.Add(TrafficCategory.Virtual, NetDirection.Recv, 8000);
        p.LastSecond.Add(TrafficCategory.V4Billed, NetDirection.Send, 8000);
        Assert.Empty(ProcessRanking.Live([p]));
    }

    [Fact]
    public void LiveTiesAreStableAcrossRefreshes()
    {
        var rows = Enumerable.Range(0, 25).Select(i => Row($"{i:00}", 1, 0)).ToArray();
        Assert.Equal(ProcessRanking.MaxRows, ProcessRanking.Live(rows).Count);
        Assert.Equal(ProcessRanking.Live(rows), ProcessRanking.Live(rows.Reverse()));
    }
}
