using V6Meter.Core.Formatting;

namespace V6Meter.App.Ui;

/// <summary>
/// Today's device traffic or a scoped campus estimate. The monthly record always comes from school.
/// </summary>
internal sealed class UsageCard : Card
{
    private readonly Font _title = new(Theme.UiFamily, 10f, FontStyle.Bold);
    private readonly Font _big = new(Theme.NumberFamily, 22f, FontStyle.Bold);
    private readonly Font _unit = new(Theme.NumberFamily, 11f);
    private readonly Font _small = new(Theme.UiFamily, 8.75f);
    private UsageView? _view;
    private readonly ToolTip _tip = new();

    public FlatButton QueryButton { get; } = new() { Text = "查询校园网用量" };
    public FlatButton LoginButton { get; } = new() { Text = "登录校园网" };
    public FlatButton ConfigButton { get; } = new() { Text = "设置" };

    // Full and short captions; the short ones are used when the full row does not fit the card.
    private readonly Dictionary<FlatButton, (string Full, string Short)> _labels = new();
    private bool _layingOut;

    public UsageCard()
    {
        LoginButton.Visible = false;
        SetLabels(QueryButton, "检测校园网", "检测校园网");
        SetLabels(LoginButton, "登录校园网", "登录");
        SetLabels(ConfigButton, "设置", "设置");
        Controls.Add(QueryButton);
        Controls.Add(LoginButton);
        Controls.Add(ConfigButton);
    }

    private void SetLabels(FlatButton button, string full, string shortText)
    {
        _labels[button] = (full, shortText);
        PerformLayout();
    }

    /// <summary>Shows a temporary caption (e.g. "登录中…") and disables the button; null restores it.</summary>
    public void SetBusy(FlatButton button, string? busyText)
    {
        button.Enabled = busyText == null;
        button.Tag = busyText;
        PerformLayout();
    }

