using System.Data;
using V6Meter.App.Ui;
using V6Meter.Core;
using V6Meter.Core.Aggregation;
using V6Meter.Core.Campus;
using V6Meter.Core.Etw;
using V6Meter.Core.Formatting;
using V6Meter.Core.Interfaces;
using V6Meter.Core.Model;

namespace V6Meter.App;

/// <summary>What the usage card shows.</summary>
/// <param name="RuleBytes">Local billing estimate during verified campus intervals this run.</param>
/// <param name="Campus">The last campus query this run, if any (its flow is already the actual, ×2, figure).</param>
/// <param name="LoginNote">A campus auto-login problem worth showing on the card, if any.</param>
internal sealed record UsageView(long RuleBytes, long DownloadBytes, DateTime Since, bool UserMode, CampusStatus? Campus, DateTime CampusAt,
    long QuotaBytes, NetworkView Network, string? LoginNote = null, string? HotspotWarning = null,
    DailyUsage? Today = null, IReadOnlyList<AdapterRate>? Adapters = null, bool SystemProxy = false)
{
    public bool ShowEstimate => !UserMode && Network.CanAlert;
    public long DisplayBytes => ShowEstimate ? RuleBytes : Today?.Download ?? DownloadBytes;
}

/// <summary>
/// Main window. Everything except the process table is custom-painted (no per-value child controls),
/// and nothing is updated while the window is hidden, so a visible window costs one repaint per second.
/// </summary>
internal sealed class MainForm : Form
{
    private enum TrafficPage { Cumulative, Live, Adapters }
    private const string HyperVHint = "检测到物理网卡绑定在 Hyper-V 外部虚拟交换机上，本机流量按 vEthernet 统计。";

