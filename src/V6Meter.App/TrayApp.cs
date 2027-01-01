using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;
using V6Meter.App.Ui;
using V6Meter.Core;
using V6Meter.Core.Aggregation;
using V6Meter.Core.Alerts;
using V6Meter.Core.Billing;
using V6Meter.Core.Campus;
using V6Meter.Core.Config;
using V6Meter.Core.Etw;
using V6Meter.Core.Formatting;
using V6Meter.Core.Hotspot;
using V6Meter.Core.Interfaces;
using V6Meter.Core.Startup;

namespace V6Meter.App;

/// <summary>
/// Owns everything: the engine, alerts, tray icon, taskbar widget and the main window. Engine ticks arrive
/// on a worker thread and are posted to the UI thread, where all state lives.
/// Admin mode (elevated): ETW, per-process, classified. User mode (not elevated, or ETW failed): NIC totals
/// split into v4/v6 by an estimate; no processes.
/// Only today's aggregates persist. The campus portal remains the source of the monthly record.
/// </summary>
internal sealed partial class TrayApp : ApplicationContext
{
    private readonly string _configPath = AppConfig.DefaultPath;
    private readonly SynchronizationContext _ui;
    private readonly TrayIcons _icons = new();
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly IMeterEngine _engine;
    private readonly RateAlerter _rateAlerter;
    private readonly RateHistory _v4History = new(), _v6History = new();
    private readonly DateTime _since = DateTime.Now;
    private long _campusRunBytes;
    private bool _systemProxy;
    private bool _quiet;
    private readonly TrayWarnings _warnings = new();
    private int _configRevision;
    private readonly FileSystemWatcher? _configWatcher;
    private readonly System.Windows.Forms.Timer _reloadDebounce = new() { Interval = 500 };
    private readonly CampusLoginRoutes _campusRoutes;
    private readonly CampusAutoLogin _autoLogin;
    private readonly CancellationTokenSource _autoLoginCts = new();
    private bool _announcedAutoLogin;
    private AutoLoginState _lastNotifiedLoginState;
    private readonly System.Windows.Forms.Timer _campusRefresh = new();
    private readonly CampusRefreshSchedule _campusSchedule = new();
    private TaskbarWidget? _widget;
    private readonly ToolStripMenuItem _autostartItem = new("开机自启");
    private bool _settingAutostart;
    private AppConfig _config;
    private MainForm? _form;
    private bool _hot;
    private CampusStatus? _campus;
    private CampusState _campusState;
    private int _campusRequest;
    private PublicRoutes? _routes;
    private long _nextRouteCheck;
    private bool _checkingRoutes;
    private DateTime _campusAt;
    private bool _exiting;
    private readonly string? _renderPath;
    private int _ticks;

    public MeterMode Mode => _engine.Mode;

    public static bool IsElevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public TrayApp(bool showWindow = false, string? renderPath = null)
    {
        // Ensure a sync context exists before the message loop starts so ticks can be posted to this thread.
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        _ui = SynchronizationContext.Current!;

        // Never fails: built-in defaults are used when the file is missing, unreadable or invalid.
        bool configOk = AppConfig.TryLoad(_configPath, out _config, out string? configLoadError);
        AppSettings.Initialize(_config.PortableMode);
        _renderPath = renderPath;
        _quiet = _config.GameMode && TaskbarWidget.IsFullscreenActive();
        var options = _config.ToClassifierOptions(out var configErrors);
        _rateAlerter = new RateAlerter(_config.AlertThresholdMbPerSec, _config.AlertSustainSeconds, TimeSpan.FromMinutes(_config.AlertCooldownMinutes))
        {
            SnoozedUntil = AppSettings.AlertsSnoozedUntil,
        };

        string? fallbackReason = null;
        if (IsElevated)
        {
            var admin = new MeterEngine(options);
            try
            {
                admin.Start();
                _engine = admin;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                admin.Dispose();
                fallbackReason = ex.Message;
                _engine = new UserModeEngine();
                _engine.Start();
            }
        }
        else
        {
            _engine = new UserModeEngine();
            _engine.Start();
        }
        _engine.Tick += snap => _ui.Post(_ => OnSnapshot(snap), null);

        _hotspot = new(_hotspotNetwork, new HotspotStore());
        _campusRoutes = new CampusLoginRoutes(_hotspotNetwork.Links, () => _hotspot.Active?.Campus);
        _autoLogin = new CampusAutoLogin(_campusRoutes.AttemptAsync);
        _autoLogin.Changed += () => _ui.Post(_ => OnAutoLoginChanged(), null);
        _autoLogin.LoggedIn += gateway => _ui.Post(_ => OnAutoLoggedIn(), null);

        _menu = BuildMenu();
        _tray = new NotifyIcon
        {
            Icon = _icons.Normal,
            Text = "v6meter",
            Visible = true,
            ContextMenuStrip = _menu,
        };
        _tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowMainWindow(); };
        _tray.BalloonTipClicked += (s, e) => { if (_lastNotifyWasRateAlert) AskSnooze(); };

