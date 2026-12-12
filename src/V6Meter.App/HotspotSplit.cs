using V6Meter.Core;
using V6Meter.Core.Hotspot;

namespace V6Meter.App;

internal sealed partial class TrayApp
{
    private readonly WindowsHotspotNetwork _hotspotNetwork = new();
    private readonly HotspotController _hotspot;
    private readonly SemaphoreSlim _hotspotGate = new(1, 1);
    private readonly System.Windows.Forms.Timer _hotspotDebounce = new() { Interval = 2500 };
    private readonly System.Windows.Forms.Timer _hotspotWatchdog = new() { Interval = 30_000 };
    private CancellationTokenSource? _hotspotAttempt;
    private string? _hotspotError;

    private bool CanSplit => _renderPath == null && Mode == MeterMode.Admin;

    private void StartHotspot()
    {
        if (!IsElevated) return;
        _hotspot.Changed += split =>
        {
            if (_engine is MeterEngine engine) engine.SetHotspot(split?.Target);
            _autoLogin.NetworkChanged();
        };
        _hotspotDebounce.Tick += async (_, _) =>
        {
            _hotspotDebounce.Stop();
            await UpdateHotspotAsync();
        };
        _hotspotWatchdog.Tick += async (_, _) =>
        {
            if (AppSettings.HotspotSplitEnabled || _hotspot.Active != null || _hotspotError != null)
                await UpdateHotspotAsync();
        };
        _hotspotWatchdog.Start();
        // Even if ETW startup failed, an elevated process can still recover pending edits.
        _ = UpdateHotspotAsync();
    }

    private void ScheduleHotspotCheck() => _ui.Post(_ =>
    {
        if (_exiting || !CanSplit || (!AppSettings.HotspotSplitEnabled && _hotspot.Active == null && _hotspotError == null))
            return;
        _hotspotDebounce.Stop();
        _hotspotDebounce.Start();
    }, null);