    private readonly MeterMode _mode;
    private readonly RateCard _v4;
    private readonly RateCard _v6;
    private readonly UsageCard _usage = new();
    private readonly NetworkBar _network = new() { Dock = DockStyle.Fill };
    private readonly Banner _banner = new() { Dock = DockStyle.Fill };
    private readonly Card _tableCard = new();
    private readonly TableLayoutPanel _tools = new() { Dock = DockStyle.Top, Margin = Padding.Empty, RowCount = 1 };
    private readonly Label _connection = new()
    {
        Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false,
    };
    private readonly ProcessGrid _grid = new() { Dock = DockStyle.Fill };
    private readonly FooterBar _footer = new() { Dock = DockStyle.Fill };
    private readonly ToggleSwitch _autostart = new() { Text = "开机自启", Anchor = AnchorStyles.Right };
    private readonly TableLayoutPanel _bottom = new() { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
    private readonly TableLayoutPanel _root = new() { Dock = DockStyle.Fill, ColumnCount = 1 };
    private readonly TableLayoutPanel _cards = new() { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
    private readonly DataTable _table = new();
    private readonly BindingSource _binding = new();
    private readonly Dictionary<string, DataRow> _rows = new();
    private TrafficPage _page;
    private MeterSnapshot? _snapshot;
    private UsageView? _view;

    public event EventHandler? QueryCampusClicked;
    public event EventHandler? LoginCampusClicked;
    public event EventHandler? OpenConfigClicked;
    public event EventHandler? RunAsAdminClicked;
    public event EventHandler<bool>? AutostartToggled;

    public MainForm(MeterMode mode, RateHistory v4History, RateHistory v6History)
    {
        _mode = mode;
        bool user = mode == MeterMode.User;
        _v4 = new RateCard(v4History) { Title = "IPv4", Badge = user ? "估算" : "合计", Accent = p => p.V4 };
        _v6 = new RateCard(v6History) { Title = "IPv6", Badge = user ? "估算" : "原生", Accent = p => p.V6 };
        Text = "v6meter";
        Font = new Font(Theme.UiFamily, 9f);
        // Code-built forms do not auto-scale; size in logical pixels and convert for the monitor DPI.
        ClientSize = new Size(S(1040), S(660));
        MinimumSize = new Size(S(760), Math.Min(S(520), Screen.FromControl(this).WorkingArea.Height));
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;

        _usage.QueryButton.Click += (s, e) => QueryCampusClicked?.Invoke(this, e);
        _usage.LoginButton.Click += (s, e) => LoginCampusClicked?.Invoke(this, e);
        _usage.ConfigButton.Click += (s, e) => OpenConfigClicked?.Invoke(this, e);

        int gap = S(12);
        _cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 31));
        _cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 31));
        _cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38)); // the usage card holds three buttons
        foreach (var (card, i) in new Card[] { _v4, _v6, _usage }.Select((c, i) => (c, i)))
        {
            card.Dock = DockStyle.Fill;
            card.Margin = new Padding(0, 0, i < 2 ? gap : 0, 0);
            card.Padding = new Padding(S(16), S(14), S(16), S(12));
            _cards.Controls.Add(card, i, 0);
        }

        BuildGrid();
        _tableCard.Dock = DockStyle.Fill;
        _tableCard.Padding = new Padding(S(6), S(6), S(6), S(10));
        _tableCard.Margin = Padding.Empty;
        _tableCard.Controls.Add(_grid);
        BuildToolbar(user);
        _tableCard.Controls.Add(_tools);

        _root.Padding = new Padding(S(16), S(14), S(16), S(6));
        _network.Margin = new Padding(0, 0, 0, gap);
        _network.Padding = new Padding(S(16), 0, S(12), 0);
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, S(54)));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, S(168)));
        _root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, S(30)));
        _banner.Margin = new Padding(0, gap, 0, 0);
        _cards.Margin = Padding.Empty;
        _tableCard.Margin = new Padding(0, gap, 0, 0);
        _footer.Margin = new Padding(0, S(4), 0, 0);
        _root.Controls.Add(_network, 0, 0);
        _root.Controls.Add(_cards, 0, 1);
        _root.Controls.Add(_banner, 0, 2);
        _root.Controls.Add(_tableCard, 0, 3);
        _autostart.Toggled += (s, on) => AutostartToggled?.Invoke(this, on);
        _autostart.Size = _autostart.GetPreferredSize(Size.Empty);
        _autostart.Margin = new Padding(0, S(4), 0, 0); // same top offset as the footer text
        _bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _bottom.Controls.Add(_footer, 0, 0);
        _bottom.Controls.Add(_autostart, 1, 0);
        _root.Controls.Add(_bottom, 0, 4);
        Controls.Add(_root);

        ApplyTheme();
        Theme.Changed += OnThemeChanged;
    }

    private int S(int logical) => LogicalToDeviceUnits(logical);

    private void OnThemeChanged()
    {
        if (InvokeRequired)
            BeginInvoke(ApplyTheme);
        else
            ApplyTheme();
    }

    private void ApplyTheme()
    {
        var p = Theme.Current;
        BackColor = _root.BackColor = _cards.BackColor = _bottom.BackColor = p.Background;
        _tableCard.BackColor = _tools.BackColor = p.Card;
        _connection.ForeColor = p.TextSecondary;
        _usage.BackColor = p.Card; // buttons clear to the card color
        _grid.ApplyTheme();
        Theme.ApplyTitleBar(this);
        Invalidate(true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyTitleBar(this);
    }

    private void BuildToolbar(bool user)
    {
        _tools.Height = S(39);
        _tools.ColumnCount = user ? 3 : 4;
        _tools.Padding = new Padding(S(4), 0, S(10), 0);
        void AddTab(string text, TrafficPage page)
        {
            var tab = new TrafficTab { Text = text, Dock = DockStyle.Fill, Margin = Padding.Empty };
            tab.CheckedChanged += (_, _) => { if (tab.Checked) SelectPage(page); };
            _tools.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, S(94)));
            _tools.Controls.Add(tab, _tools.Controls.Count, 0);
            tab.Checked = page == (user ? TrafficPage.Adapters : TrafficPage.Cumulative);
        }
        if (!user)
        {
            AddTab("累计下载", TrafficPage.Cumulative);
            AddTab("实时排行", TrafficPage.Live);
        }
        AddTab("网卡流量", TrafficPage.Adapters);
        _tools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _tools.Controls.Add(_connection, _tools.Controls.Count, 0);
        if (user)
        {
            var elevate = new FlatButton { Text = "以管理员身份查看进程", Anchor = AnchorStyles.Right };
            elevate.Size = elevate.GetPreferredSize(Size.Empty);
            elevate.Click += (_, _) => RunAsAdminClicked?.Invoke(this, EventArgs.Empty);
            _tools.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _tools.Controls.Add(elevate, _tools.Controls.Count, 0);
        }
    }

    private void BuildGrid()
    {
        _table.Columns.Add("name", typeof(string));
        _table.Columns.Add("kind", typeof(string));
        _table.Columns.Add("order", typeof(int));
        _table.Columns.Add(ProcessGrid.DownColumn, typeof(long));
        _table.Columns.Add(ProcessGrid.UpColumn, typeof(long));
        _table.Columns.Add(ProcessGrid.V4RateColumn, typeof(long));
        _table.Columns.Add(ProcessGrid.V6RateColumn, typeof(long));
        _table.Columns.Add(ProcessGrid.ShareColumn, typeof(double));
        _table.Columns.Add("v4total", typeof(long));
        _table.Columns.Add("hotspot", typeof(long));
        _table.Columns.Add("v6total", typeof(long));
        _table.Columns.Add("total", typeof(long));
        _binding.DataSource = _table.DefaultView;
        _grid.CellToolTipTextNeeded += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex >= 0 && _grid.Columns[e.ColumnIndex].DataPropertyName == "v4total"
                && _grid.Rows[e.RowIndex].DataBoundItem is DataRowView view && view["hotspot"] is long bytes && bytes > 0)
                e.ToolTipText = $"其中已识别热点下载 {ByteFormat.Size(bytes)}，已从本地计费估算中排除";
        };
        _grid.DataBindingComplete += (s, e) => { if (!_grid.Focused) _grid.ClearSelection(); };
    }

    private void SelectPage(TrafficPage page)
    {
        _page = page;
        _grid.DataSource = null;
        _grid.Columns.Clear();
        _rows.Clear();
        _table.Clear();
        if (page == TrafficPage.Adapters)
        {
            _table.DefaultView.Sort = "order ASC, down DESC, name ASC";
            AddColumn("name", "网卡", 37, DataGridViewContentAlignment.MiddleLeft);
            AddColumn("kind", "类型", 19, DataGridViewContentAlignment.MiddleLeft);
            AddColumn(ProcessGrid.DownColumn, "下载速率 ↓", 22);
            AddColumn(ProcessGrid.UpColumn, "上传速率 ↑", 22);
            _grid.EmptyText = "正在等待网卡采样，请检查网络连接";
        }
        else
        {
            bool live = page == TrafficPage.Live;
            _table.DefaultView.Sort = live ? "down DESC, name ASC" : "total DESC, name ASC";
            AddColumn("name", "进程", 23, DataGridViewContentAlignment.MiddleLeft);
            if (live) AddColumn(ProcessGrid.DownColumn, "总下载速率 ↓", 17);
            AddColumn(ProcessGrid.V4RateColumn, "v4 ↓/s", 14);
            AddColumn(ProcessGrid.V6RateColumn, "v6 ↓/s", 14);
            AddColumn(ProcessGrid.ShareColumn, "v6 占比", 10);
            _grid.Columns[^1].HeaderCell.ToolTipText = live ? "当前下载速率中的原生 IPv6 占比" : "本次累计下载中的原生 IPv6 占比";
            if (!live)
            {
                AddColumn("v4total", "累计 v4", 13);
                AddColumn("v6total", "累计 v6", 13);
            }
            AddColumn("total", "总下载", 13);
            _grid.EmptyText = live ? "暂无正在下载的进程"
                : $"累计下载达到 {ByteFormat.Size(ProcessRanking.MinTotalBytes)} 的进程会显示在这里，可切换到实时排行查看当前下载";
        }
        _grid.DataSource = _binding;
        if (_snapshot != null && _view != null) RefreshTraffic(_snapshot, _view);
    }

    private void AddColumn(string property, string header, float weight, DataGridViewContentAlignment align = DataGridViewContentAlignment.MiddleRight)
    {
        var col = new DataGridViewTextBoxColumn
        {
            DataPropertyName = property,
            HeaderText = header,
            FillWeight = weight,
            SortMode = DataGridViewColumnSortMode.Automatic,
        };
        col.DefaultCellStyle.Alignment = align;
        col.HeaderCell.Style.Alignment = align;
        col.HeaderCell.Style.WrapMode = DataGridViewTriState.False; // a squeezed header clips rather than breaking onto two lines
        _grid.Columns.Add(col);
    }

    public void SetAutostart(bool on) => _autostart.On = on;

    public void SetLoginBusy(bool busy) => _usage.SetBusy(_usage.LoginButton, busy ? "登录中…" : null);
    public void SetQueryBusy(bool busy) => _usage.SetBusy(_usage.QueryButton, busy ? "检测中…" : null);

    public void UpdateView(MeterSnapshot snap, UsageView usage)
    {
        if (!Visible || WindowState == FormWindowState.Minimized)
            return;

        _snapshot = snap;
        _view = usage;
        _network.SetView(usage.Network);
        _v4.RefreshRates();
        _v6.RefreshRates();
        _usage.SetView(usage);

        var hints = new List<string>();
        if (usage.HotspotWarning != null)
            hints.Add(usage.HotspotWarning);
        if (snap.Interfaces.Degraded)
            hints.Add("网卡类型暂时无法核实，物理和虚拟网卡的区分可能不准确。");
        if (snap.Interfaces.HasHyperVExternal)
            hints.Add(HyperVHint);
        _banner.SetLines(hints);
        RefreshTraffic(snap, usage);
    }

    private void RefreshTraffic(MeterSnapshot snap, UsageView usage)
    {
        // Refresh from current settings and routes. Previous virtual traffic alone
        // cannot tell whether the connection is proxied now.
        var network = usage.Network;
        bool adapters = _page == TrafficPage.Adapters;
        string path = network.VirtualExit ? "虚拟出口（TUN / VPN 等）"
            : network.PhysicalExit && !snap.Interfaces.Degraded ? "物理出口" : "出口未确认";
        string status = usage.SystemProxy ? $"系统代理 · {path}"
            : network.PhysicalExit && !snap.Interfaces.Degraded ? "直连路由 · 未检测到系统代理" : path;
        if (!adapters && (usage.SystemProxy || network.VirtualExit))
            status += " · 转发流量可能记在代理进程名下";
        _connection.Text = status;
        UpdateTable(snap, usage.Adapters ?? []);

        var sec = snap.LastSecond;
        if (snap.CollectorDown)
            _footer.SetSegments([("ETW 监控会话已停止，正在重新建立", true)]);
        else if (adapters)
            _footer.SetSegments([((_mode == MeterMode.User ? "普通模式 · 协议速率为估算值。 " : "") +
                "物理与虚拟流量可能重叠，请勿相加。网卡速率无法确认单条连接的出口。", false)]);
        else
            _footer.SetSegments([
                ($"其他（协议头、WSL 等）↓ {ByteFormat.Rate(snap.Reconcile.UnattributedIn)}  ↑ {ByteFormat.Rate(snap.Reconcile.UnattributedOut)}", false),
                ($"虚拟网卡 ↓ {ByteFormat.Rate(sec[TrafficCategory.Virtual, NetDirection.Recv])}", false),
                ($"NAT64 ↓ {ByteFormat.Rate(sec[TrafficCategory.V6Nat64, NetDirection.Recv] + sec[TrafficCategory.V6Nat64Hotspot, NetDirection.Recv])}", false),
                ($"ETW 丢事件 {snap.EventsLost}", snap.EventsLost > 0),
            ]);
    }

    private void UpdateTable(MeterSnapshot snap, IReadOnlyList<AdapterRate> adapters)
    {
        // Batch all cell changes into one grid refresh instead of one per changed cell.
        _binding.RaiseListChangedEvents = false;
        bool changed;
        try
        {
            _table.BeginLoadData();
            try { changed = _page == TrafficPage.Adapters ? UpdateAdapters(adapters) : UpdateRows(snap); }
            finally { _table.EndLoadData(); }
        }
        finally { _binding.RaiseListChangedEvents = true; }
        if (changed)
            _binding.ResetBindings(metadataChanged: false);
    }

    private bool TrimRows(IEnumerable<string> keys)
    {
        // The dictionary owns identity. DataTable string keys could collapse distinct
        // paths under culture-sensitive comparisons, e.g. full-width file names.
        bool changed = false;
        var keep = keys.ToHashSet();
        foreach (var key in _rows.Keys.Where(k => !keep.Contains(k)).ToList())
        {
            _table.Rows.Remove(_rows[key]);
            _rows.Remove(key);
            changed = true;
        }

        return changed;
    }

    private DataRow GetRow(string key)
    {
        if (_rows.TryGetValue(key, out var row)) return row;
        _rows[key] = row = _table.NewRow();
        _table.Rows.Add(row);
        return row;
    }

    private bool UpdateAdapters(IReadOnlyList<AdapterRate> adapters)
    {
        bool changed = TrimRows(adapters.Select(a => a.Index.ToString()));
        foreach (var a in adapters)
        {
            var row = GetRow(a.Index.ToString());
            string kind = a.Kind switch
            {
                InterfaceKind.Physical => "物理网卡",
                InterfaceKind.Virtual => "虚拟网卡",
                InterfaceKind.Tunnel4in6 => "隧道",
                InterfaceKind.Loopback => "回环",
                _ => "未知",
            };
            changed |= SetIfChanged(row, "name", a.Name);
            changed |= SetIfChanged(row, "kind", kind);
            changed |= SetIfChanged(row, "order", a.Kind == InterfaceKind.Physical ? 0 : 1);
            changed |= SetIfChanged(row, ProcessGrid.DownColumn, a.Down);
            changed |= SetIfChanged(row, ProcessGrid.UpColumn, a.Up);
        }
        return changed;
    }

    private bool UpdateRows(MeterSnapshot snap)
    {
        bool live = _page == TrafficPage.Live;
        var visible = live ? ProcessRanking.Live(snap.Processes) : ProcessRanking.Visible(snap.Processes);
        bool changed = TrimRows(visible.Select(p => p.Identity.Key));
        foreach (var p in visible)
        {
            long v4Total = p.Total.V4(NetDirection.Recv), v6Total = p.Total.V6(NetDirection.Recv);
            var row = GetRow(p.Identity.Key);
            var traffic = live ? p.LastSecond : p.Total;
            long down = ProcessRanking.TotalDown(traffic);
            changed |= SetIfChanged(row, "name", p.Identity.DisplayName);
            changed |= SetIfChanged(row, ProcessGrid.DownColumn, ProcessRanking.TotalDown(p.LastSecond));
            changed |= SetIfChanged(row, ProcessGrid.V4RateColumn, p.LastSecond.V4(NetDirection.Recv));
            changed |= SetIfChanged(row, ProcessGrid.V6RateColumn, p.LastSecond.V6(NetDirection.Recv));
            changed |= SetIfChanged(row, ProcessGrid.ShareColumn, down == 0 ? -1.0 : 100.0 * traffic.V6(NetDirection.Recv) / down);
            changed |= SetIfChanged(row, "v4total", v4Total);
            changed |= SetIfChanged(row, "hotspot", p.Total[TrafficCategory.V4Hotspot, NetDirection.Recv]);
            changed |= SetIfChanged(row, "v6total", v6Total);
            changed |= SetIfChanged(row, "total", v4Total + v6Total);
        }
        return changed;
    }

    private static bool SetIfChanged(DataRow row, string column, object value)
    {
        if (row[column].Equals(value))
            return false;
        row[column] = value;
        return true;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing the window only hides it; the tray icon keeps running. Exit from the tray menu.
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            Theme.Changed -= OnThemeChanged;
            _grid.DataSource = null;
            _binding.Dispose();
            _table.Dispose();
        }
        base.Dispose(disposing);
    }
}