        AppSettings.PreferenceError += OnPreferenceError;
        if (AppSettings.PreferenceWarning is { } warning) OnPreferenceError(warning);
        InitializeUsage();

        if (AppSettings.ShowTaskbarWidget)
            CreateWidget();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        try
        {
            _configWatcher = new FileSystemWatcher(Path.GetDirectoryName(_configPath)!, Path.GetFileName(_configPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            FileSystemEventHandler changed = (s, e) => _ui.Post(_ => { _reloadDebounce.Stop(); _reloadDebounce.Start(); }, null);
            _configWatcher.Changed += changed;
            _configWatcher.Created += changed;
            _configWatcher.Deleted += changed; // reload writes and applies the defaults
            _configWatcher.Renamed += (s, e) => changed(s, e);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException) { }
        _reloadDebounce.Tick += (s, e) => { _reloadDebounce.Stop(); ReloadConfig(); };

        if (!configOk)
            WarnConfig("配置文件有误，已使用默认设置", configLoadError ?? "");
        else if (configErrors.Count > 0)
            WarnConfig("配置文件有误", string.Join("\n", configErrors));
        if (fallbackReason != null)
            Warn(WarningSource.Monitor, "已切换到普通模式", $"无法创建 ETW 监控会话（{fallbackReason}），v4/v6 改为估算。", () => Mode == MeterMode.User);

        CheckAutostartLocation();
        _campusRefresh.Tick += async (_, _) =>
        {
            _campusRefresh.Stop();
            await RefreshCampusSilentlyAsync();
        };
        _ = RefreshCampusSilentlyAsync();
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        if (renderPath == null)
        {
            StartHotspot();
            if (AppSettings.CampusAutoLogin)
                _autoLogin.Account = CampusCredentials.Load();
            var token = _autoLoginCts.Token;
            _ = Task.Run(() => _autoLogin.RunAsync(token));
        }
        if (showWindow || renderPath != null)
            ShowMainWindow();
    }

    private static ToolStripMenuItem Submenu(string text, string help)
    {
        var item = new ToolStripMenuItem(text) { ToolTipText = help };
        // Each nested menu has its own tooltip setting, including when it changes parent.
        item.DropDown.ShowItemToolTips = true;
        return item;
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip { ShowItemToolTips = true };
        menu.Items.Add("打开主窗口", null, (s, e) => ShowMainWindow()).ToolTipText =
            "查看实时网速、今日流量和 IPv4 / IPv6 出口。\n关闭主窗口后，v6meter 仍在托盘运行。";
        var widgetItem = new ToolStripMenuItem("在任务栏显示速率")
        {
            Checked = AppSettings.ShowTaskbarWidget, CheckOnClick = true,
            ToolTipText = "在底部任务栏显示实时网速，可在“设置”中切换样式。\n取消勾选只隐藏数字，流量统计仍会继续。"
        };
        widgetItem.CheckedChanged += (s, e) => SetWidgetEnabled(widgetItem.Checked);
        menu.Items.Add(widgetItem);
        _autostartItem.Click += async (s, e) => await SetAutostartAsync(!_autostartItem.Checked);
        _autostartItem.ToolTipText = "勾选后，当前用户登录 Windows 约 10 秒后自动启动。\n更改此选项时，系统可能要求管理员确认。";
        menu.Items.Add(_autostartItem);
        menu.Opening += (s, e) => RefreshAutostart();
        AddCampusMenu(menu);
        menu.Items.Add("设置…", null, (s, e) => ShowSettings()).ToolTipText =
            "调整任务栏样式、全屏静默、热点预算和校园网提醒。\n切换便携模式后，需重启 v6meter 才会生效。";
        menu.Items.Add("编辑配置文件（高级）", null, (s, e) => OpenConfig()).ToolTipText =
            "用记事本打开程序目录下的 config.json，可修改网段等高级设置。\n保存后会自动读取，格式有误时继续使用上次有效配置。";
        if (Mode == MeterMode.User)
            menu.Items.Add("以管理员身份运行（显示进程、支持热点分流）", null, (s, e) => RestartElevated()).ToolTipText =
                "确认授权后重启 v6meter，尝试启用进程统计和热点分流功能。\n今日流量保留，本次统计重新开始。";
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (s, e) => Exit()).ToolTipText =
            "保存今日流量，停止监控和自动登录，退出托盘程序。\n如已分流，会尝试还原网络设置，但不会断开手机热点。";
        return menu;
    }

