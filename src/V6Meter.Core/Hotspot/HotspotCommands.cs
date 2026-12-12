using System.Net.Sockets;
using System.Text;

namespace V6Meter.Core.Hotspot;

internal enum HotspotAction { Check, Apply, Stop }

internal static class HotspotCommands
{
    public static bool ShouldApply(this HotspotAction action, bool automatic, bool active) =>
        action == HotspotAction.Apply || (action == HotspotAction.Check && (automatic || active));

    public static bool IsWriter(string action) => action is "start" or "stop" or "repair";

    public static async Task<string> RunAsync(string action, string targetId, IHotspotNetwork network, IHotspotStore store)
    {
        var controller = new HotspotController(network, store);
        switch (action)
        {
            case "start":
                await controller.EvaluateAsync(true, targetId).ConfigureAwait(false);
                return $"已分流到 {controller.Active!.Target.Name}。";
            case "stop":
            case "repair":
                return controller.Restore() ? "已还原分流设置。" : "没有需要还原的分流设置。";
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
        foreach (string dest in new[] { HotspotController.Internet4, HotspotController.Internet6, "172.18.3.3", "210.45.0.1" })
        {
            try { result.AppendLine($"{dest} → [{network.BestInterface(dest)}]"); }
            catch (Exception ex) { result.AppendLine($"{dest} → {ex.Message}"); }
        }
        result.AppendLine(store.Load() == null ? "无还原记录" : "存在分流还原记录");
        return result.ToString();
    }
}
