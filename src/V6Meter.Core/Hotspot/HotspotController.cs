using System.Net;
using System.Net.Sockets;

namespace V6Meter.Core.Hotspot;

internal sealed record HotspotLink(string Id, int Index, string Name, string Gateway,
    bool HasV6Gateway, IReadOnlySet<IPAddress> Addresses)
{
    public bool Matches(HotspotLink link) =>
        Id.Equals(link.Id, StringComparison.OrdinalIgnoreCase) && Index == link.Index &&
        Gateway == link.Gateway && HasV6Gateway == link.HasV6Gateway && Addresses.SetEquals(link.Addresses);
}

internal sealed record Split(HotspotLink Campus, HotspotLink Target);
internal sealed record Metric(uint Value, bool Automatic);
internal sealed record MetricChange(string Id, AddressFamily Family, Metric Before, uint Applied);
internal sealed record CampusRoute(string Id, string Network, string Gateway);
internal sealed record RestorePlan(List<MetricChange> Metrics, List<CampusRoute> Routes);

internal interface IHotspotStore
{
    RestorePlan? Load();
    void Save(RestorePlan? plan);
}

internal interface IHotspotNetwork
{
    bool Elevated { get; }
    IReadOnlyList<HotspotLink> Links();
    Task<bool> IsCampusAsync(HotspotLink link, CancellationToken ct);
    int BestInterface(string destination);
    Metric ReadMetric(string id, AddressFamily family);
    void WriteMetric(string id, AddressFamily family, Metric metric);
    bool HasRoute(CampusRoute route);
    void AddRoute(CampusRoute route);
    void DeleteRoute(CampusRoute route);
}

/// <summary>Called serially by the tray worker or a CLI writer holding the application mutex.</summary>
internal sealed class HotspotController(IHotspotNetwork net, IHotspotStore store)
{
    internal const string Internet4 = "1.1.1.1";
    internal const string Internet6 = "2606:4700:4700::1111";
    internal static readonly string[] CampusNetworks = ["172.18.0.0", "210.45.0.0"];

    private volatile Split? _active;
    public Split? Active => _active;
    public event Action<Split?>? Changed;

    private void Publish(Split? split)
    {
        if (_active == split) return;
        _active = split;
        Changed?.Invoke(split);
    }

    private void RequireAdmin()
    {
        if (!net.Elevated) throw new InvalidOperationException("需要管理员权限。已保留原有的还原记录。");
    }

    // These are OS route lookups. They do not send any packets to the sample destinations.
    private bool Routed(Split split) =>
        net.BestInterface(Internet4) == split.Target.Index &&
        net.BestInterface("8.8.8.8") == split.Target.Index &&
        net.BestInterface(Internet6) == split.Campus.Index &&
        net.BestInterface("2001:4860:4860::8888") == split.Campus.Index &&
        net.BestInterface("172.18.3.3") == split.Campus.Index &&
        net.BestInterface("172.18.2.2") == split.Campus.Index &&
        net.BestInterface("210.45.0.1") == split.Campus.Index;

    public async Task EvaluateAsync(bool enabled, string targetId, CancellationToken ct = default,
        bool allowMissingTarget = false)
    {
        RequireAdmin();
        if (!enabled)
        {
            Restore();
            return;
        }

        IReadOnlyList<HotspotLink> links;
        if (_active is { } current)
        {
            try
            {
                links = net.Links();
                if (current.Target.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase)
                    && links.Any(current.Campus.Matches) && links.Any(current.Target.Matches) && Routed(current))
                    return;
            }
            catch
            {
                Restore();
                throw;
            }
        }

        // Also covers an interrupted apply from a previous process. Never overwrite pending work.
        Restore();
        ct.ThrowIfCancellationRequested();
        links = net.Links();
        var target = links.FirstOrDefault(l => l.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            // A background check may see the phone unplugged. Restore above must still succeed.
            if (allowMissingTarget && !string.IsNullOrWhiteSpace(targetId)) return;
            throw new InvalidOperationException("请连接并选择有 IPv4 网关的热点网卡。");
        }
        var candidates = links.Where(l => l.Index != target.Index && l.HasV6Gateway).ToArray();
        var checks = await Task.WhenAll(candidates.Select(l => net.IsCampusAsync(l, ct))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var verified = candidates.Where((_, i) => checks[i]).ToList();
        if (verified.Count != 1)
            throw new InvalidOperationException(verified.Count == 0
                ? "未找到能访问学校认证页并具有 IPv6 网关的校园网卡。" : "有多块网卡可访问校园网，无法确定使用哪一块。");
        var split = new Split(verified[0], target);
        // Probing can take several seconds. A reconnect may already have recycled an index.
        var latest = net.Links();
        if (!latest.Any(split.Campus.Matches) || !latest.Any(split.Target.Matches))
            throw new InvalidOperationException("检测期间网络已变化，请重新尝试。");
        await ApplyAsync(split, ct).ConfigureAwait(false);
    }

    private async Task ApplyAsync(Split split, CancellationToken ct)
    {
        var campus = split.Campus;
        var plan = new RestorePlan([], []);
        void PlanMetric(AddressFamily family, uint value)
        {
            var before = net.ReadMetric(campus.Id, family);
            if (before != new Metric(value, false))
                plan.Metrics.Add(new(campus.Id, family, before, value));
        }

        // Leave the phone (often a removable USB device) alone. A pre-existing IPv4 preference
        // does not imply anything about the IPv6 or campus routes.
        if (net.BestInterface(Internet4) != split.Target.Index)
            PlanMetric(AddressFamily.InterNetwork, 9000);
        if (net.BestInterface(Internet6) != campus.Index)
            PlanMetric(AddressFamily.InterNetworkV6, 1);
        foreach (string prefix in CampusNetworks)
        {
            var route = new CampusRoute(campus.Id, prefix, campus.Gateway);
            if (!net.HasRoute(route)) plan.Routes.Add(route);
        }

        ct.ThrowIfCancellationRequested();
        store.Save(plan);
        try
        {
            foreach (var route in plan.Routes.ToArray())
            {
                try { net.AddRoute(route); }
                catch
                {
                    // Another program may have inserted the same route since our lookup.
                    plan.Routes.Remove(route);
                    store.Save(plan);
                    throw;
                }
                if (!net.HasRoute(route)) throw new InvalidOperationException($"未能添加校园网路由 {route.Network}/16。");
            }
            foreach (var change in plan.Metrics)
                SetChecked(change.Id, change.Family, new Metric(change.Applied, false));

            for (int attempt = 0; attempt < 8; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (Routed(split))
                {
                    Publish(split);
                    return;
                }
                if (attempt < 7) await Task.Delay(250, ct).ConfigureAwait(false);
            }
            throw new InvalidOperationException("未能同时确认热点 IPv4、校园网 IPv6 和校内路由。请检查其他网卡或代理设置。");
        }
        catch
        {
            Restore();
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
        Publish(null);
        if (store.Load() is not { } plan) return false;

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
        store.Save(errors.Count == 0 ? null : plan);
        if (errors.Count > 0)
            throw new InvalidOperationException("部分设置还原失败，已保留记录。" + string.Join(" ", errors.Distinct()));
        return true;
    }
}
