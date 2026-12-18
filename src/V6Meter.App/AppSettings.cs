using Microsoft.Win32;
using System.Text.Json;
using V6Meter.Core.Config;

namespace V6Meter.App;

/// <summary>Portable UI preferences are separate from per-Windows-user login and network actions.</summary>
internal static class AppSettings
{
    private const string KeyPath = @"Software\v6meter";

    private sealed record Preferences(bool ShowTaskbarWidget = true, DateTime AlertsSnoozedUntil = default);
    private static Preferences? _portable;
    private static bool _unreadable;
    private static string PreferencePath => Path.Combine(DataDirectory, "v6meter.preferences.json");
    public static string DataDirectory => _portable != null ? AppContext.BaseDirectory
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v6meter");

    public static string? PreferenceWarning { get; private set; }
    public static event Action<string>? PreferenceError;

    // Resolve at startup. Do not mix counters from different storage locations during a session.
    public static void Initialize(bool portable)
    {
        _portable = null;
        _unreadable = false;
        PreferenceWarning = null;
        if (!portable) return;
        _portable = new();
        try
        {
            if (File.Exists(PreferencePath))
                _portable = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(PreferencePath), AppConfig.JsonOptions)
                    ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _unreadable = true;
            PreferenceWarning = "无法读取 v6meter.preferences.json，已保留文件。本次使用默认显示偏好。";
        }
    }

    private static void SavePreferences(Preferences value)
    {
        _portable = value;
        if (_unreadable) return;
        try
        {
            AtomicJsonFile.Write(PreferencePath, value, overwrite: true);
            PreferenceWarning = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (PreferenceWarning != null) return;
            PreferenceWarning = "无法写入 v6meter.preferences.json，请检查程序目录的写入权限。新偏好仅在本次运行生效。";
            PreferenceError?.Invoke(PreferenceWarning);
        }
    }

    public static bool ShowTaskbarWidget
    {
        get => _portable?.ShowTaskbarWidget ?? (Get(nameof(ShowTaskbarWidget), 1) != 0);
        set
        {
            if (_portable != null) SavePreferences(_portable with { ShowTaskbarWidget = value });
            else Set(nameof(ShowTaskbarWidget), value ? 1 : 0);
        }
    }

    /// <summary>Auto-login to the campus network (the account itself is in Credential Manager). Off by default.</summary>
    public static bool CampusAutoLogin
    {
        get => Get(nameof(CampusAutoLogin), 0) != 0;
        set => Set(nameof(CampusAutoLogin), value ? 1 : 0);
    }

    /// <summary>在所选网卡连接且确认校园网后自动分流。</summary>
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
            if (_portable != null) return _portable.AlertsSnoozedUntil;
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue(nameof(AlertsSnoozedUntil)) is string s
                && DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t) ? t : default;
        }
        set
        {
            if (_portable != null)
            {
                SavePreferences(_portable with { AlertsSnoozedUntil = value });
                return;
            }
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