    /// <summary>"超速提醒" submenu: pause for an hour / for today, or resume. Its labels refresh on open.</summary>
    private ToolStripMenuItem BuildAlertMenu(ContextMenuStrip owner)
    {
        var root = Submenu("超速提醒", "暂停或恢复校园网下载超速通知。\n暂停期间仍会统计流量并显示超速高亮。");
        var status = new ToolStripMenuItem { Enabled = false };
        var resume = new ToolStripMenuItem("恢复提醒", null, (s, e) => SnoozeAlerts(default));
        root.DropDownItems.Add(status);
        root.DropDownItems.Add(new ToolStripSeparator());
        root.DropDownItems.Add("1 小时内不再提醒", null, (s, e) => SnoozeAlerts(RateAlerter.OneHourFrom(DateTime.Now))).ToolTipText =
            "从现在起暂停超速通知 1 小时。\n流量统计、超速高亮和热点预算提醒不受影响。";
        root.DropDownItems.Add("今天不再提醒", null, (s, e) => SnoozeAlerts(RateAlerter.EndOfDay(DateTime.Now))).ToolTipText =
            "暂停超速通知，明天零点自动恢复。\n即使重启 v6meter，暂停也会保持到零点。";
        root.DropDownItems.Add(resume);
        owner.Opening += (s, e) =>
        {
            bool snoozed = _rateAlerter.IsSnoozed(DateTime.Now);
            root.Text = snoozed ? "超速提醒（已暂停）" : "超速提醒";
            status.Text = snoozed ? $"已暂停，{SnoozeEndText(_rateAlerter.SnoozedUntil)}恢复" : "仅在校园网下提醒";
            string rate = Mode == MeterMode.User ? "校园网 IPv4 估算下载速率" : "校园网计费下载速率";
            status.ToolTipText = _rateAlerter.ThresholdMiBPerSec > 0
                ? $"{rate}连续 {_rateAlerter.SustainSeconds} 秒超过 {_rateAlerter.ThresholdMiBPerSec} MB/s 时提醒。\n可在“设置”中调整阈值和持续时间。"
                : "当前下载速率阈值为 0，超速提醒已关闭。\n在“设置”中输入大于 0 的阈值即可启用。";
            resume.Enabled = snoozed;
            resume.ToolTipText = snoozed ? "立即取消暂停，继续按“设置”中的阈值提醒。" : "当前没有暂停中的超速提醒。";
        };
        return root;
    }

    private static string SnoozeEndText(DateTime until) =>
        until == RateAlerter.EndOfDay(DateTime.Now) ? "明天" : until.Date == DateTime.Today ? $"{until:HH:mm} " : $"{until:M月d日 HH:mm} ";

    /// <summary>Sets (or with <c>default</c> clears) the snooze and remembers it across restarts.</summary>
    private void SnoozeAlerts(DateTime until)
    {
        _rateAlerter.SnoozedUntil = until;
        AppSettings.AlertsSnoozedUntil = until;
    }

    /// <summary>Clicked a rate-alert notification: offer to pause further ones.</summary>
    private void AskSnooze()
    {
        var hour = new TaskDialogButton("1 小时内不再提醒");
        var today = new TaskDialogButton("今天不再提醒");
        var keep = new TaskDialogButton("继续提醒");
        var page = new TaskDialogPage
        {
            Caption = "v6meter",
            Heading = "暂停超速提醒？",
            Text = "暂停期间不再弹出超速通知，超过阈值时任务栏上的 IPv4 速率仍会变红。\n之后也可以在托盘右键菜单的“超速提醒”里恢复。",
            Icon = TaskDialogIcon.Information,
            Buttons = { hour, today, keep },
            DefaultButton = keep,
        };
        var choice = TaskDialog.ShowDialog(page);
        if (choice == hour)
            SnoozeAlerts(RateAlerter.OneHourFrom(DateTime.Now));
        else if (choice == today)
            SnoozeAlerts(RateAlerter.EndOfDay(DateTime.Now));
    }

    private void SetWidgetEnabled(bool enabled)
    {
        AppSettings.ShowTaskbarWidget = enabled;
        if (enabled)
            CreateWidget();
        else
        {
            _widget?.Dispose();
            _widget = null;
        }
    }

    private void CreateWidget()
    {
        if (_widget != null)
            return;
        _widget = new TaskbarWidget { RightClickMenu = _menu };
        _widget.LeftClicked += (s, e) => ShowMainWindow();
        _widget.Show();
    }

    private async Task RefreshRoutesAsync()
    {
        if (_checkingRoutes || Environment.TickCount64 < _nextRouteCheck) return;
        _checkingRoutes = true;
        _nextRouteCheck = Environment.TickCount64 + (_form?.Visible == true ? 3000 : 15000);
        try
        {
            var (routes, proxy) = await Task.Run(() =>
            {
                var routes = PublicRoutes.Read(_hotspotNetwork.BestInterface);
                try { return (routes, _hotspotNetwork.HasSystemProxy()); }
                catch (Exception) { return (routes, false); }
            });
            if (!_exiting && _nextRouteCheck != 0) (_routes, _systemProxy) = (routes, proxy);
        }
        catch (Exception ex)
        {
            _routes = new PublicRoutes(default, default);
            _systemProxy = false;
            Trace.TraceWarning("Route display unavailable: {0}", ex.GetType().Name);
        }
        finally { _checkingRoutes = false; }
    }

