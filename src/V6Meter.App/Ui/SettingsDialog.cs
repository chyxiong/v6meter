using System.Globalization;
using System.Text.Json;
using V6Meter.Core.Config;

namespace V6Meter.App.Ui;

/// <summary>Edits common settings without replacing advanced rules in config.json.</summary>
internal sealed class SettingsDialog : Form
{
    private readonly AppConfig _original;
    private readonly string _path;
    private readonly RadioButton _protocols = Option("IPv4 / IPv6");
    private readonly RadioButton _transfer = Option("下载 / 上传");
    private readonly RadioButton _total = Option("总速率");
    private readonly CheckBox _game = Check("全屏时静默提醒");
    private readonly CheckBox _portable = Check("便携模式（下次启动生效）");
    private readonly CheckBox _upload = Check("计入上传");
    private readonly CheckBox _nat64 = Check("计入 NAT64");
    private readonly TextBox _threshold = Number();
    private readonly TextBox _sustain = Number();
    private readonly TextBox _cooldown = Number();
    private readonly TextBox _quota = Number();
    private readonly TextBox _budget = Number();
    private readonly Button _save = new() { Text = "保存", AutoSize = true };
    private readonly Button _cancel = new() { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };

    public AppConfig Result { get; private set; }

    public SettingsDialog(AppConfig current, string configPath)
    {
        _path = configPath;
        _original = Result = current;
        Text = "v6meter 设置";
        Font = new Font(Theme.UiFamily, 9f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20, 12, 20, 14);

        _protocols.Checked = current.WidgetLayout == WidgetLayout.Protocols;
        _transfer.Checked = current.WidgetLayout == WidgetLayout.Transfer;
        _total.Checked = current.WidgetLayout == WidgetLayout.Total;
        _game.Checked = current.GameMode;
        _portable.Checked = current.PortableMode;
        _upload.Checked = current.BillingCountsUpload;
        _nat64.Checked = current.Nat64IsBilled;
        _threshold.Text = current.AlertThresholdMbPerSec.ToString(CultureInfo.CurrentCulture);
        _quota.Text = current.MonthlyV4QuotaGb.ToString(CultureInfo.CurrentCulture);
        _sustain.Text = current.AlertSustainSeconds.ToString();
        _cooldown.Text = current.AlertCooldownMinutes.ToString();
        _budget.Text = current.HotspotBudgetMb.ToString();

        var grid = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        int row = 0;
        void Full(Control c)
        {
            grid.Controls.Add(c, 0, row++);
            grid.SetColumnSpan(c, 2);
        }
        void Field(string label, params Control[] items)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 4, 18, 4) }, 0, row);
            var line = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            line.Controls.AddRange(items);
            grid.Controls.Add(line, 1, row++);
        }
        void NumberField(string label, TextBox box, string unit)
        {
            box.AccessibleName = label;
            box.Width = TextRenderer.MeasureText("0000000000", Font).Width + LogicalToDeviceUnits(8);
            Field(label, box, new Label { AutoSize = true, Text = unit, Anchor = AnchorStyles.Left, Tag = "hint" });
        }
        void Heading(string title) => Full(new Label { Text = title, Font = new Font(Font, FontStyle.Bold),
            AutoSize = true, Margin = new Padding(0, row == 0 ? 2 : 12, 0, 6) });

        Heading("显示和提醒");
        Field("任务栏速率", _protocols, _transfer, _total);
        Field("游戏模式", _game);
        NumberField("今日热点预算", _budget, "MB，已识别的上传和下载合计，0 关闭");
        Heading("校园网");
        NumberField("月流量额度", _quota, "GB，0 隐藏进度条");
        Field("本地计费估算", _upload, _nat64);
        NumberField("下载速率阈值", _threshold, "MB/s，0 关闭超速提醒");
        NumberField("持续超速时间", _sustain, "秒，至少 1 秒");
        NumberField("同一进程提醒间隔", _cooldown, "分钟");
        Heading("存储");
        Full(_portable);
        Full(new Label { AutoSize = true, Tag = "hint", Margin = new Padding(0, 4, 0, 0),
            Text = "在程序目录保存显示偏好和今日流量。切换时不迁移已有记录。\n账号、自动登录、分流和自启设置仍由本机 Windows 保存。" });

        var buttons = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right, WrapContents = false,
            Margin = new Padding(0, 14, 0, 0) };
        foreach (var button in new[] { _save, _cancel })
        {
            button.FlatStyle = FlatStyle.Flat;
            button.Padding = new Padding(10, 3, 10, 3);
            button.Margin = new Padding(8, 0, 0, 0);
            buttons.Controls.Add(button);
        }
        Full(buttons);
        _save.Click += (_, _) => SaveSettings();
        AcceptButton = _save;
        CancelButton = _cancel;
        Controls.Add(grid);
        ApplyTheme();
        Theme.Changed += OnThemeChanged;
    }

    private static RadioButton Option(string text) =>
        new() { Text = text, AutoSize = true, Margin = new Padding(0, 4, 16, 4) };
    private static CheckBox Check(string text) =>
        new() { Text = text, AutoSize = true, Margin = new Padding(0, 4, 18, 4) };
    private static TextBox Number() =>
        new() { TextAlign = HorizontalAlignment.Right, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 3, 6, 3) };

    private void SaveSettings()
    {
        void Invalid(TextBox box, string requirement)
        {
            box.Focus();
            box.SelectAll();
            throw new FormatException(box.AccessibleName + requirement);
        }
        int Whole(TextBox box, int min = 0)
        {
            if (!int.TryParse(box.Text, out int n) || n < min)
                Invalid(box, $"需填写不小于 {min} 的整数。");
            return n;
        }
        double Value(TextBox box)
        {
            if ((!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double n)
                && !double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out n))
                || !double.IsFinite(n) || n < 0)
                Invalid(box, "需填写非负数。");
            return n;
        }
        try
        {
            var updated = _original with
            {
                WidgetLayout = _transfer.Checked ? WidgetLayout.Transfer : _total.Checked ? WidgetLayout.Total : WidgetLayout.Protocols,
                GameMode = _game.Checked, PortableMode = _portable.Checked, HotspotBudgetMb = Whole(_budget),
                BillingCountsUpload = _upload.Checked, Nat64IsBilled = _nat64.Checked,
                MonthlyV4QuotaGb = Value(_quota), AlertThresholdMbPerSec = Value(_threshold),
                AlertSustainSeconds = Whole(_sustain, 1), AlertCooldownMinutes = Whole(_cooldown),
            };
            updated.SaveSettings(_path, _original);
            Result = updated;
            DialogResult = DialogResult.OK;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            MessageBox.Show(this, ex.Message, "未保存设置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyTitleBar(this);
    }

    private void OnThemeChanged()
    {
        if (!IsHandleCreated || IsDisposed) return;
        if (InvokeRequired) BeginInvoke(ApplyTheme);
        else ApplyTheme();
    }

    private void ApplyTheme()
    {
        var p = Theme.Current;
        BackColor = p.Card;
        ForeColor = p.Text;
        void Style(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (c.Tag is "hint") c.ForeColor = p.TextSecondary;
                if (c is TextBox) { c.BackColor = p.ButtonBack; c.ForeColor = p.Text; }
                if (c is CheckBox or RadioButton) Theme.ApplyControlTheme(c);
                if (c.HasChildren) Style(c);
            }
        }
        Style(this);
        _save.BackColor = p.Text;
        _save.ForeColor = p.Card;
        _cancel.BackColor = p.ButtonBack;
        _cancel.ForeColor = p.Text;
        _cancel.FlatAppearance.BorderColor = p.Border;
        Theme.ApplyTitleBar(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Theme.Changed -= OnThemeChanged;
        base.Dispose(disposing);
    }
}
