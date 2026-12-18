using System.Drawing;
using V6Meter.Core.Config;
using V6Meter.Core.Formatting;

namespace V6Meter.App.Ui;

/// <summary>The red accent describes IPv4, never the combined or upload rate.</summary>
internal readonly record struct TaskbarReadout(string First, string? Second, bool Protocols, bool Highlight)
{
    public static TaskbarReadout Create(long v4Down, long v6Down, long upload, bool hot, WidgetLayout layout) =>
        layout switch
        {
            WidgetLayout.Transfer => new("↓ " + ByteFormat.Rate(v4Down + v6Down),
                "↑ " + ByteFormat.Rate(upload), false, false),
            WidgetLayout.Total => new("↑↓ " + ByteFormat.Rate(v4Down + v6Down + upload), null, false, false),
            _ => new(ByteFormat.Rate(v4Down), ByteFormat.Rate(v6Down), true, hot),
        };
}

internal static class FullscreenRules
{
    // Use the client area on the foreground window's monitor, not the outer frame
    // (which can extend past the display edges for a maximized window).
    public static bool IsFullscreen(string windowClass, bool maximizedWithCaption, Rectangle client,
        Rectangle monitor, bool exclusive) =>
        windowClass is not ("" or "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
        && !maximizedWithCaption && (exclusive || (!monitor.IsEmpty && client.Contains(monitor)));
}
