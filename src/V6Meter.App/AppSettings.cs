using Microsoft.Win32;

namespace V6Meter.App;

/// <summary>Per-user UI preferences in HKCU (writable in both user and admin mode, unlike the exe folder).</summary>
internal static class AppSettings
{
    private const string KeyPath = @"Software\v6meter";

    public static bool ShowTaskbarWidget
    {
        get => Get(nameof(ShowTaskbarWidget), 1) != 0;
        set => Set(nameof(ShowTaskbarWidget), value ? 1 : 0);
    }

    /// <summary>Auto-login to the campus network (the account itself is in Credential Manager). Off by default.</summary>
    public static bool CampusAutoLogin
    {
        get => Get(nameof(CampusAutoLogin), 0) != 0;
        set => Set(nameof(CampusAutoLogin), value ? 1 : 0);
    }

    /// <summary>热点分流：检测到手机热点时自动把 IPv4 切到热点（需要管理员模式）。</summary>
    public static bool HotspotSplitEnabled
    {
        get => Get(nameof(HotspotSplitEnabled), 0) != 0;
        set => Set(nameof(HotspotSplitEnabled), value ? 1 : 0);
    }

    /// <summary>热点分流：选中作为 IPv4 出口的第二块网卡（NetworkInterface.Id）；空 = 未选择。</summary>
    public static string HotspotAdapterId
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue(nameof(HotspotAdapterId)) as string ?? "";
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            key.SetValue(nameof(HotspotAdapterId), value ?? "", RegistryValueKind.String);
        }
    }

    /// <summary>Rate-alert notifications are off until this local time (kept so "today" survives a restart).</summary>
    public static DateTime AlertsSnoozedUntil
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue(nameof(AlertsSnoozedUntil)) is string s
                && DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t) ? t : default;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            key.SetValue(nameof(AlertsSnoozedUntil), value.ToString("s", System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
        }
    }

    private static int Get(string name, int fallback)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue(name) is int v ? v : fallback;
    }

    private static void Set(string name, int value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        key.SetValue(name, value, RegistryValueKind.DWord);
    }
}