    private void OnSnapshot(MeterSnapshot snap)
    {
        if (_exiting)
            return;

        _ = RefreshRoutesAsync();
        var network = NetworkView.Create(snap.Interfaces, _routes, _campusState, _hotspot.Active,
            _hotspotRecovery.Pending, snap.Total);
        _quiet = _config.GameMode && TaskbarWidget.IsFullscreenActive();
        ShowPendingWarning();
        bool canAlert = ObserveUsage(snap, network);
        _campusRunBytes = snap.CampusTotal is { } campus
            ? BillingRules.BilledBytes(campus, _config) : _usage.EstimatedCampusV4;
        var usage = new UsageView(_campusRunBytes, ProcessRanking.TotalDown(snap.Total),
            _since, Mode == MeterMode.User, _campus, _campusAt, QuotaBytes, network, AutoLoginNote(), HotspotBanner,
            _usage.Today, snap.Adapters, _systemProxy);

        var alert = _rateAlerter.Update(snap, _config, canAlert, NotificationsMuted);
        if (alert != null)
            Notify(usage.ShowEstimate ? "IPv4 计费估算偏高" : "IPv4 下载速率偏高", (Mode == MeterMode.User
                ? $"IPv4 流量约 {alert.MiBPerSec:F1} MB/s（估算）。以管理员身份运行可以看到是哪个进程。"
                : $"按本地规则统计 {alert.MiBPerSec:F1} MB/s，主要来自 {alert.ProcessName}") + "\n点击此通知可暂停提醒", ToolTipIcon.Warning, rateAlert: true);

        if (_rateAlerter.IsAbove != _hot)
        {
            _hot = _rateAlerter.IsAbove;
            _tray.Icon = _hot ? _icons.Hot : _icons.Normal;
        }
        _tray.Text = Tooltip(snap, network);
        var sec = snap.LastSecond;
        _v4History.Push(snap.Second, sec.V4(NetDirection.Recv), sec.V4(NetDirection.Send));
        _v6History.Push(snap.Second, sec.V6(NetDirection.Recv), sec.V6(NetDirection.Send));
        _widget?.SetRates(_v4History.Down, _v6History.Down, _v4History.Up + _v6History.Up, _hot, _config.WidgetLayout);

        _form?.UpdateView(snap, usage);

        if (_renderPath != null && ++_ticks == 12 && _form != null)
        {
            using var bmp = new Bitmap(_form.Width, _form.Height);
            _form.DrawToBitmap(bmp, new Rectangle(Point.Empty, _form.Size));
            bmp.Save(_renderPath, System.Drawing.Imaging.ImageFormat.Png);
            _widget?.SaveScreenCapture(Path.ChangeExtension(_renderPath, null) + "-taskbar.png");
            Exit();
        }
    }

    private string Tooltip(MeterSnapshot snap, NetworkView network)
    {
        string s = $"v4 ↓{ByteFormat.Compact(snap.LastSecond.V4(NetDirection.Recv))} | v6 ↓{ByteFormat.Compact(snap.LastSecond.V6(NetDirection.Recv))}";
        if (Mode == MeterMode.User)
            s += "（估算）";
        s += $"\n{network.State}";
        if (network.ShowHotspot) s += $" · 热点累计 {network.HotspotText}";
        s += $"\nv4 → {network.IPv4}  |  v6 → {network.IPv6}";
        return s.Length > 127 ? s[..127] : s;
    }