    public void SetView(UsageView v)
    {
        if (v == _view)
            return;
        bool campusChanged = _view?.Network.PortalVerified != v.Network.PortalVerified;
        _view = v;
        if (campusChanged)
        {
            LoginButton.Visible = v.Network.PortalVerified;
            if (v.Network.PortalVerified)
                SetLabels(QueryButton, "查询校园网用量", "查询用量");
            else
                SetLabels(QueryButton, "检测校园网", "检测校园网");
        }
        string tip = v.ShowEstimate
            ? $"从 {v.Since:M月d日 HH:mm} 起，仅估算确认走校园网期间的计费流量，排除已识别热点。月用量以学校记录为准。"
            : "下载量包含所有网络。完整模式下，今日下载包含 IPv4、原生 IPv6 和 NAT64。";
        if (v.Today is { } d)
        {
            tip += $"\n今日下载 {ByteFormat.Size(d.Download)}，上传 {ByteFormat.Size(d.Upload)}。只统计程序运行期间的流量。"
                + $"\n今日收发合计 · 普通网络 {ByteFormat.Size(d.OrdinaryBytes)}，校园网 {ByteFormat.Size(d.CampusBytes)}"
                + $"\n已识别热点 {ByteFormat.Size(d.HotspotDown + d.HotspotUp)}，未区分 {ByteFormat.Size(d.UnassignedBytes)}";
            if (d.Estimated || v.UserMode) tip += "\n包含普通模式下的估算。";
        }
        AccessibleName = tip;
        if (_tip.GetToolTip(this) != tip) _tip.SetToolTip(this, tip);
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_layingOut)
            return; // changing Text below re-enters layout
        _layingOut = true;
        try
        {
            FlatButton[] row = _view?.Network.PortalVerified == true ? [QueryButton, LoginButton, ConfigButton] : [QueryButton, ConfigButton];
            int gap = S(8), available = Width - Padding.Horizontal;
            foreach (bool compact in new[] { false, true })
            {
                foreach (var b in row)
                {
                    var (full, shortText) = _labels.TryGetValue(b, out var l) ? l : (b.Text, b.Text);
                    b.Text = b.Tag as string ?? (compact ? shortText : full);
                    b.Size = b.GetPreferredSize(Size.Empty);
                }
                if (row.Sum(b => b.Width) + gap * (row.Length - 1) <= available)
                    break;
            }
            int y = Height - Padding.Bottom - QueryButton.Height;
            int x = Width - Padding.Right;
            for (int i = row.Length - 1; i >= 0; i--) // right-aligned
            {
                x -= row[i].Width;
                row[i].Location = new Point(x, y);
                x -= gap;
            }
        }
        finally { _layingOut = false; }
    }

    protected override void PaintContent(Graphics g, Palette p, Rectangle c)
    {
        if (_view is not { } v)
            return;

        int titleH = _title.Height;
        var today = v.Today;
        string title = v.ShowEstimate ? "本次校园网计费估算" : today == null ? "本次下载"
            : v.UserMode || today.Estimated ? "今日下载估算" : "今日下载";
        string detail = !v.ShowEstimate && today != null ? "↑ " + ByteFormat.Size(today.Upload)
            : v.Network.SplitActive && today != null ? $"今日热点 {ByteFormat.Size(today.HotspotDown + today.HotspotUp)}"
            : v.Since.Date == DateTime.Today ? $"{v.Since:HH:mm} 起" : $"{v.Since:M月d日 HH:mm} 起";
        int WidthOf(string text, Font font) => TextRenderer.MeasureText(g, text, font, Size.Empty, TextFormatFlags.NoPadding).Width;
        if (v.ShowEstimate && WidthOf(title, _title) + S(8) + WidthOf(detail, _small) > c.Width)
            title = "本次计费估算";
        int titleWidth = WidthOf(title, _title) + S(8);
        TextRenderer.DrawText(g, title, _title, new Rectangle(c.X, c.Y, titleWidth, titleH), p.Text, Draw.Left);
        TextRenderer.DrawText(g, detail, _small, new Rectangle(c.X + titleWidth, c.Y, c.Width - titleWidth, titleH), p.TextSecondary, Draw.Right | TextFormatFlags.EndEllipsis);

        var (num, unit) = Draw.Split(ByteFormat.Size(v.DisplayBytes));
        int y = c.Y + titleH + S(6);
        var numSize = TextRenderer.MeasureText(g, num, _big, Size.Empty, TextFormatFlags.NoPadding);
        var unitSize = TextRenderer.MeasureText(g, unit, _unit, Size.Empty, TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, num, _big, new Point(c.X, y), p.Text, TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, unit, _unit, new Point(c.X + numSize.Width + S(4), y + numSize.Height - unitSize.Height - S(3)), p.TextSecondary, TextFormatFlags.NoPadding);
        y += numSize.Height + S(8);

        string note;
        if (v.Network.PortalVerified && v.Campus is { } campus)
        {
            // The school's monthly figure (already ×2) against the quota.
            if (v.QuotaBytes > 0)
            {
                double frac = Math.Clamp(campus.ActualFlowBytes / (double)v.QuotaBytes, 0, 1);
                var color = frac >= 0.95 ? p.Danger : frac >= 0.8 ? p.Warning : p.V4;
                float h = S(6);
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Draw.FillRounded(g, p.ButtonBack, new RectangleF(c.X, y, c.Width, h), h / 2);
                if (frac > 0)
                    Draw.FillRounded(g, color, new RectangleF(c.X, y, Math.Max(h, (float)(c.Width * frac)), h), h / 2);
                y += (int)h + S(6);
            }
            // One line when the bar is shown (two lines would run into the buttons).
            note = v.QuotaBytes > 0
                ? $"学校本月 {ByteFormat.Size(campus.ActualFlowBytes)} / {ByteFormat.Size(v.QuotaBytes)}（{v.CampusAt:HH:mm}）"
                : $"学校记录本月已用 {ByteFormat.Size(campus.ActualFlowBytes)}（{v.CampusAt:HH:mm} 查询）";
        }
        else if (v.Network.PortalVerified)
            note = v.LoginNote ?? "已识别校园网，登录后可查询本月用量。";
        else if (today != null)
        {
            double share = today.Download > 0 ? Math.Clamp((double)today.V6Download / today.Download, 0, 1) : 0;
            float h = S(6);
            Draw.FillRounded(g, p.ButtonBack, new RectangleF(c.X, y, c.Width, h), h / 2);
            if (share > 0)
                Draw.FillRounded(g, p.V6, new RectangleF(c.X, y, Math.Max(h, (float)(c.Width * share)), h), h / 2);
            y += (int)h + S(6);
            note = today.Download == 0 ? "等待今日下载流量" : $"原生 IPv6 下载 {ByteFormat.Size(today.V6Download)} · 占 {share:P0}";
        }
        else
            note = "全部网络 · IPv4 与原生 IPv6 下行合计";

        int noteBottom = QueryButton.Top - S(4);
        TextRenderer.DrawText(g, note, _small, new Rectangle(c.X, y, c.Width, Math.Max(0, noteBottom - y)), p.TextSecondary,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tip.Dispose(); _title.Dispose(); _big.Dispose(); _unit.Dispose(); _small.Dispose();
        }
        base.Dispose(disposing);
    }
}
