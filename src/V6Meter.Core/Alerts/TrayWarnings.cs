using V6Meter.Core.Hotspot;

namespace V6Meter.Core.Alerts;

internal enum WarningSource { Hotspot, Login, Usage, Preferences, Config, Monitor, Startup }

/// <summary>The tray has a single notification slot. Keep one outstanding warning per source
/// and recheck it before showing it, particularly when leaving a fullscreen session.</summary>
internal sealed class TrayWarnings
{
    internal sealed record Warning(string Title, string Text);
    private readonly SortedDictionary<WarningSource, Func<Warning?>> _pending = [];
    private long _next;

    public void Set(WarningSource source, string title, string text, Func<bool> stillApplies) =>
        _pending[source] = () => stillApplies() ? new(title, text) : null;

    // A successful retry can clear the restoration error while the phone is still the exit.
    public void SetHotspot(Func<(string? Error, HotspotWarning? Risk)> current)
    {
        _pending[WarningSource.Hotspot] = () =>
        {
            var (error, risk) = current();
            if (error == null) return risk == null ? null : new(risk.Title, risk.Message);
            return new("热点分流未生效", risk == null ? error : $"{risk.Message}\n{error}");
        };
    }

    public bool Muted(bool quiet, long now) => quiet || now < _next;
    public void Shown(long now) => _next = now + 5000;

    public Warning? Take(bool quiet, long now)
    {
        if (Muted(quiet, now)) return null;
        while (_pending.Count > 0)
        {
            var (source, resolve) = _pending.First();
            _pending.Remove(source);
            if (resolve() is { } warning) return warning;
        }
        return null;
    }
}