    private async Task UpdateHotspotAsync(HotspotAction action = HotspotAction.Check)
    {
        if (_exiting || _renderPath != null || !IsElevated) return;
        if (action != HotspotAction.Check) _hotspotAttempt?.Cancel();
        await _hotspotGate.WaitAsync();
        try
        {
            if (_exiting) return;
            var before = _hotspot.Active;
            bool automatic = AppSettings.HotspotSplitEnabled;
            bool enabled = CanSplit && action.ShouldApply(automatic, before != null);
            string target = AppSettings.HotspotAdapterId;
            using var attempt = new CancellationTokenSource();
            _hotspotAttempt = attempt;
            try
            {
                await Task.Run(() => _hotspot.EvaluateAsync(enabled, target, attempt.Token,
                    allowMissingTarget: action == HotspotAction.Check));
                _hotspotError = null;
                if (_exiting) return;
                if (_hotspot.Active is { } split && (before != split || action == HotspotAction.Apply))
                    Notify("热点分流已生效", $"IPv4 → {split.Target.Name}，IPv6 → {split.Campus.Name}。", ToolTipIcon.Info);
                else if (_hotspot.Active == null && (before != null || action == HotspotAction.Stop))
                    Notify("热点分流已停止", automatic && enabled
                        ? "已还原网络设置，等待热点重新连接。"
                        : "已还原本工具修改的设置。", ToolTipIcon.Info);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!_exiting && (action != HotspotAction.Check || before != null || !enabled || ex is not InvalidOperationException)
                    && (_hotspotError != ex.Message || action != HotspotAction.Check))
                    Notify("热点分流未生效", ex.Message, ToolTipIcon.Warning);
                _hotspotError = ex.Message;
            }
        }
        finally
        {
            _hotspotAttempt = null;
            _hotspotGate.Release();
        }
    }

    private ToolStripMenuItem BuildHotspotSplitMenu(ContextMenuStrip owner)
    {
        var root = new ToolStripMenuItem("热点分流");
        var status = new ToolStripMenuItem { Enabled = false };
        var targets = new ToolStripMenuItem("目标网卡（手机热点）");
        var toggle = new ToolStripMenuItem("自动分流（按网卡识别，不区分 Wi-Fi 名称）");
        var apply = new ToolStripMenuItem("立即应用");
        var stop = new ToolStripMenuItem("停止并还原（关闭自动分流）");
        root.DropDownItems.AddRange(new ToolStripItem[] { status, new ToolStripSeparator(), targets, toggle, apply, stop });
        owner.Opening += (_, _) =>
        {
            var active = _hotspot.Active;
            root.Text = active == null ? "热点分流" : "热点分流（已分流）";
            status.Text = !CanSplit ? "需要管理员完整模式" : _hotspotAttempt != null ? "正在检查网络…"
                : active != null ? $"IPv4 → {active.Target.Name}，IPv6 → {active.Campus.Name}"
                : _hotspotError ?? (AppSettings.HotspotSplitEnabled ? "等待连接" : "未开启");
            toggle.Checked = AppSettings.HotspotSplitEnabled;
            targets.Enabled = apply.Enabled = toggle.Enabled = CanSplit;
            stop.Enabled = IsElevated && _renderPath == null;
        };
        root.DropDownOpening += async (_, _) =>
        {
            if (!CanSplit || _exiting) return;
            targets.DropDownItems.Clear();
            targets.DropDownItems.Add("正在读取网卡…").Enabled = false;
            try
            {
                var links = await Task.Run(_hotspotNetwork.Links);
                if (_exiting || root.IsDisposed) return;
                targets.DropDownItems.Clear();
                foreach (var link in links.Where(l => l.Id != _hotspot.Active?.Campus.Id))
                {
                    var item = new ToolStripMenuItem($"[{link.Index}] {link.Name}") {
                        Checked = link.Id.Equals(AppSettings.HotspotAdapterId, StringComparison.OrdinalIgnoreCase)
                    };
                    item.Click += async (_, _) =>
                    {
                        AppSettings.HotspotAdapterId = link.Id;
                        if (AppSettings.HotspotSplitEnabled || _hotspot.Active != null || _hotspotAttempt != null)
                            await UpdateHotspotAsync(HotspotAction.Apply);
                    };
                    targets.DropDownItems.Add(item);
                }
                if (targets.DropDownItems.Count == 0) targets.DropDownItems.Add("未找到联网网卡").Enabled = false;
            }
            catch (Exception ex)
            {
                if (!_exiting && !root.IsDisposed)
                {
                    targets.DropDownItems.Clear();
                    targets.DropDownItems.Add(ex.Message).Enabled = false;
                }
            }
        };

        async Task StopAsync()
        {
            AppSettings.HotspotSplitEnabled = false;
            await UpdateHotspotAsync(HotspotAction.Stop);
        }
        async Task ApplyAsync(bool automatic)
        {
            if (string.IsNullOrWhiteSpace(AppSettings.HotspotAdapterId))
            {
                Notify("热点分流", "请先选择手机热点使用的网卡。", ToolTipIcon.Info);
                return;
            }
            if (automatic) AppSettings.HotspotSplitEnabled = true;
            await UpdateHotspotAsync(HotspotAction.Apply);
        }
        apply.Click += async (_, _) => await ApplyAsync(false);
        toggle.Click += async (_, _) => await (AppSettings.HotspotSplitEnabled ? StopAsync() : ApplyAsync(true));
        stop.Click += async (_, _) => await StopAsync();
        return root;
    }

    private async Task ShutdownHotspotAsync()
    {
        _hotspotDebounce.Dispose();
        _hotspotWatchdog.Dispose();
        if (_renderPath != null || !IsElevated) return;
        _hotspotAttempt?.Cancel();
        await _hotspotGate.WaitAsync();
        try { await Task.Run(_hotspot.Restore); }
        catch (Exception ex)
        {
            MessageBox.Show($"请下次以管理员身份启动以重试还原。\n{ex.Message}", "热点分流还原失败",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _hotspotGate.Release(); }
    }
}
