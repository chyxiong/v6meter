using System.Drawing;
using V6Meter.App.Ui;
using V6Meter.Core.Config;

namespace V6Meter.Core.Tests;

public sealed class TaskbarReadoutTests
{
    [Fact]
    public void OnlyProtocolsHighlightTheIPv4Line()
    {
        var protocols = TaskbarReadout.Create(100, 200, 400, true, WidgetLayout.Protocols);
        Assert.Equal(new TaskbarReadout("100 B/s", "200 B/s", true, true), protocols);
        var transfer = TaskbarReadout.Create(100, 200, 400, true, WidgetLayout.Transfer);
        Assert.Equal(new TaskbarReadout("↓ 300 B/s", "↑ 400 B/s", false, false), transfer);
        var total = TaskbarReadout.Create(100, 200, 400, true, WidgetLayout.Total);
        Assert.Equal(new TaskbarReadout("↑↓ 700 B/s", null, false, false), total);
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    [InlineData("Shell_TrayWnd")]
    [InlineData("Shell_SecondaryTrayWnd")]
    [InlineData("")]
    public void DesktopNeverCountsAsAGame(string name)
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);
        Assert.False(FullscreenRules.IsFullscreen(name, false, monitor, monitor, true));
    }

    [Fact]
    public void SecondaryMonitorClientAreaMustCoverTheScreen()
    {
        var monitor = new Rectangle(-1920, 40, 1920, 1080);
        var workArea = monitor with { Height = 1030 };
        Assert.False(FullscreenRules.IsFullscreen("Browser", false, workArea, monitor, false));
        Assert.False(FullscreenRules.IsFullscreen("Browser", true, monitor, monitor, false));
        Assert.True(FullscreenRules.IsFullscreen("Game", false, monitor, monitor, false));
        Assert.True(FullscreenRules.IsFullscreen("Game", false, workArea, monitor, true));
        Assert.False(FullscreenRules.IsFullscreen("Browser", false, monitor with { X = -1919 }, monitor, false));
    }
}
