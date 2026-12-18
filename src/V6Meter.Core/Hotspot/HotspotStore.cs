using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Win32;

namespace V6Meter.Core.Hotspot;

/// <summary>A single registry value is the undo record. Storage errors must abort the operation.</summary>
internal sealed class HotspotStore : IHotspotStore
{
    private const string Key = @"Software\v6meter";
    private const string Name = "HotspotSplitState";
    // Missing value-type fields (in particular Applied and Before.Automatic) must
    // not silently default to zero or false and make a rollback look successful.
    private static readonly JsonSerializerOptions RestoreOptions = new() { RespectRequiredConstructorParameters = true };

    public RestorePlan? Load()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        var value = key?.GetValue(Name);
        if (value == null) return null;
        if (value is not string json) throw new InvalidDataException("热点还原记录格式错误。");
        return Decode(json);
    }

    public void Save(RestorePlan? plan)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
        if (plan == null) key.DeleteValue(Name, throwOnMissingValue: false);
        else key.SetValue(Name, JsonSerializer.Serialize(plan), RegistryValueKind.String);
        key.Flush();
    }

    internal static RestorePlan Decode(string json)
    {
        try { return ReadPlan(json); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("热点还原记录不完整，已保留原始记录。", ex);
        }
    }

    private static RestorePlan ReadPlan(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var plan = root.TryGetProperty("Originals", out var originals)
            ? FromLegacy(root, originals)
            : root.Deserialize<RestorePlan>(RestoreOptions);
        static bool InvalidRoute(CampusRoute? r) =>
            r == null || !Guid.TryParse(r.Id, out _) || !HotspotController.CampusNetworks.Contains(r.Network)
            || !IPAddress.TryParse(r.Gateway, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork;
        if (plan?.Metrics == null || plan.Routes == null ||
            plan.Metrics.Any(m => m == null || !Guid.TryParse(m.Id, out _) || m.Before == null || m.Applied == 0 ||
                m.Family is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) ||
            plan.Routes.Any(InvalidRoute) || (plan.PendingRoute is { } pending && InvalidRoute(pending)))
            throw new InvalidDataException("热点还原记录不完整，已保留原始记录。");
        return plan;
    }

    // Previous builds wrote campus v4/v6, then target v4/v6. Never restore by a stale index alone.
    private static RestorePlan FromLegacy(JsonElement root, JsonElement originals)
    {
        var plan = new RestorePlan([], [],
            root.TryGetProperty("TargetId", out var idValue) ? idValue.GetString() : null);
        if (root.GetProperty("Adopted").GetBoolean()) return plan; // did not change the system
        string campus = root.GetProperty("CampusId").GetString()!;
        string target = root.GetProperty("TargetId").GetString()!;
        var rows = originals.EnumerateArray().ToArray();
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            int index = row.GetProperty("InterfaceIndex").GetInt32();
            string id;
            if (rows.Length == 4) id = i < 2 ? campus : target;
            else
            {
                var match = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                    (n.Id.Equals(campus, StringComparison.OrdinalIgnoreCase) || n.Id.Equals(target, StringComparison.OrdinalIgnoreCase))
                    && n.GetIPProperties().GetIPv4Properties()?.Index == index);
                id = match?.Id ?? throw new InvalidDataException("旧版还原记录无法匹配网卡，请重新连接原网卡。");
            }
            var family = (AddressFamily)row.GetProperty("Family").GetInt32();
            var before = new Metric(row.GetProperty("Metric").GetUInt32(), row.GetProperty("Automatic").GetInt32() == 1);
            uint applied = id.Equals(campus, StringComparison.OrdinalIgnoreCase)
                ? (family == AddressFamily.InterNetwork ? 9000u : 10u)
                : (family == AddressFamily.InterNetwork ? 5u : 9000u);
            plan.Metrics.Add(new(id, family, before, applied));
        }
        foreach (var r in root.GetProperty("Routes").EnumerateArray())
            if (r.GetProperty("Added").GetBoolean())
                plan.Routes.Add(new(campus, r.GetProperty("Network").GetString()!, r.GetProperty("NextHop").GetString()!));
        return plan;
    }
}
