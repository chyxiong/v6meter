using System.Net.Sockets;
using System.Text;

namespace V6Meter.Core.Hotspot;

internal enum HotspotAction { Check, Apply, Stop }

// Owned by the tray thread. An in-flight check may just be looking for a post-stop
// warning. Only an explicit request or a previously successful split permits a switch.
internal sealed class HotspotIntent
{
    private int _version;
    public bool Requested { get; private set; }

    public int Begin(HotspotAction action)
    {
        if (action != HotspotAction.Check)
        {
            Requested = action == HotspotAction.Apply;
            ++_version;
        }
        return _version;
    }

    public bool IsCurrent(int version) => version == _version;

    public void Complete(int version, bool active)
    {
        if (IsCurrent(version)) Requested = active;
    }
}

internal static class HotspotCommands
{
    public static string WithProxyReminder(string message, IHotspotNetwork network)
    {
        try
        {
            if (network.HasSystemProxy())
                return message + "\n代理可能复用旧连接，继续消耗校园网流量。下载大文件前，可在代理软件中关闭旧连接。";
        }
        catch (Exception ex)
        {
            // An optional hint must never make a successful route change look like a failure.
            System.Diagnostics.Trace.TraceWarning("System proxy check failed: {0}", ex.GetType().Name);
        }
        return message;
    }

    public static bool ShouldApply(this HotspotAction action, bool automatic, bool active) =>
        action == HotspotAction.Apply || (action == HotspotAction.Check && (automatic || active));

    // Only a background wait for a network is expected. Restore errors and route
    // conflicts need a visible first notification, including on cold start.
    public static bool ShouldNotifyFailure(this HotspotAction action, Exception error, bool wasActive,
        bool hasRisk, bool repeated, RecoveryDecision recovery)
    {
        if (recovery == RecoveryDecision.Retry) return false;
        if (action != HotspotAction.Check || recovery == RecoveryDecision.Report) return true;
        return !repeated && (wasActive || hasRisk || error is not HotspotNetworkNotReadyException);
    }

    public static bool IsWriter(string action) => action is "start" or "stop" or "repair";

    public static async Task<string> RunAsync(string action, string targetId, IHotspotNetwork network, IHotspotStore store)
    {
        var controller = new HotspotController(network, store);
        switch (action)
        {
            case "start":
                await controller.EvaluateAsync(true, targetId).ConfigureAwait(false);
                return WithProxyReminder($"已分流到 {controller.Active!.Target.Name}。", network);
            case "stop":
            case "repair":
                var message = controller.Restore() ? "已还原分流设置。" : "没有需要还原的分流设置。";
                var warning = controller.CheckAfterStop(targetId, explicitStop: true);
                return warning == null ? message : $"{message}\n{warning.Title}。{warning.Message}";
            case "diag":
            case "status":
                break;
            default:
                throw new ArgumentException("用法：--hotspot-split status|diag|start|stop|repair");
        }

        var result = new StringBuilder();
        foreach (var link in network.Links())
        {
            bool selected = link.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase);
            result.AppendLine($"[{link.Index}] {link.Name} {(selected ? "已选目标" : "")} IPv6 网关={(link.HasV6Gateway ? "有" : "无")}");
            if (action == "diag")
            {
                result.AppendLine($"  IPv4 {network.ReadMetric(link.Id, AddressFamily.InterNetwork)}");
                if (link.HasV6Gateway)
                    result.AppendLine($"  IPv6 {network.ReadMetric(link.Id, AddressFamily.InterNetworkV6)}");
            }
        }
        foreach (string dest in HotspotController.PublicV4.Concat(HotspotController.PublicV6).Concat(HotspotController.CampusSamples))
        {
            try { result.AppendLine($"{dest} → [{network.BestInterface(dest)}]"); }
            catch (Exception ex) { result.AppendLine($"{dest} → {ex.Message}"); }
        }
        result.AppendLine(store.Load() == null ? "无还原记录" : "存在分流还原记录");
        return result.ToString();
    }
}
