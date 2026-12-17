using V6Meter.Core.Aggregation;
using V6Meter.Core.Etw;
using V6Meter.Core.Formatting;
using V6Meter.Core.Hotspot;
using V6Meter.Core.Interfaces;

namespace V6Meter.App.Ui;

internal enum CampusState { Checking, Undetected, Detected }

internal sealed record NetworkView(string State, string IPv4, string IPv6, bool Campus, bool SplitActive,
    bool Multiple, long HotspotDown, long HotspotUp)
{
    public bool HasHotspotData => SplitActive || HotspotDown + HotspotUp > 0;
    public bool ShowHotspot => Multiple || HasHotspotData;
    public string HotspotText => HasHotspotData ? ByteFormat.Size(HotspotDown + HotspotUp) : "未区分";

    public static NetworkView Create(InterfaceMap map, PublicRoutes? routes, CampusState detection,
        Split? split, bool recovering, TrafficCounters total)
    {
        bool active = !recovering && split != null && routes?.Matches(split) == true;
        bool campus = detection == CampusState.Detected || active;
        bool multiple = split != null || routes?.Multiple(map) == true;
        long down = total.Hotspot(NetDirection.Recv), up = total.Hotspot(NetDirection.Send);
        string state = recovering ? "分流恢复中"
            : routes == null ? "检查出口中"
            : active ? "热点分流中"
            : split != null ? "分流出口待确认"
            : routes.V4.Missing && routes.V6.Missing ? "无公网路由"
            : multiple ? "多网连接 · 未分流"
            : down + up > 0 ? "分流已停止"
            : campus ? "校园网"
            : detection == CampusState.Checking ? "检测网络中" : "普通网络";

        string ExitName(RouteSample sample)
        {
            if (sample.Missing) return "无路由";
            string Name(int index)
            {
                var adapter = map.Interfaces.FirstOrDefault(i => i.Index == index);
                return adapter == null ? $"网卡 #{index}" : adapter.Kind is InterfaceKind.Virtual or InterfaceKind.Tunnel4in6
                    ? $"{adapter.Name}（虚拟）" : adapter.Name;
            }
            var names = string.Join(" / ", sample.Indices.Select(Name));
            if (names.Length == 0) return "未知";
            return sample.First is null or 0 || sample.Second is null or 0 ? names + "（部分）" : names;
        }

        string v4 = routes == null ? "…" : ExitName(routes.V4);
        string v6 = routes == null ? "…" : ExitName(routes.V6);
        return new(state, active ? $"热点 · {v4}" : v4, active ? $"校园网 · {v6}" : v6,
            campus, active, multiple, down, up);
    }
}

/// <summary>System routes for new connections, separate from rates across all interfaces.</summary>
internal sealed class NetworkBar : Card
{
    private readonly Font _label = new(Theme.UiFamily, 8.75f);
    private readonly Font _value = new(Theme.UiFamily, 9.25f, FontStyle.Bold);
    private readonly ToolTip _tip = new();
    private NetworkView? _view;

    public void SetView(NetworkView view)
    {
        if (_view == view) return;
        _view = view;
        AccessibleName = $"{view.State}，公网 IPv4 出口 {view.IPv4}，公网 IPv6 出口 {view.IPv6}";
        string tip = $"{AccessibleName}\n每种协议抽查两个公网地址的系统路由。不同目标、代理和已有连接的实际出口可能不同。";
        if (view.ShowHotspot)
        {
            AccessibleName += $"，已识别热点用量 {view.HotspotText}";
            if (view.HasHotspotData)
                tip += $"\n本次运行已识别的热点流量（IPv4 和 NAT64）  ↓ {ByteFormat.Size(view.HotspotDown)}   ↑ {ByteFormat.Size(view.HotspotUp)}";
            tip += "\n未分流时的流量无法单独归入热点，手机套餐用量以运营商为准。";
        }
        _tip.SetToolTip(this, tip);
        Invalidate();
    }

    protected override void PaintContent(Graphics g, Palette p, Rectangle c)
    {
        if (_view is not { } v) return;
        int dot = S(8), gap = S(12), middle = c.Top + c.Height / 2;
        var accent = v.SplitActive || (v.Campus && !v.Multiple) ? p.V6 : p.TextSecondary;
        Draw.FillRounded(g, accent, new RectangleF(c.X, middle - dot / 2, dot, dot), dot / 2f);
        int x = c.X + dot + S(8);
        int WidthOf(string text, Font font) => TextRenderer.MeasureText(g, text, font, Size.Empty, TextFormatFlags.NoPadding).Width;
        int stateWidth = WidthOf(v.State, _value) + S(2);
        TextRenderer.DrawText(g, v.State, _value, new Rectangle(x, c.Y, stateWidth, c.Height), p.Text, Draw.Left);
        x += stateWidth + gap;

        using var pen = new Pen(p.Border);
        void Field(string label, string value, int end)
        {
            g.DrawLine(pen, x, middle - S(8), x, middle + S(8));
            x += gap;
            int w = WidthOf(label, _label) + S(2);
            TextRenderer.DrawText(g, label, _label, new Rectangle(x, c.Y, w, c.Height), p.TextSecondary, Draw.Left);
            x += w + S(6);
            TextRenderer.DrawText(g, value, _value, new Rectangle(x, c.Y, Math.Max(0, end - x - S(4)), c.Height), p.Text, Draw.Left);
            x = end;
        }
        int end = c.Right - (v.ShowHotspot ? S(180) : 0);
        Field("IPv4 出口", v.IPv4, x + (end - x) / 2);
        Field("IPv6 出口", v.IPv6, end);
        if (v.ShowHotspot) Field("热点累计", v.HotspotText, c.Right);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tip.Dispose(); _label.Dispose(); _value.Dispose(); }
        base.Dispose(disposing);
    }
}
