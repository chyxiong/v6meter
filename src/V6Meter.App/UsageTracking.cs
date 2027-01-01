using System.Text.Json;
using V6Meter.App.Ui;
using V6Meter.Core;
using V6Meter.Core.Aggregation;
using V6Meter.Core.Alerts;
using V6Meter.Core.Formatting;

namespace V6Meter.App;

internal sealed partial class TrayApp
{
    private readonly object _scopeLock = new();
    private int _pendingChanges;
    private UsageTracker _usage = null!;
    private DailyUsageStore? _usageStore;
    private DailyUsage? _savedUsage;
    private Task _saving = Task.CompletedTask;
    private long _nextSave;
    private bool _saveWarning;
    private SettingsDialog? _settingsDialog;

    private void InitializeUsage()
    {
        var date = DateOnly.FromDateTime(DateTime.Now);
        if (_renderPath == null)
        {
            try
            {
                var store = new DailyUsageStore(AppSettings.DataDirectory);
                _savedUsage = store.Load(date);
                _usageStore = store;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                Warn(WarningSource.Usage, "无法读取今日流量", "保留了原文件，本次仅在内存中统计。请检查 v6meter.today.json。", () => _usageStore == null);
            }
        }
        _usage = new UsageTracker(_savedUsage ?? DailyUsage.Empty(date));
    }

    private bool ObserveUsage(MeterSnapshot snap, NetworkView view)
    {
        UsageScope scope;
        lock (_scopeLock)
        {
            scope = _pendingChanges == 0 ? view.Scope : default;
            if (_engine is MeterEngine admin) admin.SetScope(scope);
        }
        bool canAlert = _usage.Observe(snap, scope);
        bool warn = _usage.CheckBudget(_config.HotspotBudgetMb, NotificationsMuted);
        var today = _usage.Today;
        if (warn)
            Notify("今日热点用量达到提醒值",
                $"已识别的热点下载和上传合计 {ByteFormat.Size(today.HotspotDown + today.HotspotUp)}。提醒值为 {_config.HotspotBudgetMb} MB，实际用量以运营商为准。",
                ToolTipIcon.Warning);
        if (warn || Environment.TickCount64 >= _nextSave)
        {
            _nextSave = Environment.TickCount64 + 30_000;
            if (_saving.IsCompleted) _saving = SaveUsageAsync();
        }
        return canAlert;
    }

    private async Task SaveUsageAsync()
    {
        var current = _usage.Today;
        if (_usageStore is not { } store || current == _savedUsage) return;
        try
        {
            await Task.Run(() => store.Save(current));
            _savedUsage = current;
            _saveWarning = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            if (_saveWarning) return;
            _saveWarning = true;
            Warn(WarningSource.Usage, "今日流量暂未保存", "请检查数据目录的写入权限。统计仍会继续，稍后会重试保存。", () => _saveWarning);
        }
    }

    private async Task FlushUsageAsync()
    {
        await _saving;
        await SaveUsageAsync();
    }

    private void OnPreferenceError(string message) =>
        Warn(WarningSource.Preferences, "偏好设置未保存", message, () => AppSettings.PreferenceWarning == message);

    private void ShowSettings()
    {
        if (_settingsDialog != null)
        {
            _settingsDialog.Activate();
            return;
        }
        using var dialog = new SettingsDialog(_config, _configPath);
        _settingsDialog = dialog;
        try
        {
            if (dialog.ShowDialog(_form is { Visible: true } ? _form : null) == DialogResult.OK)
                ApplyConfig(dialog.Result);
        }
        finally { _settingsDialog = null; }
    }

    // Keep the same menu items and event handlers when the network changes.
    // Never bury a pending stop, restore error or post-stop warning in a submenu.
    private void AddCampusMenu(ContextMenuStrip menu)
    {
        var group = Submenu("校园网", "检测校园网，管理超速提醒、自动登录和热点分流。\n识别到校园网后，常用选项会移到上一级菜单。");
        var detect = new ToolStripMenuItem("检测校园网", null, async (_, _) => await QueryCampusAsync())
        {
            ToolTipText = "重新检查能否访问学校认证页。\n已登录时可查询本月用量、使用时长和账户余额。"
        };
        var controls = new[] { BuildAlertMenu(menu), BuildAutoLoginMenu(menu), BuildHotspotSplitMenu(menu) };
        menu.Items.Add(group);
        group.DropDownItems.Add(detect);
        group.DropDownItems.Add(new ToolStripSeparator());
        group.DropDownItems.AddRange(controls);
        menu.Opening += (_, _) =>
        {
            bool collapse = _campusState != CampusState.Detected && !NeedsHotspotCheck &&
                !_hotspotIntent.Requested && !_hotspotRecovery.Pending;
            if (collapse == (controls[0].Owner == group.DropDown)) return;
            int index = menu.Items.IndexOf(group);
            foreach (var item in controls)
            {
                item.Owner?.Items.Remove(item);
                if (collapse) group.DropDownItems.Add(item);
                else menu.Items.Insert(index++, item);
            }
            group.Available = collapse;
        };
    }
}
