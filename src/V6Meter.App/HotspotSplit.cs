using V6Meter.Core;
using V6Meter.Core.Hotspot;

namespace V6Meter.App;

internal sealed partial class TrayApp
{
    private readonly WindowsHotspotNetwork _hotspotNetwork = new();
    private readonly HotspotController _hotspot;
    private readonly SemaphoreSlim _hotspotGate = new(1, 1);
    private readonly HotspotIntent _hotspotIntent = new();
    private readonly System.Windows.Forms.Timer _hotspotDebounce = new() { Interval = 2500 };
    private readonly System.Windows.Forms.Timer _hotspotWatchdog = new() { Interval = 30_000 };
    private CancellationTokenSource? _hotspotAttempt;
    private string? _hotspotError;
    private string? HotspotBanner => _hotspotWarning?.Message ??
        (_hotspotRecovery.Pending ? "正在恢复热点分流…" : _hotspotError);
    private HotspotWarning? _hotspotWarning;
    private readonly HotspotRecovery _hotspotRecovery = new();

    private bool CanSplit => _renderPath == null && Mode == MeterMode.Admin;
    private bool NeedsHotspotCheck => AppSettings.HotspotSplitEnabled || _hotspot.Active != null
        || _hotspotError != null || _hotspotWarning != null;

    private void StartHotspot()
    {
        if (!IsElevated) return;
        _hotspot.Changed += _ =>
        {
            _autoLogin.NetworkChanged();
            InvalidateNetwork();
        };
        if (_engine is MeterEngine engine)
            _hotspot.AccountingChanged += engine.SetHotspot;
        _hotspotDebounce.Tick += async (_, _) =>
        {
            _hotspotDebounce.Stop();
            await UpdateHotspotAsync();
        };
        _hotspotWatchdog.Tick += async (_, _) =>
        {
            if (NeedsHotspotCheck)
                await UpdateHotspotAsync();
        };
        _hotspotWatchdog.Start();
        // Even if ETW startup failed, an elevated process can still recover pending edits.
        _ = UpdateHotspotAsync();
    }

    private void ScheduleHotspotCheck(bool resumed = false) => _ui.Post(_ =>
    {
        if (_exiting || !IsElevated || !NeedsHotspotCheck)
            return;
        if (resumed && AppSettings.HotspotSplitEnabled && (_hotspot.Active != null || _hotspotRecovery.Pending))
            _hotspotRecovery.Begin(Environment.TickCount64);
        // Repeated address changes must not postpone a scheduled recovery check.
        if (!_hotspotRecovery.Pending) _hotspotDebounce.Stop();
        _hotspotDebounce.Start();
    }, null);

    private RecoveryDecision CheckRecovery(Exception? error = null)
    {
        var decision = _hotspotRecovery.Check(Environment.TickCount64, _hotspot.Active != null, error);
        if (decision == RecoveryDecision.Retry)
            _hotspotDebounce.Start();
        return decision;
    }

    private void WarnHotspot()
    {
        _warnings.SetHotspot(() => (_hotspotError, _hotspotWarning));
        ShowPendingWarning();
    }

