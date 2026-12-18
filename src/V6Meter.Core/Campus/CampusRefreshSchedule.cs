namespace V6Meter.Core.Campus;

/// <summary>Retry startup, a new connection or a lost campus portal without polling home networks continuously.</summary>
internal sealed class CampusRefreshSchedule
{
    internal static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan[] Retries = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];
    private int _retry;
    private bool _settling = true;

    public void NetworkChanged()
    {
        _retry = 0;
        _settling = true;
    }

    public TimeSpan AfterQuery(bool detected, bool hasUsage)
    {
        // At logon the network may come up before the account's usage is available.
        if (!hasUsage && (!detected || _settling) && _retry < Retries.Length)
            return Retries[_retry++];

        _settling = false;
        if (detected) _retry = 0;
        return TimeSpan.FromHours(1);
    }
}
