using System.Net.NetworkInformation;
using V6Meter.Core.Hotspot;

namespace V6Meter.Core.Campus;

/// <summary>Find a campus adapter before probing public IPv4 connectivity. A connected phone
/// can own the public default route even though the campus adapter still needs to sign in.</summary>
internal sealed class CampusLoginRoutes(
    Func<IReadOnlyList<HotspotLink>> links,
    Func<HotspotLink?> splitCampus,
    Func<int?, ICampusNetwork>? open = null)
{
    private readonly Func<int?, ICampusNetwork> _open = open ?? (index => new CampusNetwork(() => index));

    private async Task<IReadOnlyList<HotspotLink>> CandidatesAsync(CancellationToken ct)
    {
        try
        {
            // Enumeration includes CIM. Keep it off the tray thread, including manual actions.
            var all = await Task.Run(links, ct).ConfigureAwait(false);
            return splitCampus() is { } campus ? all.Where(campus.Matches).ToList() : all;
        }
        catch (Exception ex) when (ex is NetworkInformationException or UnauthorizedAccessException
            or System.Management.ManagementException or System.Runtime.InteropServices.COMException)
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<GatewayState>> CheckAsync(int? index, CancellationToken ct)
    {
        var net = _open(index);
        using var lifetime = net as IDisposable;
        return await net.CheckGatewaysAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Usage can be read from any recognized portal. If adapter discovery failed,
    /// only this read-only operation may fall back to the system route.</summary>
    public async Task<CampusStatus?> ReadAsync(CancellationToken ct)
    {
        var candidates = await CandidatesAsync(ct).ConfigureAwait(false);
        var indices = candidates.Select(l => (int?)l.Index).DefaultIfEmpty(splitCampus()?.Index);
        var pages = await Task.WhenAll(indices.Select(index => CheckAsync(index, ct))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (pages.All(p => p.Count == 0))
            throw new HttpRequestException("未识别到校园网认证页");
        return pages.SelectMany(p => p).FirstOrDefault(g => g.Status != null)?.Status;
    }

    public async Task<LoginAttempt> AttemptAsync(CampusAccount account, CancellationToken ct)
    {
        var candidates = await CandidatesAsync(ct).ConfigureAwait(false);
        var pages = await Task.WhenAll(candidates.Select(l => CheckAsync(l.Index, ct))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var matches = candidates.Zip(pages).Where(pair => pair.Second.Count > 0).ToArray();
        if (matches.Length != 1)
            return new(AttemptResult.NoCampus, Message: matches.Length == 0
                ? "未能确认校园网卡，请检查校园网连接后重试。"
                : "多张网卡均可访问学校认证页，请只保留一条校园网连接再登录。");

        // Freeze the selected index for this entire attempt. Recheck the adapter identity
        // before each submission in case the OS recycled the index while a probe was pending.
        var (campus, gateways) = matches[0];
        async Task<bool> StillCurrent() =>
            (await CandidatesAsync(ct).ConfigureAwait(false)).Any(campus.Matches);
        var net = _open(campus.Index);
        using var lifetime = net as IDisposable;
        return await CampusAutoLogin.AttemptAsync(net, account, ct, gateways, StillCurrent).ConfigureAwait(false);
    }
}
