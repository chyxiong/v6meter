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
/// Usage is only counted for the current run and never stored: the campus portal is the monthly record.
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
    private readonly DateTime _since = DateTime.Now;
    private long _runBytes;
    private readonly FileSystemWatcher? _configWatcher;
    private readonly System.Windows.Forms.Timer _reloadDebounce = new() { Interval = 500 };
    private readonly CampusNetwork _campusNet;
    private readonly CampusAutoLogin _autoLogin;
    private readonly CancellationTokenSource _autoLoginCts = new();
    private bool _announcedAutoLogin;
    private AutoLoginState _lastNotifiedLoginState;
    private readonly System.Windows.Forms.Timer _campusRefresh = new() { Interval = (int)TimeSpan.FromHours(1).TotalMilliseconds };
    // Addresses change in bursts while a link comes up; query once it has settled.
    private readonly System.Windows.Forms.Timer _networkDebounce = new() { Interval = (int)TimeSpan.FromSeconds(10).TotalMilliseconds };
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
        _campusNet = new CampusNetwork(() => _hotspot.Active?.Campus.Index);
        _autoLogin = new CampusAutoLogin(_campusNet);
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
            Notify("配置文件有误，已使用默认设置", configLoadError ?? "", ToolTipIcon.Warning);
        else if (configErrors.Count > 0)
            Notify("配置文件有误", string.Join("\n", configErrors), ToolTipIcon.Warning);
        if (fallbackReason != null)
            Notify("已切换到普通模式", $"无法创建 ETW 监控会话（{fallbackReason}），v4/v6 改为估算。", ToolTipIcon.Warning);

        _renderPath = renderPath;
        CheckAutostartLocation();
        _ = AutoQueryCampusAsync().ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // never surfaces errors
        _campusRefresh.Tick += async (s, e) => await RefreshCampusSilentlyAsync();
        _networkDebounce.Tick += async (s, e) => { _networkDebounce.Stop(); await RefreshCampusSilentlyAsync(); };
        if (renderPath == null)
            _campusRefresh.Start();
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

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开主窗口", null, (s, e) => ShowMainWindow());
        var widgetItem = new ToolStripMenuItem("在任务栏显示速率") { Checked = AppSettings.ShowTaskbarWidget, CheckOnClick = true };
        widgetItem.CheckedChanged += (s, e) => SetWidgetEnabled(widgetItem.Checked);
        menu.Items.Add(widgetItem);
        _autostartItem.Click += async (s, e) => await SetAutostartAsync(!_autostartItem.Checked);
        menu.Items.Add(_autostartItem);
        menu.Opening += (s, e) => RefreshAutostart();
        menu.Items.Add(BuildAlertMenu(menu));
        menu.Items.Add(BuildAutoLoginMenu(menu));
        menu.Items.Add(BuildHotspotSplitMenu(menu));
        menu.Items.Add("打开配置文件", null, (s, e) => OpenConfig());
        if (Mode == MeterMode.User)
            menu.Items.Add("以管理员身份运行（显示进程、支持热点分流）", null, (s, e) => RestartElevated());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (s, e) => Exit());
        return menu;
    }

    /// <summary>"超速提醒" submenu: pause for an hour / for today, or resume. Its labels refresh on open.</summary>
    private ToolStripMenuItem BuildAlertMenu(ContextMenuStrip owner)
    {
        var root = new ToolStripMenuItem("超速提醒");
        var status = new ToolStripMenuItem { Enabled = false };
        var resume = new ToolStripMenuItem("恢复提醒", null, (s, e) => SnoozeAlerts(default));
        root.DropDownItems.Add(status);
        root.DropDownItems.Add(new ToolStripSeparator());
        root.DropDownItems.Add("1 小时内不再提醒", null, (s, e) => SnoozeAlerts(RateAlerter.OneHourFrom(DateTime.Now)));
        root.DropDownItems.Add("今天不再提醒", null, (s, e) => SnoozeAlerts(RateAlerter.EndOfDay(DateTime.Now)));
        root.DropDownItems.Add(resume);
        owner.Opening += (s, e) =>
        {
            bool snoozed = _rateAlerter.IsSnoozed(DateTime.Now);
            root.Text = snoozed ? "超速提醒（已暂停）" : "超速提醒";
            status.Text = snoozed ? $"已暂停，{SnoozeEndText(_rateAlerter.SnoozedUntil)}恢复" : "提醒已开启";
            resume.Enabled = snoozed;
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
            var routes = await Task.Run(() => PublicRoutes.Read(_hotspotNetwork.BestInterface));
            if (!_exiting && _nextRouteCheck != 0) _routes = routes;
        }
        catch (Exception ex)
        {
            _routes = new PublicRoutes(default, default);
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
        // Keep the queried comparison independent of which metric is currently on the card.
        _runBytes = Mode == MeterMode.Admin ? BillingRules.BilledBytes(snap.Total, _config) : snap.Total.V4(NetDirection.Recv);
        var usage = new UsageView(_runBytes, ProcessRanking.TotalDown(snap.Total),
            _since, Mode == MeterMode.User, _campus, _campusAt, QuotaBytes, network, AutoLoginNote(), HotspotBanner);

        // Rate alert on billed download. Admin mode names the top process; user mode only has the estimated total.
        long billedDown = BillingRules.BilledDown(snap.LastSecond, _config);
        (string Key, string Name)? top = Mode == MeterMode.User
            ? ("*", "")
            : snap.Processes
                .Select(p => (p, b: BillingRules.BilledDown(p.LastSecond, _config)))
                .Where(x => x.b > 0)
                .OrderByDescending(x => x.b)
                .Select(x => ((string Key, string Name)?)(x.p.Identity.Key, x.p.Identity.DisplayName))
                .FirstOrDefault();
        var alert = _rateAlerter.Update(snap.Time, billedDown, top);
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
        _widget?.SetRates(snap.LastSecond.V4(NetDirection.Recv), snap.LastSecond.V6(NetDirection.Recv), _hot);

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
            _form = new MainForm(Mode) { Icon = _icons.Normal };
            _form.QueryCampusClicked += async (s, e) => await QueryCampusAsync();
            _form.LoginCampusClicked += async (s, e) => await LoginCampusNowAsync();
            _form.OpenConfigClicked += (s, e) => OpenConfig();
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
            Notify("开机自启需要重新开启", "v6meter 换了位置，原来的开机自启已失效。请在托盘菜单中重新勾选“开机自启”。", ToolTipIcon.Warning);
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
        int request = ++_campusRequest;
        int? index = _hotspot.Active?.Campus.Index;
        try
        {
            var status = await CampusPortal.ReadAsync(_autoLoginCts.Token, () => index);
            if (request != _campusRequest || _exiting) return (null, "网络已变化，请重新检测");
            _campusState = CampusState.Detected;
            _campus = status;
            _campusAt = DateTime.Now;
            return (status, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            if (request == _campusRequest && !_exiting)
            {
                _campusState = CampusState.Undetected;
                _campus = null;
            }
            return (null, ex.Message);
        }
    }

    /// <summary>
    /// Queries once at startup, silently. When started at logon the network may not be up yet, so a failure
    /// is retried a couple of times; if nothing works the card simply shows no campus figure.
    /// </summary>
    private async Task AutoQueryCampusAsync()
    {
        foreach (var delay in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2) })
        {
            await Task.Delay(delay);
            if (_exiting || _campus != null)
                return;
            if (_querying || _refreshing || _networkDebounce.Enabled)
                continue;
            if ((await TryQueryCampusAsync()).Status != null)
                return;
        }
    }

    /// <summary>
    /// Silent background refresh after login, hourly and after each network change.
    /// </summary>
    private async Task RefreshCampusSilentlyAsync()
    {
        // Its own flag, so a click during a background query is never swallowed.
        if (_exiting || _querying || _refreshing)
        {
            if (!_exiting && _campusState == CampusState.Checking) _networkDebounce.Start();
            return;
        }
        _refreshing = true;
        try { await TryQueryCampusAsync(); }
        finally { _refreshing = false; }
    }

    private bool _refreshing;

    private void InvalidateNetwork() => _ui.Post(_ =>
    {
        if (_exiting) return;
        _routes = null;
        _nextRouteCheck = 0;
        ++_campusRequest;
        _campusState = CampusState.Checking;
        _campus = null;
        _networkDebounce.Stop();
        _networkDebounce.Start();
    }, null);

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
        if (e.IsAvailable)
            _autoLogin.NetworkChanged();
    }

    /// <summary>"自动登录校园网" submenu: status, on/off, account. Labels refresh when the menu opens.</summary>
    private ToolStripMenuItem BuildAutoLoginMenu(ContextMenuStrip owner)
    {
        var root = new ToolStripMenuItem("自动登录校园网");
        var status = new ToolStripMenuItem { Enabled = false };
        var toggle = new ToolStripMenuItem("开启自动登录");
        toggle.Click += (s, e) => SetAutoLogin(!AppSettings.CampusAutoLogin);
        var forget = new ToolStripMenuItem("删除保存的账号密码", null, (s, e) => ForgetCampusAccount());
        root.DropDownItems.Add(status);
        root.DropDownItems.Add(new ToolStripSeparator());
        root.DropDownItems.Add(toggle);
        root.DropDownItems.Add("设置账号密码…", null, (s, e) => EditCampusAccount());
        root.DropDownItems.Add(forget);
        owner.Opening += (s, e) =>
        {
            bool on = AppSettings.CampusAutoLogin && _autoLogin.Account != null;
            toggle.Checked = on;
            status.Text = on ? AutoLoginStatusText() : "未开启";
            root.Text = on && _autoLogin.State is AutoLoginState.WrongCredentials or AutoLoginState.Blocked
                ? "自动登录校园网（已停止）" : "自动登录校园网";
            forget.Enabled = _autoLogin.Account != null || CampusCredentials.Load() != null;
        };
        return root;
    }

    private string AutoLoginStatusText() => _autoLogin.State switch
    {
        AutoLoginState.Starting => "正在检查网络…",
        AutoLoginState.Online => _autoLogin.LoggedInVia is { } g ? $"已在线（通过 {g} 登录）" : "已在线",
        AutoLoginState.NoCampus => "等待连接校园网…",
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
        catch (OperationCanceledException)
        {
            return; // exiting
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
                MessageBox.Show(_form, "连不上学校的登录网关。\n\n请检查电脑是否已经连上校园网（宿舍网线或校园 Wi-Fi）。", title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
            Notify("校园网自动登录已停止",
                state == AutoLoginState.WrongCredentials
                    ? $"{_autoLogin.Message}。请在托盘菜单“自动登录校园网”里修改账号密码。"
                    : $"{_autoLogin.Message}。v6meter 会隔一段时间再试。",
                ToolTipIcon.Warning);
        }
        else if (state == AutoLoginState.Online)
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
            ? $"本次运行（{_since:HH:mm} 起）按本地规则估算：{ByteFormat.Size(_runBytes)}，可能包含其他网络流量。"
            : $"本次运行（{_since:HH:mm} 起）的 IPv4 下行（估算）：{ByteFormat.Size(_runBytes)}");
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
            Notify("配置文件有误，未生效", error ?? "", ToolTipIcon.Warning);
            return;
        }
        // Deleting the file triggers two reloads (deleted, then the default file written back); notify once.
        if (JsonSerializer.Serialize(cfg, AppConfig.JsonOptions) == JsonSerializer.Serialize(_config, AppConfig.JsonOptions))
            return;
        var options = cfg.ToClassifierOptions(out var errors);
        _config = cfg;
        _engine.UpdateOptions(options);
        _rateAlerter.ThresholdMiBPerSec = cfg.AlertThresholdMbPerSec;
        _rateAlerter.SustainSeconds = cfg.AlertSustainSeconds;
        _rateAlerter.Cooldown = TimeSpan.FromMinutes(cfg.AlertCooldownMinutes);
        Notify(errors.Count > 0 ? "配置已重新加载（部分条目有误）" : "配置已重新加载", errors.Count > 0 ? string.Join("\n", errors) : "新的设置已生效。",
            errors.Count > 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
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

    private void Notify(string title, string text, ToolTipIcon icon, bool rateAlert = false)
    {
        _lastNotifyWasRateAlert = rateAlert;
        _tray.ShowBalloonTip(5000, title, string.IsNullOrEmpty(text) ? " " : text, icon);
    }

    private async void Exit()
    {
        if (_exiting)
            return;
        _exiting = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _autoLoginCts.Cancel();
        await ShutdownHotspotAsync();
        _campusNet.Dispose();
        _campusRefresh.Dispose();
        _networkDebounce.Dispose();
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