    private void ShowMainWindow()
    {
        _nextRouteCheck = 0;
        if (_form == null)
        {
            _form = new MainForm(Mode, _v4History, _v6History) { Icon = _icons.Normal };
            _form.QueryCampusClicked += async (s, e) => await QueryCampusAsync();
            _form.LoginCampusClicked += async (s, e) => await LoginCampusNowAsync();
            _form.OpenConfigClicked += (s, e) => ShowSettings();
            _form.RunAsAdminClicked += (s, e) => RestartElevated();
            _form.AutostartToggled += async (s, on) => await SetAutostartAsync(on);
            RefreshAutostart();
        }
        _form.Show();
        if (_form.WindowState == FormWindowState.Minimized)
            _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    /// <summary>Starts an elevated copy (UAC prompt) that waits for this process to exit, then exits.</summary>
    private void RestartElevated()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--show --after {Environment.ProcessId}")
            {
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // user cancelled the UAC prompt
        {
            return;
        }
        Exit();
    }

    private void RefreshAutostart()
    {
        bool on = Autostart.GetState() == AutostartState.On;
        _autostartItem.Checked = on;
        _form?.SetAutostart(on);
    }

    /// <summary>
    /// The exe was moved since autostart was turned on, so the task points at a missing file. Repoint it when
    /// we can do so silently; otherwise ask once rather than raising a UAC prompt at startup.
    /// </summary>
    private void CheckAutostartLocation()
    {
        if (_renderPath != null || Autostart.GetState() != AutostartState.Moved)
            return;
        if (IsElevated)
            _ = SetAutostartAsync(true);
        else
            Warn(WarningSource.Startup, "开机自启需要重新开启", "v6meter 换了位置，原来的开机自启已失效。请在托盘菜单中重新勾选“开机自启”。",
                () => Autostart.GetState() == AutostartState.Moved);
    }

    // Runs from click handlers (async void upstream): failures end in a message box, never an unhandled exception.
    private async Task SetAutostartAsync(bool on)
    {
        if (_settingAutostart)
            return;
        _settingAutostart = true;
        try
        {
            string? error = await Autostart.SetAsync(on);
            if (!string.IsNullOrEmpty(error))
                MessageBox.Show(_form, $"{(on ? "开启" : "关闭")}开机自启失败：\n{error}", "v6meter", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(_form, $"{(on ? "开启" : "关闭")}开机自启失败：\n{ex.Message}", "v6meter", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _settingAutostart = false;
            if (!_exiting)
                RefreshAutostart();
        }
    }

    private bool _querying;

    /// <summary>
    /// Only the latest request on the current network can update the usage card.
    /// </summary>
    private async Task<(CampusStatus? Status, string? Error)> TryQueryCampusAsync()
    {
        _campusRefresh.Stop();
        int request = ++_campusRequest;
        try
        {
            var status = await _campusRoutes.ReadAsync(_autoLoginCts.Token);
            if (request != _campusRequest || _exiting) return (null, "网络已变化，请重新检测");
            _campusState = CampusState.Detected;
            _campus = status;
            _campusAt = DateTime.Now;
            return (status, null);
        }
        catch (Exception ex)
        {
            // A failed adapter query must also invalidate the previous campus detection.
            if (ex is not (HttpRequestException or OperationCanceledException))
                System.Diagnostics.Trace.TraceWarning("Campus detection failed: {0}", ex.GetType().Name);
            if (request == _campusRequest && !_exiting)
            {
                _campusState = CampusState.Undetected;
                _campus = null;
                _rateAlerter.ResetStreak();
            }
            return (null, ex.Message);
        }
        finally
        {
            // A login or network change may already have scheduled a fresh check.
            if (!_exiting && request == _campusRequest && !_campusRefresh.Enabled)
                ScheduleCampusRefresh(_campusSchedule.AfterQuery(_campusState == CampusState.Detected, _campus != null));
        }
    }

    private void ScheduleCampusRefresh(TimeSpan delay)
    {
        if (_exiting || _renderPath != null) return;
        _campusRefresh.Stop();
        _campusRefresh.Interval = (int)delay.TotalMilliseconds;
        _campusRefresh.Start();
    }

    /// <summary>
    /// Silent background refresh after login, hourly and after each network change.
    /// </summary>
    private async Task RefreshCampusSilentlyAsync()
    {
        // Its own flag, so a click during a background query is never swallowed.
        if (_exiting) return;
        if (_querying || _refreshing)
        {
            ScheduleCampusRefresh(CampusRefreshSchedule.Settle);
            return;
        }
        _refreshing = true;
        try { await TryQueryCampusAsync(); }
        finally { _refreshing = false; }
    }

    private bool _refreshing;

    private void InvalidateNetwork()
    {
        // Stop attributing ETW events immediately, even if UI callbacks are queued.
        lock (_scopeLock)
        {
            _pendingChanges++;
            if (_engine is MeterEngine admin) admin.SetScope(default);
        }
        _ui.Post(_ =>
        {
            lock (_scopeLock) _pendingChanges--;
            if (_exiting) return;
            _usage.InvalidateNetwork();
            _routes = null;
            _systemProxy = false;
            _nextRouteCheck = 0;
            ++_campusRequest;
            _campusState = CampusState.Checking;
            _campus = null;
            _rateAlerter.ResetStreak();
            _campusSchedule.NetworkChanged();
            ScheduleCampusRefresh(CampusRefreshSchedule.Settle);
        }, null);
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        _autoLogin.NetworkChanged();
        ScheduleHotspotCheck();
        InvalidateNetwork();
    }

    private void OnNetworkAvailabilityChanged(object? sender, System.Net.NetworkInformation.NetworkAvailabilityEventArgs e)
    {
        InvalidateNetwork();
        ScheduleHotspotCheck();
        _autoLogin.NetworkChanged();
    }

    /// <summary>"自动登录校园网" submenu: status, on/off, account. Labels refresh when the menu opens.</summary>
    private ToolStripMenuItem BuildAutoLoginMenu(ContextMenuStrip owner)
    {
        var root = Submenu("自动登录校园网", "查看登录状态，管理校园网账号和掉线后的自动重连。");
        var status = new ToolStripMenuItem { Enabled = false };
        var toggle = new ToolStripMenuItem("开启自动登录");
        toggle.Click += (s, e) => SetAutoLogin(!AppSettings.CampusAutoLogin);
        var forget = new ToolStripMenuItem("删除保存的账号密码", null, (s, e) => ForgetCampusAccount());
        root.DropDownItems.Add(status);
        root.DropDownItems.Add(new ToolStripSeparator());
        root.DropDownItems.Add(toggle);
        root.DropDownItems.Add("设置账号密码…", null, (s, e) => EditCampusAccount()).ToolTipText =
            "填写或更新校园网账号，并选择是否自动登录。\n账号密码保存在当前用户的 Windows 凭据管理器中。";
        root.DropDownItems.Add(forget);
        owner.Opening += (s, e) =>
        {
            bool on = AppSettings.CampusAutoLogin && _autoLogin.Account != null;
            toggle.Checked = on;
            toggle.ToolTipText = on
                ? "取消勾选后停止自动登录，保留已保存的账号密码。\n不会断开当前校园网连接。"
                : "启动、切换网络或唤醒后检查校园网，掉线时尝试登录。\n首次开启需要填写校园网账号密码。";
            status.Text = on ? AutoLoginStatusText() : "未开启";
            status.ToolTipText = !on ? "自动登录已关闭，仍可在主窗口手动登录。"
                : _autoLogin.State == AutoLoginState.WrongCredentials
                    ? "账号或密码有误，已停止重试。请在下方更新账号密码。"
                    : "这里显示最近一次校园网检查结果。\n在线期间每 5 分钟复查一次。";
            root.Text = on && _autoLogin.State == AutoLoginState.WrongCredentials
                ? "自动登录校园网（已停止）" : "自动登录校园网";
        };
        root.DropDownOpening += (_, _) =>
        {
            forget.Enabled = _autoLogin.Account != null || CampusCredentials.Load() != null;
            forget.ToolTipText = forget.Enabled
                ? "确认后删除本机保存的校园网账号密码，并关闭自动登录。\n不会注销学校账户或断开当前连接。"
                : "当前 Windows 用户没有保存校园网账号密码。";
        };
        return root;
    }

    private string AutoLoginStatusText() => _autoLogin.State switch
    {
        AutoLoginState.Starting => "正在检查网络…",
        AutoLoginState.Online => _autoLogin.LoggedInVia is { } g ? $"已在线（通过 {g} 登录）" : "已在线",
        AutoLoginState.NoCampus => _autoLogin.Message ?? "等待连接校园网…",
        AutoLoginState.Blocked => $"{_autoLogin.Message}，稍后重试",
        AutoLoginState.Retrying => $"登录没成功，稍后重试：{_autoLogin.Message}",
        AutoLoginState.WrongCredentials => $"{_autoLogin.Message}，已停止，请修改账号密码",
        _ => _autoLogin.Message ?? "",
    };

    /// <summary>Card note for the states the user should act on or know about; null otherwise.</summary>
    private string? AutoLoginNote() => AppSettings.CampusAutoLogin ? _autoLogin.State switch
    {
        AutoLoginState.WrongCredentials => $"自动登录已停止：{_autoLogin.Message}。请在托盘菜单里修改账号密码",
        AutoLoginState.Blocked => $"自动登录失败：{_autoLogin.Message}",
        AutoLoginState.Retrying => $"自动登录没成功，稍后重试：{_autoLogin.Message}",
        _ => null,
    } : null;

    private void SetAutoLogin(bool on)
    {
        if (on)
        {
            var account = CampusCredentials.Load();
            if (account == null)
            {
                EditCampusAccount(autoLoginDefault: true);
                return;
            }
            AppSettings.CampusAutoLogin = true;
            _autoLogin.Account = account;
        }
        else
        {
            AppSettings.CampusAutoLogin = false;
            _autoLogin.Account = null;
        }
    }

    /// <summary>Asks for the account; saves it and applies the auto-login checkbox. Returns the saved account, or null if cancelled.</summary>
    /// <param name="autoLoginDefault">Initial state of the checkbox; defaults to the current setting (on for a first setup).</param>
    private CampusAccount? EditCampusAccount(bool? autoLoginDefault = null)
    {
        var current = CampusCredentials.Load();
        using var dialog = new CampusAccountDialog(current, autoLoginDefault ?? (current == null || AppSettings.CampusAutoLogin));
        if (dialog.ShowDialog(_form) != DialogResult.OK)
            return null;
        var account = dialog.Result;
        try
        {
            CampusCredentials.Save(account);
        }
        catch (Win32Exception ex)
        {
            MessageBox.Show(_form, $"保存账号密码失败：{ex.Message}", "自动登录校园网", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
        AppSettings.CampusAutoLogin = dialog.AutoLogin;
        _lastNotifiedLoginState = default;
        _autoLogin.Account = dialog.AutoLogin ? account : null;
        return account;
    }

    private bool _loggingIn;

    /// <summary>
    /// The "登录校园网" button: log in once now with the saved account (asking for one first if there is none)
    /// and say what happened. Runs from a click handler (async void upstream), so every failure ends in a box.
    /// </summary>
    private async Task LoginCampusNowAsync()
    {
        if (_loggingIn)
            return;
        var account = CampusCredentials.Load() ?? EditCampusAccount();
        if (account == null)
            return;
        _loggingIn = true;
        _form?.SetLoginBusy(true);
        LoginAttempt attempt;
        try
        {
            attempt = await _autoLogin.LoginNowAsync(account, _autoLoginCts.Token); // serialized with the auto-login loop
        }
        catch (OperationCanceledException) when (_exiting)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            attempt = new LoginAttempt(AttemptResult.NoCampus, Message: "网络或账号已变化，本次登录已取消。请重新检测校园网。");
        }
        catch (Exception ex)
        {
            attempt = new LoginAttempt(AttemptResult.Failed, Message: ex.Message);
        }
        finally
        {
            _loggingIn = false;
            if (!_exiting)
                _form?.SetLoginBusy(false);
        }
        if (_exiting)
            return;

        const string title = "登录校园网";
        switch (attempt.Result)
        {
            case AttemptResult.AlreadyOnline:
                if (_autoLogin.State == AutoLoginState.GaveUp) _autoLogin.NetworkChanged();
                _ = RefreshCampusSilentlyAsync();
                MessageBox.Show(_form, "已经在线了，不用再登录。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;
            case AttemptResult.LoggedIn:
                _autoLogin.NetworkChanged(); // let the auto-login status catch up
                _ = RefreshCampusSilentlyAsync();
                MessageBox.Show(_form, $"登录成功（{attempt.Gateway}）。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;
            case AttemptResult.LoggedInButOffline:
                MessageBox.Show(_form, "学校系统显示你已经登录了，但还是上不了外网。\n\n可能正处在学校的断网时段，或者账号欠费、流量超限。", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;
            case AttemptResult.NoCampus:
                MessageBox.Show(_form, attempt.Message ?? "请检查电脑是否已连上校园网。", title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                break;
            case AttemptResult.WrongCredentials:
                if (MessageBox.Show(_form, $"{attempt.Message}。现在修改账号密码吗？", title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes
                    && EditCampusAccount() != null)
                    await LoginCampusNowAsync();
                break;
            default:
                MessageBox.Show(_form, $"没有登录成功：{attempt.Message}。\n\n可能是账号欠费、流量超限，或者正处在学校的断网时段。", title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                break;
        }
    }

    private void ForgetCampusAccount()
    {
        if (MessageBox.Show(_form, "删除保存的校园网账号密码，并关闭自动登录？", "自动登录校园网", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;
        try { CampusCredentials.Delete(); }
        catch (Win32Exception ex)
        {
            MessageBox.Show(_form, $"删除失败：{ex.Message}", "自动登录校园网", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        AppSettings.CampusAutoLogin = false;
        _autoLogin.Account = null;
    }

    private void OnAutoLoginChanged()
    {
        if (_exiting)
            return;
        var state = _autoLogin.State;
        // Only the states that need the user, once each until something else happens.
        if (state != _lastNotifiedLoginState && state is AutoLoginState.WrongCredentials or AutoLoginState.Blocked)
        {
            _lastNotifiedLoginState = state;
            Warn(WarningSource.Login, state == AutoLoginState.WrongCredentials ? "校园网自动登录已停止" : "校园网登录受限",
                state == AutoLoginState.WrongCredentials
                    ? $"{_autoLogin.Message}。请在托盘菜单“自动登录校园网”里修改账号密码。"
                    : $"{_autoLogin.Message}。v6meter 会隔一段时间再试。",
                () => _autoLogin.State == state);
        }
        else if (state is AutoLoginState.Online or AutoLoginState.Off or AutoLoginState.Starting)
        {
            _lastNotifiedLoginState = state;
        }
    }

    private void OnAutoLoggedIn()
    {
        if (_exiting)
            return;
        if (!_announcedAutoLogin)
        {
            _announcedAutoLogin = true;
            Notify("已自动登录校园网", "掉线后 v6meter 会自动重新登录。", ToolTipIcon.Info);
        }
        _ = RefreshCampusSilentlyAsync();
    }

    // Runs from a button click (async void upstream): every failure must end in a message box, never an unhandled exception.
    private async Task QueryCampusAsync()
    {
        if (_querying)
            return;
        _querying = true;
        _form?.SetQueryBusy(true);
        try
        {
            await QueryCampusCoreAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(_form, $"查询失败：{ex.Message}", "查询校园网用量", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _querying = false;
            if (!_exiting) _form?.SetQueryBusy(false);
        }
    }

    private async Task QueryCampusCoreAsync()
    {
        var (status, error) = await TryQueryCampusAsync();
        if (_exiting) return;
        if (status == null)
        {
            string message = error == null ? "已识别校园网，暂未查到本月用量。请确认已登录校园网。"
                : $"暂时无法读取校园网认证页。仍可查看本机流量。\n\n{error}";
            MessageBox.Show(_form, message, "检测校园网", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        long quota = QuotaBytes;

        var text = new System.Text.StringBuilder();
        text.AppendLine($"使用时长：{status.Minutes / 60} 小时 {status.Minutes % 60} 分钟");
        text.AppendLine($"已用流量：{CampusSize(status.ActualFlowBytes)}");
        text.AppendLine($"　　（学校系统显示 {CampusSize(status.ReportedFlowBytes)}，实际用量是显示值的 {CampusPortal.ReportedFlowFactor} 倍）");
        if (quota > 0)
            text.AppendLine($"月限额：{ByteFormat.Size(quota)}，已用 {100.0 * status.ActualFlowBytes / quota:F1}%");
        text.AppendLine($"账户余额：{status.BalanceYuan:F2} 元");
        text.AppendLine();
        text.AppendLine(Mode == MeterMode.Admin
            ? $"本次运行（{_since:HH:mm} 起）校园网计费估算：{ByteFormat.Size(_campusRunBytes)}"
            : $"本次运行（{_since:HH:mm} 起）校园网 IPv4 下行估算：{ByteFormat.Size(_campusRunBytes)}");
        text.AppendLine("只统计已确认的校园网时段，未确认的多网流量不计入此估算。");
        text.AppendLine();
        text.Append("提示：" + CampusPortal.HolidayNote);
        MessageBox.Show(_form, text.ToString(), "校园网用量", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private long QuotaBytes => (long)(_config.MonthlyV4QuotaGb * 1073741824);

    /// <summary>Same units as the campus page (MB below 1 GB, three decimals).</summary>
    private static string CampusSize(long bytes) =>
        bytes < 1L << 30 ? $"{bytes / 1048576.0:F3} MB" : $"{bytes / 1073741824.0:F3} GB";

    private void OpenConfig()
    {
        if (!File.Exists(_configPath))
            AppConfig.TryLoad(_configPath, out _, out _); // writes the default file if possible
        if (!File.Exists(_configPath))
        {
            MessageBox.Show(_form, $"无法在程序目录创建配置文件：\n{_configPath}\n\n请把 v6meter 放到有写入权限的文件夹，或以管理员身份运行。", "v6meter", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Process.Start(new ProcessStartInfo("notepad.exe", $"\"{_configPath}\"") { UseShellExecute = true });
    }

    private void ReloadConfig()
    {
        // A broken edit keeps the last working config instead of falling back to defaults.
        if (!AppConfig.TryLoad(_configPath, out var cfg, out string? error))
        {
            WarnConfig("配置文件有误，未生效", error ?? "");
            return;
        }
        ApplyConfig(cfg);
    }

    private void ApplyConfig(AppConfig cfg)
    {
        var options = cfg.ToClassifierOptions(out var errors);
        // Deleting the file triggers two reloads (deleted, then the default file written back); notify once.
        if (JsonSerializer.Serialize(cfg, AppConfig.JsonOptions) == JsonSerializer.Serialize(_config, AppConfig.JsonOptions))
        {
            // A repaired file may match the active settings. A duplicate watcher event for
            // an invalid entry, however, must not discard its pending fullscreen warning.
            if (errors.Count == 0) _configRevision++;
            return;
        }
        _configRevision++;
        bool restart = cfg.PortableMode != _config.PortableMode;
        if (cfg.AlertThresholdMbPerSec != _config.AlertThresholdMbPerSec ||
            cfg.AlertSustainSeconds != _config.AlertSustainSeconds || cfg.Nat64IsBilled != _config.Nat64IsBilled)
            _rateAlerter.ResetStreak();
        _config = cfg;
        _engine.UpdateOptions(options);
        _rateAlerter.ThresholdMiBPerSec = cfg.AlertThresholdMbPerSec;
        _rateAlerter.SustainSeconds = cfg.AlertSustainSeconds;
        _rateAlerter.Cooldown = TimeSpan.FromMinutes(cfg.AlertCooldownMinutes);
        if (errors.Count > 0)
            WarnConfig("配置已重新加载（部分条目有误）", string.Join("\n", errors));
        else
            Notify("配置已重新加载", restart ? "便携模式将在下次启动时切换，其他设置已生效。" : "新的设置已生效。", ToolTipIcon.Info);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _engine.NotifyResumed();
            InvalidateNetwork();
            ScheduleHotspotCheck(resumed: true);
            _autoLogin.NetworkChanged();
        }
    }

    // NotifyIcon has one notification slot, so a click always belongs to the last one shown.
    private bool _lastNotifyWasRateAlert;

    private bool NotificationsMuted => _warnings.Muted(_quiet, Environment.TickCount64);

    private void WarnConfig(string title, string text)
    {
        int revision = _configRevision;
        Warn(WarningSource.Config, title, text, () => revision == _configRevision);
    }

    private void Warn(WarningSource source, string title, string text, Func<bool> stillApplies)
    {
        _warnings.Set(source, title, text, stillApplies);
        ShowPendingWarning();
    }

    private void ShowPendingWarning()
    {
        if (!_exiting && _warnings.Take(_quiet, Environment.TickCount64) is { } warning)
            Notify(warning.Title, warning.Text, ToolTipIcon.Warning);
    }

    private void Notify(string title, string text, ToolTipIcon icon, bool rateAlert = false)
    {
        if (NotificationsMuted || _exiting) return;
        _lastNotifyWasRateAlert = rateAlert;
        _tray.ShowBalloonTip(5000, title, string.IsNullOrEmpty(text) ? " " : text, icon);
        _warnings.Shown(Environment.TickCount64);
    }

    private async void Exit()
    {
        if (_exiting)
            return;
        _exiting = true;
        AppSettings.PreferenceError -= OnPreferenceError;
        var lastSave = FlushUsageAsync();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _autoLoginCts.Cancel();
        await ShutdownHotspotAsync();
        await lastSave;
        _campusRefresh.Dispose();
        _configWatcher?.Dispose();
        _engine.Dispose();
        _widget?.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _icons.Dispose();
        _form?.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_exiting)
            Exit();
        base.Dispose(disposing);
    }
}
