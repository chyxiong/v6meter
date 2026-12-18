using V6Meter.Core.Aggregation;
using V6Meter.Core.Alerts;
using V6Meter.Core.Hotspot;

namespace V6Meter.Core.Tests;

public class TrayWarningTests
{
    [Fact]
    public void FullscreenDefersFailuresAndDropsResolvedOrSupersededWarnings()
    {
        var queue = new TrayWarnings();
        bool failed = true;
        queue.Set(WarningSource.Hotspot, "restore", "", () => failed);
        queue.Set(WarningSource.Login, "old", "", () => true);
        queue.Set(WarningSource.Login, "current", "", () => true);
        Assert.Null(queue.Take(true, 100));
        failed = false;
        Assert.Equal("current", queue.Take(false, 200)?.Title);
        Assert.Null(queue.Take(true, 5000));
        Assert.Null(queue.Take(false, 10000));
    }

    [Fact]
    public void RestoreWarningComesFirstAndOtherWarningsWaitForTheirOwnSlot()
    {
        var queue = new TrayWarnings();
        queue.Set(WarningSource.Login, "login", "", () => true);
        queue.Set(WarningSource.Hotspot, "restore", "", () => true);
        Assert.Equal("restore", queue.Take(false, 100)?.Title);
        queue.Shown(100);
        Assert.Null(queue.Take(false, 5099));
        Assert.Equal("login", queue.Take(false, 5100)?.Title);
        Assert.Null(queue.Take(false, 10100));
    }

    [Fact]
    public void RetryingRestoreWhileFullscreenPreservesOnlyTheRemainingExitRisk()
    {
        var queue = new TrayWarnings();
        string? error = "restore failed";
        HotspotWarning? risk = new("exit", "phone");
        queue.SetHotspot(() => (error, risk));
        Assert.Null(queue.Take(true, 10));
        error = null;
        Assert.Equal(new TrayWarnings.Warning("exit", "phone"), queue.Take(false, 20));
        Assert.Null(queue.Take(false, 30));
        queue.SetHotspot(() => (error, risk));
        risk = null;
        Assert.Null(queue.Take(false, 40));
    }

    [Fact]
    public void AWarningDoesNotConsumeTheDailyHotspotReminder()
    {
        var queue = new TrayWarnings();
        var usage = new UsageTracker(new DailyUsage(500L << 20, 0, 0, 500L << 20, 0)
            { Day = new DateOnly(2026, 12, 18) });
        queue.Shown(100);
        Assert.False(usage.CheckBudget(500, queue.Muted(false, 101)));
        Assert.False(usage.CheckBudget(500, queue.Muted(true, 6000)));
        Assert.True(usage.CheckBudget(500, queue.Muted(false, 7000)));
        Assert.False(usage.CheckBudget(500, queue.Muted(false, 13000)));
    }
}
