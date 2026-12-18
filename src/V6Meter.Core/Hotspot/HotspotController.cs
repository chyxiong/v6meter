using System.Net;
using System.Net.Sockets;

namespace V6Meter.Core.Hotspot;

internal sealed record HotspotLink(string Id, int Index, string Name, string Gateway,
    bool HasV6Gateway, IReadOnlySet<IPAddress> Addresses)
{
    public bool Matches(HotspotLink link) =>
        Id.Equals(link.Id, StringComparison.OrdinalIgnoreCase) && Index == link.Index &&
        Gateway == link.Gateway && HasV6Gateway == link.HasV6Gateway && Addresses.SetEquals(link.Addresses);

    // Temporary IPv6 addresses can rotate on a live connection. A change of IPv4
    // address, gateway or adapter requires fresh consent for a manual split.
    private IEnumerable<IPAddress> IPv4 => Addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork);
    public bool SameConnection(HotspotLink link) =>
        Id.Equals(link.Id, StringComparison.OrdinalIgnoreCase) && Index == link.Index &&
        Gateway == link.Gateway && IPv4.ToHashSet().SetEquals(link.IPv4);

    public void CheckUniqueAddress(IReadOnlyList<HotspotLink> links)
    {
        if (links.Any(l => l.Index != Index && l.Addresses.Overlaps(IPv4)))
            throw new InvalidOperationException("热点和其他网卡使用了相同的 IPv4 地址，无法区分流量，请更换网络后重试。");
    }
}

internal sealed record Split(HotspotLink Campus, HotspotLink Target)
{
    public bool SameConnection(Split other) => Campus.SameConnection(other.Campus) && Target.SameConnection(other.Target);

    public Split? Refresh(IReadOnlyList<HotspotLink> links)
    {
        var campus = links.FirstOrDefault(Campus.SameConnection);
        var target = links.FirstOrDefault(Target.SameConnection);
        if (campus?.HasV6Gateway != true || target == null) return null;
        target.CheckUniqueAddress(links);
        return new(campus, target);
    }
}
internal sealed record Metric(uint Value, bool Automatic);
internal sealed record MetricChange(string Id, AddressFamily Family, Metric Before, uint Applied);
internal sealed record CampusRoute(string Id, string Network, string Gateway, uint? AppliedMetric = null);
internal sealed record RestorePlan(List<MetricChange> Metrics, List<CampusRoute> Routes, string? TargetId = null,
    CampusRoute? PendingRoute = null);

internal interface IHotspotStore
{
    RestorePlan? Load();
    void Save(RestorePlan? plan);
}

internal interface IHotspotNetwork
{
    bool Elevated { get; }
    bool HasSystemProxy();
    IReadOnlySet<int> VirtualInterfaces();
    IReadOnlyList<HotspotLink> Links();
    (int Index, string Name)? ConnectedAdapter(string id);
    Task<bool> IsCampusAsync(HotspotLink link, CancellationToken ct);
    int BestInterface(string destination);
    Metric ReadMetric(string id, AddressFamily family);
    void WriteMetric(string id, AddressFamily family, Metric metric);
    bool HasRoute(CampusRoute route);
    void AddRoute(CampusRoute route);
    void DeleteRoute(CampusRoute route);
}

/// <summary>Called serially by the tray worker or a CLI writer holding the application mutex.</summary>
internal sealed class HotspotController(IHotspotNetwork net, IHotspotStore store, Func<long>? tickCount = null)
{
    private const string CampusTargetError = "所选热点网卡也能访问校园网认证页，请重新选择手机热点网卡。";
    internal const string Internet4 = "1.1.1.1";
    internal const string Internet6 = "2606:4700:4700::1111";
    internal static readonly string[] PublicV4 = [Internet4, "8.8.8.8"];
    internal static readonly string[] PublicV6 = [Internet6, "2001:4860:4860::8888"];
    internal static readonly string[] CampusSamples = ["172.18.3.3", "172.18.2.2", "210.45.0.1"];
    internal static readonly string[] CampusNetworks = ["172.18.0.0", "210.45.0.0"];

