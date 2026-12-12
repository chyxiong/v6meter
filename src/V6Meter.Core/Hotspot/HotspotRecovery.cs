using System.ComponentModel;

namespace V6Meter.Core.Hotspot;

internal sealed class HotspotNetworkNotReadyException(string message) : InvalidOperationException(message);

internal enum RecoveryDecision { Normal, Retry, Report }

/// <summary>Only automatic splits active at sleep get a short grace period for adapter discovery.</summary>
internal sealed class HotspotRecovery
{
    internal const int GraceSeconds = 10;
    private long? _deadline;
    public bool Pending => _deadline.HasValue;

    // Monotonic milliseconds. Address changes must not extend the deadline.
    public void Begin(long now) => _deadline = now + GraceSeconds * 1000;
    public void Cancel() => _deadline = null;

    public RecoveryDecision Check(long now, bool active, Exception? error = null)
    {
        if (_deadline is not long deadline) return RecoveryDecision.Normal;
        if (active && error == null)
        {
            Cancel();
            return RecoveryDecision.Normal;
        }

        // A missing phone is a normal inactive result. A missing campus or route can
        // also be temporary. Never delay a failed restore, permission error or TUN conflict.
        if (now < deadline && error is null or HotspotNetworkNotReadyException
            or Win32Exception { NativeErrorCode: 1168 or 1231 })
            return RecoveryDecision.Retry;

        Cancel();
        return RecoveryDecision.Report;
    }
}
