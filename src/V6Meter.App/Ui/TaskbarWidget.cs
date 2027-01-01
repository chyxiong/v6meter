using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using V6Meter.Core.Config;

namespace V6Meter.App.Ui;

/// <summary>
/// Traffic readout sitting on the taskbar, left of the notification area (and left of
/// TrafficMonitor if it is there).
/// Verified on Win11: a window parented into Shell_TrayWnd is composited underneath the XAML taskbar and
/// is barely visible, so this is a top-level topmost, non-activating, per-pixel-alpha window placed over
/// the taskbar instead. Follow the taskbar's z-order so windows covering it also cover the readout.
/// </summary>
internal sealed class TaskbarWidget : Form
{
    private TaskbarReadout _readout = TaskbarReadout.Create(0, 0, 0, false, WidgetLayout.Protocols);
    private int _measuredDpi, _width;
    private Rectangle _lastBounds;
    private bool _taskbarLight = ReadTaskbarLight();
    private readonly WinEventDelegate _onForeground;
    private IntPtr _hook;

    public event EventHandler? LeftClicked;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public ContextMenuStrip? RightClickMenu { get; set; }

    public TaskbarWidget()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        // Redraw when the bounds change here too: SetRates only redraws on a bounds change it sees itself or
        // on new rates, so an idle 0 B/s readout would otherwise keep a bitmap of the old size.
        _onForeground = (hook, evt, hwnd, obj, child, thread, time) => { if (Reposition()) Render(); };
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _onForeground, 0, 0, WINEVENT_OUTOFCONTEXT);
    }

    public void SetRates(long v4Down, long v6Down, bool hot) =>
        SetRates(v4Down, v6Down, 0, hot, WidgetLayout.Protocols);

    public void SetRates(long v4Down, long v6Down, long upload, bool hot, WidgetLayout layout)
    {
        var next = TaskbarReadout.Create(v4Down, v6Down, upload, hot, layout);
        bool changed = _readout != next;
        if (next.Protocols != _readout.Protocols) _measuredDpi = 0;
        _readout = next;
        if (Reposition() || changed)
            Render();
    }

    /// <summary>Places the widget left of the tray area. Returns true if the bounds changed.</summary>
    private bool Reposition()
    {
        if (IsDisposed || !IsHandleCreated)
            return false;
        var tray = FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero || !GetWindowRect(tray, out var tr) || !IsWindowVisible(tray) || IsFullscreenActive())
        {
            HideWidget();
            return false;
        }
        var screen = Screen.FromHandle(tray).Bounds;
        bool horizontalBottom = tr.R - tr.L >= screen.Width / 2 && tr.B >= screen.Bottom - 1 && tr.T > screen.Top + screen.Height / 2;
        bool autoHidden = tr.T >= screen.Bottom - LogicalToDeviceUnits(4);
        if (!horizontalBottom || autoHidden)
        {
            HideWidget();
            return false;
        }

        int anchor = tr.R;
        var notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
        if (notify != IntPtr.Zero && GetWindowRect(notify, out var nr))
            anchor = nr.L;
        // Other taskbar widgets (TrafficMonitor uses a #32770 window) sit left of the tray; go left of them.
        for (IntPtr c = FindWindowEx(tray, IntPtr.Zero, "#32770", null); c != IntPtr.Zero; c = FindWindowEx(tray, c, "#32770", null))
            if (IsWindowVisible(c) && GetWindowRect(c, out var cr) && cr.R <= anchor + 2)
                anchor = Math.Min(anchor, cr.L);

        int h = tr.B - tr.T;
        int w = MeasureWidth();
        var bounds = new Rectangle(anchor - w - LogicalToDeviceUnits(6), tr.T, w, h);
        bool changed = bounds != _lastBounds;
        if (!PlaceAboveTaskbar(tray, bounds, changed))
        {
            HideWidget();
            return false;
        }
        if (!Visible)
            Visible = true;
        _lastBounds = bounds;
        return changed;
    }

    // A higher-privilege window can be denied as an insertion point. Skip it only if
    // it cannot cover the readout. Otherwise stay hidden and retry on the next tick.
    private bool PlaceAboveTaskbar(IntPtr tray, Rectangle bounds, bool changed)
    {
        var above = GetWindow(tray, GW_HWNDPREV);
        // Bound the walk in case Explorer or another application is reordering windows.
        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (above == Handle && !changed) return true;
            uint flags = above == Handle ? SWP_NOACTIVATE | SWP_NOZORDER : SWP_NOACTIVATE;
            if (SetWindowPos(Handle, above == IntPtr.Zero ? HWND_TOPMOST : above,
                bounds.X, bounds.Y, bounds.Width, bounds.Height, flags))
                return true;
            if (Marshal.GetLastWin32Error() != ERROR_ACCESS_DENIED || above == IntPtr.Zero || above == Handle)
                return false;
            if (IsWindowVisible(above) && (!GetWindowRect(above, out var r) ||
                bounds.IntersectsWith(Rectangle.FromLTRB(r.L, r.T, r.R, r.B))))
                return false;
            above = GetWindow(above, GW_HWNDPREV);
        }
        return false;
    }

    private void HideWidget()
    {
        if (Visible)
            Visible = false;
        _lastBounds = Rectangle.Empty;
    }

    // Sized to match TrafficMonitor's taskbar text (measured: 20 px glyph rows, 28 px line pitch at 175%).
    private const float FontPoints = 6.25f;
    private const int LinePitch = 16; // logical px

    private Font NewFont(FontStyle style = FontStyle.Regular) => new(Theme.NumberFamily, FontPoints * DeviceDpi / 96f, style, GraphicsUnit.Point, 1, false);

    private int MeasureWidth()
    {
        if (_measuredDpi == DeviceDpi) return _width;
        // Measure on a 96-dpi bitmap like Render() draws (fonts are pre-scaled to the monitor DPI), and use a
        // fixed width for the widest value so the widget does not jitter as numbers change.
        using var bmp = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bmp);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var bold = NewFont(FontStyle.Bold); // the hot v4 line is bold, so size for that
        string sample = _readout.Protocols ? "8888.88 MB/s" : "↑↓ 8888.88 MB/s";
        float width = g.MeasureString(sample, bold, PointF.Empty, StringFormat.GenericTypographic).Width;
        _measuredDpi = DeviceDpi;
        return _width = (int)Math.Ceiling(width) + LogicalToDeviceUnits(12);
    }

    private void Render()
    {
        if (_lastBounds.IsEmpty)
            return;
        int w = _lastBounds.Width, h = _lastBounds.Height;
        using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            // Alpha 1 keeps the whole rectangle clickable while staying invisible.
            g.Clear(Color.FromArgb(1, 0, 0, 0));
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            DrawReadout(g, w, h);
        }
        Present(bmp);
    }

    private void DrawReadout(Graphics g, int w, int h)
    {
        var colors = _taskbarLight ? TaskbarColors.Light : TaskbarColors.Dark;
        var neutral = _taskbarLight ? Color.FromArgb(0x20, 0x20, 0x20) : Color.WhiteSmoke;
        using var regular = NewFont();
        using var bold = NewFont(FontStyle.Bold);
        float lineH = LogicalToDeviceUnits(LinePitch);
        float top = (h - lineH * (_readout.Second == null ? 1 : 2)) / 2f;
        Color first = _readout.Highlight ? colors.Hot : _readout.Protocols ? colors.V4 : neutral;
        DrawLine(g, _readout.First, first, _readout.Highlight ? bold : regular, top, lineH, w);
        if (_readout.Second is { } second)
            DrawLine(g, second, _readout.Protocols ? colors.V6 : neutral, regular, top + lineH, lineH, w);
    }

    private void DrawLine(Graphics g, string text, Color color, Font font, float y, float lineH, int w)
    {
        using var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, new RectangleF(0, y, w - LogicalToDeviceUnits(6), lineH), sf);
    }

    private void Present(Bitmap bmp)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero), memDc = CreateCompatibleDC(screenDc);
        IntPtr hBitmap = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(memDc, hBitmap);
        try
        {
            var size = new SIZE { cx = bmp.Width, cy = bmp.Height };
            var src = new POINT();
            var dst = new POINT { x = _lastBounds.X, y = _lastBounds.Y };
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>Debug aid (--render-ui): what is on screen where the widget sits.</summary>
    public void SaveScreenCapture(string path)
    {
        if (_lastBounds.IsEmpty)
            return;
        using var bmp = new Bitmap(_lastBounds.Width, _lastBounds.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            IntPtr dst = g.GetHdc(), screen = GetDC(IntPtr.Zero);
            BitBlt(dst, 0, 0, bmp.Width, bmp.Height, screen, _lastBounds.X, _lastBounds.Y, 0x00CC0020 | 0x40000000); // SRCCOPY | CAPTUREBLT
            ReleaseDC(IntPtr.Zero, screen);
            g.ReleaseHdc(dst);
        }
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
            LeftClicked?.Invoke(this, EventArgs.Empty);
        else if (e.Button == MouseButtons.Right && RightClickMenu is { } menu)
        {
            menu.Show(Cursor.Position);
            // WS_EX_NOACTIVATE leaves the previous app in the foreground. Activate only
            // the popup so clicking back into that app dismisses it and Esc returns focus.
            if (menu.Visible)
                SetForegroundWindow(menu.Handle);
        }
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General)
            return;
        bool light = ReadTaskbarLight();
        if (light != _taskbarLight && IsHandleCreated)
        {
            _taskbarLight = light;
            BeginInvoke(Render);
        }
    }

    /// <summary>The taskbar follows the *system* theme, not the app theme.</summary>
    private static bool ReadTaskbarLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int v && v != 0;
    }

    // Also used by game mode when the user has turned the widget off. Shell "busy"
    // and presentation mode alone are not evidence of a fullscreen window.
    internal static bool IsFullscreenActive()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero || !IsWindowVisible(window) || IsIconic(window)
            || !GetClientRect(window, out var rect)) return false;
        var topLeft = new POINT();
        if (!ClientToScreen(window, ref topLeft)) return false;
        var className = new StringBuilder(256);
        if (GetClassName(window, className, className.Capacity) == 0) return false;
        bool maximizedWithCaption = IsZoomed(window) && (GetWindowLong(window, GWL_STYLE) & WS_CAPTION) == WS_CAPTION;
        var bounds = new Rectangle(topLeft.x, topLeft.y, rect.R - rect.L, rect.B - rect.T);
        bool exclusive = SHQueryUserNotificationState(out int state) == 0 && state == QUNS_RUNNING_D3D_FULL_SCREEN;
        return FullscreenRules.IsFullscreen(className.ToString(), maximizedWithCaption,
            bounds, Screen.FromHandle(window).Bounds, exclusive);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            if (_hook != IntPtr.Zero)
                UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
        }
        base.Dispose(disposing);
    }

    private const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8, WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOACTIVATE = 0x0010, SWP_NOZORDER = 0x0004, ULW_ALPHA = 2;
    private const uint GW_HWNDPREV = 3;
    private const int ERROR_ACCESS_DENIED = 5;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003, WINEVENT_OUTOFCONTEXT = 0;
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 3, GWL_STYLE = -16, WS_CAPTION = 0x00C00000;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    private delegate void WinEventDelegate(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? name);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr h, ref POINT point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dstDc, ref POINT dst, ref SIZE size, IntPtr srcDc, ref POINT src, int key, ref BLENDFUNCTION blend, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventDelegate cb, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
}