    private volatile Split? _active;
    // null = no stop to check. An empty ID indicates a backup from before TargetId was saved.
    private string? _restoredTargetId;
    private long _retainTargetUntil;
    private long Now => tickCount?.Invoke() ?? Environment.TickCount64;
    public Split? Active => _active;
    public event Action<Split?>? Changed;
    public event Action<HotspotLink?, bool>? AccountingChanged;
    private HotspotLink? _accountingTarget;

    private void SetAccounting(HotspotLink? target, bool recovering = false)
    {
        if (target == null && _accountingTarget == null) return;
        _accountingTarget = target;
        AccountingChanged?.Invoke(target, recovering);
    }

    private void Publish(Split? split)
    {
        if (split != null)
        {
            _restoredTargetId = null;
            _retainTargetUntil = 0;
            SetAccounting(split.Target);
        }
        if (_active == split) return;
        _active = split;
        Changed?.Invoke(split);
    }

    private void RequireAdmin()
    {
        if (!net.Elevated) throw new InvalidOperationException("需要管理员权限。已保留原有的还原记录。");
    }

    // These are OS route lookups. They do not send any packets to the sample destinations.
    private bool AllVia(string[] samples, int index) => samples.All(ip => net.BestInterface(ip) == index);

    private bool Routed(Split split) =>
        AllVia(PublicV4, split.Target.Index) &&
        AllVia(PublicV6, split.Campus.Index) &&
        AllVia(CampusSamples, split.Campus.Index);

    public async Task EvaluateAsync(bool enabled, string targetId, CancellationToken ct = default,
        bool allowMissingTarget = false, bool automatic = false)
    {
        RequireAdmin();
        if (!enabled)
        {
            Restore();
            return;
        }

        try
        {
            await ReconcileAsync(targetId, ct, allowMissingTarget, automatic).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not HotspotNetworkNotReadyException)
        {
            SetAccounting(null);
            throw;
        }
    }

    private async Task ReconcileAsync(string targetId, CancellationToken ct, bool allowMissingTarget, bool automatic)
    {
        var manualConnection = allowMissingTarget && !automatic ? _active : null;
        IReadOnlyList<HotspotLink> links;
        if (_active is { } current)
        {
            // USB may return after the first wake check. Keep the last target until
            // the recovery deadline even when the initial read found no public route.
            _retainTargetUntil = automatic ? Now + HotspotRecovery.GraceSeconds * 1000L : 0;
            bool campusTarget = false;
            try
            {
                links = net.Links();
                bool selected = current.Target.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase);
                if (selected && current.Refresh(links) != null && Routed(current))
                {
                    // A timeout at activation does not permanently establish that the
                    // selected adapter is a phone. Recheck it without rewriting routes.
                    campusTarget = await net.IsCampusAsync(current.Target, ct).ConfigureAwait(false);
                    if (campusTarget)
                        throw new InvalidOperationException(CampusTargetError);
                    ct.ThrowIfCancellationRequested();
                    links = net.Links();
                    if (current.Refresh(links) is { } refreshed && Routed(current))
                    {
                        if (!current.Target.Matches(refreshed.Target)) SetAccounting(refreshed.Target);
                        _active = refreshed;
                        return;
                    }
                }
                if (automatic && selected && links.Any(current.Target.Matches))
                    SetAccounting(current.Target, recovering: true);
                else
                    SetAccounting(null);
            }
            catch
            {
                Restore();
                // Do not replace the selection error with a mobile data warning for a campus adapter.
                if (campusTarget) _restoredTargetId = null;
                throw;
            }
        }