    private async Task UpdateHotspotAsync(HotspotAction action = HotspotAction.Check)
    {
        if (_exiting || _renderPath != null || !IsElevated) return;
        int version = _hotspotIntent.Begin(action);
        if (action != HotspotAction.Check)
        {
            _hotspotRecovery.Cancel();
            _hotspotAttempt?.Cancel();
        }
        await _hotspotGate.WaitAsync();
        try
        {
            if (_exiting || !_hotspotIntent.IsCurrent(version)) return;
            var before = _hotspot.Active;
            bool automatic = AppSettings.HotspotSplitEnabled;
            bool enabled = CanSplit && action.ShouldApply(automatic, before != null && _hotspotIntent.Requested);
            string target = AppSettings.HotspotAdapterId;
            using var attempt = new CancellationTokenSource();
            _hotspotAttempt = attempt;
            var previousWarning = _hotspotWarning;
            try
            {
                string? activeMessage = null;
                _hotspotWarning = await Task.Run(async () =>
                {
                    await _hotspot.EvaluateAsync(enabled, target, attempt.Token,
                        allowMissingTarget: action == HotspotAction.Check,
                        automatic: automatic && action == HotspotAction.Check);
                    if (_hotspot.Active is { } split && (before?.SameConnection(split) != true || action == HotspotAction.Apply))
                        activeMessage = HotspotCommands.WithProxyReminder(
                            $"公网 IPv4 → {split.Target.Name}，IPv6 → {split.Campus.Name}。", _hotspotNetwork);
                    return _hotspot.CheckAfterStop(target, explicitStop: action == HotspotAction.Stop);
                });
                _hotspotError = null;
                if (_exiting || attempt.IsCancellationRequested) return;
                var recovery = CheckRecovery();
                if (recovery == RecoveryDecision.Retry) return;
                bool report = recovery == RecoveryDecision.Report;
                if (activeMessage != null)
                    Notify("热点分流已生效", activeMessage, ToolTipIcon.Info);
                else if (_hotspotWarning is { } warning)
                {
                    if (report || warning != previousWarning || action == HotspotAction.Stop)
                        WarnHotspot();
                }
                else if (_hotspot.Active == null && (report || before != null || action == HotspotAction.Stop))
                    Notify("热点分流已停止", automatic && enabled
                        ? "已还原网络设置，等待热点重新连接。"
                        : "已还原本工具修改的设置。", ToolTipIcon.Info);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // A failed reapply (for example, loss of campus Wi-Fi) can leave the phone as the only exit.
                _hotspotWarning = await Task.Run(() => _hotspot.CheckAfterStop(target));
                if (_exiting || !_hotspotIntent.IsCurrent(version)) return;
                var recovery = CheckRecovery(ex);
                if (recovery == RecoveryDecision.Retry) return;
                bool repeated = _hotspotError == ex.Message && _hotspotWarning == previousWarning;
                if (action.ShouldNotifyFailure(ex, before != null, _hotspotWarning != null, repeated, recovery))
                {
                    _hotspotError = ex.Message;
                    WarnHotspot();
                }
                else if (!repeated)
                    _hotspotError = null;
            }
        }
        finally
        {
            _hotspotIntent.Complete(version, _hotspot.Active != null);
            _hotspotAttempt = null;
            _hotspotGate.Release();
        }
    }