        // A second retry must not renew the grace period. The metering clock expires it
        // independently even if the next network check stalls or never runs.
        if (!automatic) SetAccounting(null);
        RestoreRoutes();
        ct.ThrowIfCancellationRequested();
        links = net.Links();
        var target = links.FirstOrDefault(l => l.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase));
        if (target == null || _accountingTarget?.Matches(target) != true) SetAccounting(null);
        if (target == null)
        {
            // A background check may see the phone unplugged. Restore above must still succeed.
            if (allowMissingTarget && !string.IsNullOrWhiteSpace(targetId)) return;
            throw new InvalidOperationException("请连接并选择有 IPv4 网关的热点网卡。");
        }
        if (manualConnection != null && !manualConnection.Target.SameConnection(target)) return;
        target.CheckUniqueAddress(links);
        var candidates = links.Where(l => l.Index != target.Index && l.HasV6Gateway).ToArray();
        // A TUN can install more specific routes than the physical default routes.
        // Do not cycle metrics and rollback on every automatic check while it owns a sample.
        if (candidates.Length > 0 && net.VirtualInterfaces().Overlaps(PublicV4.Concat(PublicV6).Select(net.BestInterface)))
            throw new InvalidOperationException("虚拟网卡正在接管公网流量，无法确认分流出口。请暂停 TUN 或 VPN 后重试。");

        // A saved WLAN adapter may now be connected to campus instead of the phone.
        // Probe it even if it has no IPv6 gateway. These requests never sign in.
        var checks = await Task.WhenAll(candidates.Append(target).Select(l => net.IsCampusAsync(l, ct))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (checks[^1])
        {
            if (target.Id.Equals(_restoredTargetId, StringComparison.OrdinalIgnoreCase)) _restoredTargetId = null;
            throw new InvalidOperationException(CampusTargetError);
        }
        var latest = net.Links();
        if (!latest.Any(target.Matches))
        {
            SetAccounting(null);
            throw new HotspotNetworkNotReadyException("检测期间网络已变化，请重新尝试。");
        }
        var verified = candidates.Where((_, i) => checks[i]).ToList();
        if (verified.Count == 0)
            throw new HotspotNetworkNotReadyException("未找到能访问学校认证页并具有 IPv6 网关的校园网卡。");
        if (verified.Count > 1)
            throw new InvalidOperationException("有多块网卡可访问校园网，无法确定使用哪一块。");
        var split = new Split(verified[0], target);
        if (manualConnection != null && !manualConnection.SameConnection(split)) return;
        // Probing can take several seconds. A reconnect may already have recycled an index.
        if (!latest.Any(split.Campus.Matches))
            throw new HotspotNetworkNotReadyException("检测期间网络已变化，请重新尝试。");
        target.CheckUniqueAddress(latest);
        await ApplyAsync(split, ct).ConfigureAwait(false);
    }

    private async Task ApplyAsync(Split split, CancellationToken ct)
    {
        var campus = split.Campus;
        var plan = new RestorePlan([], [], split.Target.Id);
        var metrics = new List<MetricChange>();
        void PlanMetric(AddressFamily family, uint value)
        {
            var before = net.ReadMetric(campus.Id, family);
            if (before != new Metric(value, false))
                metrics.Add(new(campus.Id, family, before, value));
        }

        // Equal-cost defaults may choose a different adapter for each destination.
        // Use the same samples as verification and only change the campus adapter.
        if (!AllVia(PublicV4, split.Target.Index))
            PlanMetric(AddressFamily.InterNetwork, 9000);
        if (!AllVia(PublicV6, campus.Index))
            PlanMetric(AddressFamily.InterNetworkV6, 1);
        ct.ThrowIfCancellationRequested();
        store.Save(plan);
        try
        {
            foreach (string prefix in CampusNetworks)
            {
                ct.ThrowIfCancellationRequested();
                var route = new CampusRoute(campus.Id, prefix, campus.Gateway);
                if (net.HasRoute(route)) continue;
                route = route with { AppliedMetric = 1 };

                // A pending entry is not proof of ownership. Only promote it after success.
                store.Save(plan with { PendingRoute = route });
                net.AddRoute(route);
                plan.Routes.Add(route);
                store.Save(plan);
                if (!net.HasRoute(route)) throw new InvalidOperationException($"未能添加校园网路由 {route.Network}/16。");
            }
            foreach (var change in metrics)
            {
                ct.ThrowIfCancellationRequested();
                plan.Metrics.Add(change);
                store.Save(plan);
                SetChecked(change.Id, change.Family, new Metric(change.Applied, false));
            }

            for (int attempt = 0; attempt < 8; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (Routed(split))
                {
                    // A reconnect between the probe and the last write can reuse an
                    // interface index. The route samples alone do not prove identity.
                    var latest = net.Links();
                    ct.ThrowIfCancellationRequested();
                    if (!latest.Any(split.Target.Matches) || !latest.Any(split.Campus.Matches))
                    {
                        SetAccounting(null);
                        throw new HotspotNetworkNotReadyException("应用期间网络已变化，请重新尝试。");
                    }
                    split.Target.CheckUniqueAddress(latest);
                    Publish(split);
                    return;
                }
                if (attempt < 7) await Task.Delay(250, ct).ConfigureAwait(false);
            }
            throw new InvalidOperationException("未能同时确认热点 IPv4、校园网 IPv6 和校内路由。请检查其他网卡或代理设置。");
        }
        catch
        {
            // The last save may itself have failed. The live plan knows which adds succeeded.
            Rollback(plan);
            throw;
        }
    }

    private void SetChecked(string id, AddressFamily family, Metric expected)
    {
        net.WriteMetric(id, family, expected);
        var actual = net.ReadMetric(id, family);
        if (actual.Automatic != expected.Automatic || (!expected.Automatic && actual.Value != expected.Value))
            throw new InvalidOperationException($"网卡 {id} 的 {family} 跃点数读回校验失败。");
    }

    public bool Restore()
    {
        RequireAdmin();
        SetAccounting(null);
        return RestoreRoutes();
    }

    private bool RestoreRoutes()
    {
        Publish(null);
        if (store.Load() is not { } plan) return false;
        Rollback(plan);
        return true;
    }

    private void Rollback(RestorePlan plan)
    {
        // Restore independent entries even if one adapter is missing. A failed or interrupted
        // restore can be safely retried. Do not undo subsequent manual metric changes.
        var errors = new List<string>();
        foreach (var m in plan.Metrics.ToArray())
        {
            try
            {
                var current = net.ReadMetric(m.Id, m.Family);
                if (current != m.Before && current == new Metric(m.Applied, false))
                    SetChecked(m.Id, m.Family, m.Before);
                plan.Metrics.Remove(m);
            }
            catch (Exception ex) { errors.Add(ex.Message); }
        }
        foreach (var route in plan.Routes.ToArray())
        {
            try
            {
                if (net.HasRoute(route)) net.DeleteRoute(route);
                if (net.HasRoute(route)) throw new InvalidOperationException($"未能删除 {route.Network}/16。");
                plan.Routes.Remove(route);
            }
            catch (Exception ex) { errors.Add(ex.Message); }
        }
        // A crash between the native call and confirmation leaves ambiguous ownership.
        // Never delete such an entry, even if a route with the same key exists now.
        string note = "";
        if (plan.PendingRoute is { } pending)
        {
            try
            {
                if (net.HasRoute(pending))
                    note = $"无法确认路由 {pending.Network}/16 的归属，已保留，请检查路由表。";
                plan = plan with { PendingRoute = null };
            }
            catch (Exception ex) { errors.Add(ex.Message); }
        }
        store.Save(errors.Count == 0 ? null : plan);
        if (errors.Count > 0)
            throw new InvalidOperationException("部分设置还原失败，已保留记录。" + string.Join(" ", errors.Distinct()) + note);
        _restoredTargetId = plan.TargetId ?? "";
        if (note.Length != 0) throw new InvalidOperationException(note);
    }

    // Call at the end of an operation, not during a transient restore before a reapply.
    public HotspotWarning? CheckAfterStop(string selectedId, bool explicitStop = false)
    {
        if (Active != null || (_restoredTargetId == null && !explicitStop)) return null;
        string id = string.IsNullOrWhiteSpace(_restoredTargetId) ? selectedId : _restoredTargetId;
        var warning = HotspotWarning.Check(net, id);
        if (explicitStop) _retainTargetUntil = 0;
        _restoredTargetId = warning != null || Now < _retainTargetUntil ? id : null;
        return warning;
    }
}