    private ToolStripMenuItem BuildHotspotSplitMenu(ContextMenuStrip owner)
    {
        const string needAdmin = "需要管理员完整模式。请从右键菜单选择“以管理员身份运行”。";
        var root = Submenu("热点分流", "让公网 IPv4 走手机热点，IPv6 走校园网。\n分流会调整系统路由，其他应用也可能消耗手机流量。");
        var status = new ToolStripMenuItem { Enabled = false };
        var targets = Submenu("目标网卡（手机热点）", CanSplit
            ? "选择连接手机热点或 USB 共享的网卡。\n请先确认网卡名称，避免误选校园网。" : needAdmin);
        var toggle = new ToolStripMenuItem("自动分流（按网卡识别，不区分 Wi-Fi 名称）");
        var apply = new ToolStripMenuItem("立即应用")
        {
            ToolTipText = CanSplit
                ? "按当前选择的网卡尝试分流，不改变自动分流开关。\n请先连接校园网和手机热点，再选择目标网卡。" : needAdmin
        };
        var stop = new ToolStripMenuItem("停止并还原（关闭自动分流）");
        root.DropDownItems.AddRange(new ToolStripItem[] { status, new ToolStripSeparator(), targets, toggle, apply, stop });
        owner.Opening += (_, _) =>
        {
            var active = _hotspot.Active;
            bool unconfirmed = active != null && _routes?.Matches(active) != true;
            root.Text = _hotspotRecovery.Pending ? "热点分流（恢复中）"
                : unconfirmed ? "热点分流（出口待确认）"
                : active != null ? "热点分流（已分流）"
                : _hotspotWarning != null ? "热点分流（请检查出口）" : "热点分流";
            status.Text = _hotspotRecovery.Pending ? "正在恢复热点分流…"
                : _hotspotAttempt != null ? "正在检查网络…"
                : unconfirmed ? "尚未确认当前出口，请查看主窗口"
                : active != null ? $"IPv4 → {active.Target.Name}，IPv6 → {active.Campus.Name}"
                : _hotspotWarning?.Title ?? _hotspotError ?? (!CanSplit ? "需要管理员完整模式"
                    : AppSettings.HotspotSplitEnabled ? "等待连接" : "未开启");
            status.ToolTipText = _hotspotWarning?.Message ?? _hotspotError
                ?? (!CanSplit ? needAdmin
                    : unconfirmed ? "请在主窗口核对 IPv4 和 IPv6 的实际出口，确认后再下载。"
                    : active != null ? "这里显示分流指定的网卡，已建立的连接可能仍走原出口。"
                    : "这里显示当前分流状态。可在主窗口分别查看 IPv4 和 IPv6 出口。");
            toggle.Checked = AppSettings.HotspotSplitEnabled;
            targets.Enabled = apply.Enabled = toggle.Enabled = CanSplit;
            stop.Enabled = IsElevated && _renderPath == null;
            toggle.ToolTipText = !CanSplit ? needAdmin : toggle.Checked
                ? "取消勾选会停止分流，并尝试还原网络设置。\n如需停止使用手机流量，请断开热点。"
                : "连接所选网卡和校园网后自动尝试分流。\n同一无线网卡连接其他 Wi-Fi 时也可能触发。";
            stop.ToolTipText = !stop.Enabled ? needAdmin
                : "关闭自动分流，并尝试还原本工具改动的网络设置。\nWindows 仍可能使用手机流量，必要时请断开热点。";
        };
        root.DropDownOpening += async (_, _) =>
        {
            if (!CanSplit || _exiting) return;
            targets.DropDownItems.Clear();
            var loading = targets.DropDownItems.Add("正在读取网卡…");
            loading.Enabled = false;
            loading.ToolTipText = "正在查找已联网的网卡，请稍候。";
            try
            {
                var links = await Task.Run(_hotspotNetwork.Links);
                if (_exiting || root.IsDisposed) return;
                targets.DropDownItems.Clear();
                foreach (var link in links.Where(l => l.Id != _hotspot.Active?.Campus.Id))
                {
                    var item = new ToolStripMenuItem($"[{link.Index}] {link.Name}") {
                        Checked = link.Id.Equals(AppSettings.HotspotAdapterId, StringComparison.OrdinalIgnoreCase),
                        ToolTipText = $"将“{link.Name}”设为手机热点网卡。\n" +
                            (AppSettings.HotspotSplitEnabled || _hotspotIntent.Requested
                                ? "选择后会立即尝试通过这张网卡分流。"
                                : "选择后仅保存网卡。点击“立即应用”或开启自动分流即可使用。")
                    };
                    item.Click += async (_, _) =>
                    {
                        AppSettings.HotspotAdapterId = link.Id;
                        if (AppSettings.HotspotSplitEnabled || _hotspotIntent.Requested)
                            await UpdateHotspotAsync(HotspotAction.Apply);
                    };
                    targets.DropDownItems.Add(item);
                }
                if (targets.DropDownItems.Count == 0)
                {
                    var empty = targets.DropDownItems.Add("未找到联网网卡");
                    empty.Enabled = false;
                    empty.ToolTipText = "请连接手机热点或 USB 共享，再重新展开“热点分流”。";
                }
            }
            catch (Exception ex)
            {
                if (!_exiting && !root.IsDisposed)
                {
                    targets.DropDownItems.Clear();
                    var error = targets.DropDownItems.Add(ex.Message);
                    error.Enabled = false;
                    error.ToolTipText = "读取网卡失败，请检查网络连接后重新展开“热点分流”。";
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
        _hotspotRecovery.Cancel();
        _hotspotDebounce.Dispose();
        _hotspotWatchdog.Dispose();
        if (_renderPath != null || !IsElevated) return;
        _hotspotAttempt?.Cancel();
        await _hotspotGate.WaitAsync();
        try
        {
            var warning = await Task.Run(() =>
            {
                _hotspot.Restore();
                return _hotspot.CheckAfterStop(AppSettings.HotspotAdapterId);
            });
            // The tray icon disappears on exit, so a balloon here would be lost.
            if (warning != null)
                MessageBox.Show(warning.Message, warning.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"请下次以管理员身份启动以重试还原。\n{ex.Message}", "热点分流还原失败",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _hotspotGate.Release(); }
    }
}
