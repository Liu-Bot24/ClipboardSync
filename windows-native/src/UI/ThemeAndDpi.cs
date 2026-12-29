using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClipboardSync.UI;

/// <summary>
/// Design tokens taken from the Electron client's <c>ui.css</c> (light and
/// <c>prefers-color-scheme: dark</c> blocks). Colors with alpha are composited by GDI+
/// over the shell background exactly as the browser composites them.
/// </summary>
internal sealed record ThemePalette(
    bool Dark,
    bool HighContrast,
    Color WindowBack,
    Color ShellTop,
    Color ShellBottom,
    Color ShellBorder,
    Color Glow,
    Color Surface,
    Color SoftSurface,
    Color Text,
    Color Muted,
    Color Label,
    Color Border,
    Color BorderSoft,
    Color Accent,
    Color AccentStrong,
    Color ButtonBack,
    Color ButtonHoverBack,
    Color ButtonHoverBorder,
    Color FocusRing,
    Color InputBack,
    Color InputFocusRing,
    Color HeaderBack,
    Color HeaderText,
    Color RowHover,
    Color Danger,
    Color PinBack,
    Color PinBorder,
    Color PinText,
    Color SourceBack,
    Color SourceBorder,
    Color HistoryItemBack,
    Color HistoryItemHover,
    Color ThumbBack,
    Color PlaceholderTint1,
    Color PlaceholderTint2,
    Color PlaceholderEdge,
    Color PlaceholderMiddle,
    Color PlaceholderText,
    Color CheckBack,
    Color CheckBorder,
    Color CheckMark,
    Color ScrollThumb,
    Color ScrollThumbHover)
{
    private static Color Rgb(int value) => Color.FromArgb((value >> 16) & 255, (value >> 8) & 255, value & 255);
    private static Color Rgba(int r, int g, int b, double a) => Color.FromArgb((int)Math.Round(a * 255), r, g, b);

    public static readonly ThemePalette Light = new(
        Dark: false, HighContrast: false,
        WindowBack: Rgb(0xf4f6f8),
        ShellTop: Rgba(255, 255, 255, 0.98),
        ShellBottom: Rgba(247, 249, 252, 0.98),
        ShellBorder: Rgba(148, 163, 184, 0.32),
        Glow: Rgba(20, 184, 166, 0.11),
        Surface: Rgba(255, 255, 255, 0.92),
        SoftSurface: Rgba(255, 255, 255, 0.72),
        Text: Rgb(0x151922),
        Muted: Rgb(0x667085),
        Label: Rgb(0x303744),
        Border: Rgb(0xd8dee8),
        BorderSoft: Rgb(0xebeff5),
        Accent: Rgb(0x14b8a6),
        AccentStrong: Rgb(0x0f766e),
        ButtonBack: Color.White,
        ButtonHoverBack: Rgb(0xf9fafb),
        ButtonHoverBorder: Rgb(0xaeb8c7),
        FocusRing: Rgba(20, 184, 166, 0.55),
        InputBack: Color.White,
        InputFocusRing: Rgba(20, 184, 166, 0.12),
        HeaderBack: Rgba(248, 250, 252, 0.85),
        HeaderText: Rgb(0x4b5563),
        RowHover: Rgba(20, 184, 166, 0.06),
        Danger: Rgb(0xb42318),
        PinBack: Rgba(255, 255, 255, 0.72),
        PinBorder: Rgb(0xebeff5),
        PinText: Rgb(0x475467),
        SourceBack: Rgba(248, 250, 252, 0.72),
        SourceBorder: Rgb(0xebeff5),
        HistoryItemBack: Rgba(255, 255, 255, 0.84),
        HistoryItemHover: Rgb(0xf9fafb),
        ThumbBack: Rgb(0xf1f5f9),
        PlaceholderTint1: Rgba(20, 184, 166, 0.18),
        PlaceholderTint2: Rgba(245, 158, 11, 0.24),
        PlaceholderEdge: Rgb(0xe5edf5),
        PlaceholderMiddle: Rgb(0xf8fafc),
        PlaceholderText: Rgb(0x475467),
        CheckBack: Color.White,
        CheckBorder: Rgb(0x767676),
        CheckMark: Color.White,
        ScrollThumb: Rgba(100, 116, 139, 0.38),
        ScrollThumbHover: Rgba(100, 116, 139, 0.52));

    public static readonly ThemePalette Night = Light with
    {
        Dark = true,
        WindowBack = Rgb(0x1f242d),
        ShellTop = Rgba(34, 39, 49, 0.98),
        ShellBottom = Rgba(27, 31, 39, 0.98),
        ShellBorder = Rgba(148, 163, 184, 0.2),
        Glow = Rgba(20, 184, 166, 0.16),
        Surface = Rgb(0x2a2d35),
        SoftSurface = Rgba(42, 45, 53, 0.74),
        Text = Rgb(0xf3f5f7),
        Muted = Rgb(0xaab2c0),
        Label = Rgb(0xd8dee8),
        Border = Rgb(0x424854),
        BorderSoft = Rgb(0x3a404b),
        ButtonBack = Rgb(0x2a2d35),
        ButtonHoverBack = Rgb(0x343946),
        ButtonHoverBorder = Rgb(0x596171),
        FocusRing = Rgba(45, 212, 191, 0.72),
        InputBack = Rgb(0x20232a),
        HeaderBack = Rgba(32, 35, 42, 0.9),
        HeaderText = Rgb(0xc8d0dc),
        RowHover = Rgba(20, 184, 166, 0.1),
        Danger = Rgb(0xfda29b),
        PinBack = Rgba(42, 45, 53, 0.76),
        PinBorder = Rgb(0x424854),
        PinText = Rgb(0xcbd5e1),
        SourceBack = Rgba(32, 35, 42, 0.72),
        SourceBorder = Rgb(0x3a404b),
        HistoryItemBack = Rgb(0x2a2d35),
        HistoryItemHover = Rgb(0x343946),
        PlaceholderTint1 = Rgba(45, 212, 191, 0.18),
        PlaceholderTint2 = Rgba(251, 191, 36, 0.22),
        PlaceholderEdge = Rgb(0x3a404b),
        PlaceholderMiddle = Rgb(0x252a34),
        PlaceholderText = Rgb(0xcbd5e1),
        CheckBack = Rgb(0x3b3b3b),
        CheckBorder = Rgb(0x858585)
    };

    private static ThemePalette Contrast()
    {
        Color window = SystemColors.Window, text = SystemColors.WindowText, highlight = SystemColors.Highlight;
        return Light with
        {
            HighContrast = true,
            WindowBack = window, ShellTop = window, ShellBottom = window, ShellBorder = text, Glow = Color.Transparent,
            Surface = window, SoftSurface = window, Text = text, Muted = SystemColors.GrayText, Label = text,
            Border = text, BorderSoft = text, Accent = highlight, AccentStrong = highlight,
            ButtonBack = SystemColors.ButtonFace, ButtonHoverBack = SystemColors.Highlight, ButtonHoverBorder = text,
            FocusRing = highlight, InputBack = window, InputFocusRing = Color.Transparent,
            HeaderBack = window, HeaderText = text, RowHover = SystemColors.Highlight, Danger = text,
            PinBack = window, PinBorder = text, PinText = text, SourceBack = window, SourceBorder = text,
            HistoryItemBack = window, HistoryItemHover = SystemColors.Highlight, ThumbBack = window,
            PlaceholderTint1 = Color.Transparent, PlaceholderTint2 = Color.Transparent,
            PlaceholderEdge = window, PlaceholderMiddle = window, PlaceholderText = text,
            CheckBack = window, CheckBorder = text, CheckMark = SystemColors.HighlightText,
            ScrollThumb = SystemColors.GrayText, ScrollThumbHover = text
        };
    }

    public static ThemePalette Read()
    {
        if (SystemInformation.HighContrast) return Contrast();
        switch (Environment.GetEnvironmentVariable("CLIPBOARD_SYNC_QA_THEME")?.Trim().ToLowerInvariant())
        {
            case "dark": return Night;
            case "light": return Light;
        }
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is 0 ? Night : Light;
        }
        catch (System.Security.SecurityException) { return Light; }
        catch (UnauthorizedAccessException) { return Light; }
    }
}

internal enum UiFont { Title, Body, Small, SmallBold, SmallSemibold, BodySemibold, Tiny }

/// <summary>Fonts sized in CSS pixels at the window's current DPI.</summary>
internal sealed class UiFonts : IDisposable
{
    private readonly Font[] _fonts;

    public UiFonts(float scale)
    {
        Font Make(string family, float px, FontStyle style) => new(family, px * scale, style, GraphicsUnit.Pixel);
        _fonts = new[]
        {
            Make("Segoe UI", 16, FontStyle.Bold),
            Make("Segoe UI", 13, FontStyle.Regular),
            Make("Segoe UI", 12, FontStyle.Regular),
            Make("Segoe UI", 12, FontStyle.Bold),
            Make("Segoe UI Semibold", 12, FontStyle.Regular),
            Make("Segoe UI Semibold", 13, FontStyle.Regular),
            Make("Segoe UI", 11, FontStyle.Regular),
        };
    }

    public Font this[UiFont font] => _fonts[(int)font];

    public void Dispose()
    {
        foreach (var font in _fonts) font.Dispose();
    }
}

/// <summary>Everything a widget needs to paint itself: palette, DPI scale and fonts.</summary>
internal sealed class UiContext
{
    public UiContext(ThemePalette palette, float scale, UiFonts fonts)
    {
        Palette = palette;
        Scale = scale;
        Fonts = fonts;
    }

    public ThemePalette Palette { get; }
    public float Scale { get; }
    public UiFonts Fonts { get; }
    public int Px(float logical) => (int)Math.Round(logical * Scale);
    public float F(float logical) => logical * Scale;

    public static readonly UiContext Fallback = new(ThemePalette.Light, 1f, new UiFonts(1f));
}

/// <summary>
/// Base for both windows: per-monitor DPI handling, theme, and the rounded "shell"
/// background (a teal glow in the top-left corner over a soft vertical gradient,
/// framed by a thin border with an 18 px radius).
/// </summary>
internal abstract class DpiForm : Form
{
    private const int WmDpiChanged = 0x02e0;
    private UiFonts? _fonts;
    private int _dpi;
    private bool _dwmRounded;

    protected DpiForm()
    {
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint, true);
        Ui = UiContext.Fallback;
        Palette = ThemePalette.Read();
        UpdateDpi(96);
    }

    public UiContext Ui { get; private set; }
    protected ThemePalette Palette { get; private set; }
    protected int Px(float logical) => Ui.Px(logical);
    protected static void Place(Control control, int x, int y, int w, int h) =>
        control.SetBounds(x, y, Math.Max(0, w), Math.Max(0, h));

    protected void ShowAndActivate()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;

        // STARTF_USESHOWWINDOW/SW_HIDE can override a process's first Show even
        // though WinForms already set Visible. Check the HWND on explicit opens.
        const int GwlStyle = -16, WsVisible = 0x10000000, SwShow = 5;
        if (Visible && IsHandleCreated && (GetWindowLongW(Handle, GwlStyle) & WsVisible) == 0)
            ShowNativeWindow(Handle, SwShow);
        Activate();
    }

    protected void PutOnScreen(Screen screen, Size logicalSize, bool popup)
    {
        UpdateDpi(DpiForScreen(screen));
        var work = screen.WorkingArea;
        int margin = popup ? Px(8) : 0;
        Size size = popup
            ? new Size(Px(logicalSize.Width), Px(logicalSize.Height))
            : SizeFromClientSize(new Size(Px(logicalSize.Width), Px(logicalSize.Height)));
        size = new Size(Math.Min(size.Width, Math.Max(1, work.Width - 2 * margin)),
            Math.Min(size.Height, Math.Max(1, work.Height - 2 * margin)));
        var origin = popup ? PopupLayout.Position(work, size, margin) :
            new Point(work.Left + (work.Width - size.Width) / 2, work.Top + (work.Height - size.Height) / 2);
        Bounds = new Rectangle(origin, size);
        Arrange();
    }

    public void SetTheme(ThemePalette palette)
    {
        Palette = palette;
        Ui = new UiContext(palette, Ui.Scale, Ui.Fonts);
        BackColor = palette.WindowBack;
        ForeColor = palette.Text;
        if (IsHandleCreated)
        {
            int dark = palette.Dark ? 1 : 0;
            if (DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(Handle, 19, ref dark, sizeof(int));
            if (_dwmRounded)
            {
                // DWM draws the rounded popup's 1 px frame; give it the shell border color.
                var c = Blend(palette.ShellBorder, palette.ShellTop);
                int colorRef = c.R | (c.G << 8) | (c.B << 16);
                DwmSetWindowAttribute(Handle, 34, ref colorRef, sizeof(int));
            }
        }
        ApplyTheme();
        Invalidate(true);
    }

    protected abstract void ApplyTheme();
    protected abstract void Arrange();

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { UpdateDpi((int)GetDpiForWindow(Handle)); }
        catch (EntryPointNotFoundException) { }
        if (FormBorderStyle == FormBorderStyle.None)
        {
            int round = 2; // DWMWCP_ROUND (Windows 11); older systems keep square corners.
            _dwmRounded = DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int)) == 0;
        }
        SetTheme(Palette);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            if (FormBorderStyle == FormBorderStyle.None) cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        Arrange();
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = Palette;
        using (var back = new SolidBrush(p.WindowBack)) g.FillRectangle(back, ClientRectangle);
        var shell = ShellBounds();
        if (shell.Width <= 2 || shell.Height <= 2) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        // A frameless popup is clipped and framed by DWM; a framed window shows the rounded shell.
        bool popup = FormBorderStyle == FormBorderStyle.None;
        float radius = p.HighContrast || popup ? 0 : Ui.F(18);
        using var path = Draw.RoundedRect(new RectangleF(shell.X + 0.5f, shell.Y + 0.5f, shell.Width - 1, shell.Height - 1), radius);
        using (var gradient = new LinearGradientBrush(shell, p.ShellTop, p.ShellBottom, LinearGradientMode.Vertical))
            g.FillPath(gradient, path);
        if (p.Glow.A > 0)
        {
            // radial-gradient(circle at top left, glow, transparent 34%): the circle's
            // radius is the distance to the farthest corner.
            float r = (float)Math.Sqrt(shell.Width * (double)shell.Width + shell.Height * (double)shell.Height) * 0.34f;
            using var glowPath = new GraphicsPath();
            glowPath.AddEllipse(shell.X - r, shell.Y - r, 2 * r, 2 * r);
            using var glow = new PathGradientBrush(glowPath)
            {
                CenterPoint = new PointF(shell.X, shell.Y),
                CenterColor = p.Glow,
                SurroundColors = new[] { Color.FromArgb(0, p.Glow) }
            };
            var clip = g.Clip;
            g.SetClip(path, CombineMode.Intersect);
            g.FillEllipse(glow, shell.X - r, shell.Y - r, 2 * r, 2 * r);
            g.Clip = clip;
        }
        if (!(popup && _dwmRounded)) using (var pen = new Pen(p.ShellBorder, 1f)) g.DrawPath(pen, path);
        g.SmoothingMode = SmoothingMode.None;
    }

    protected Rectangle ShellBounds() => ClientRectangle;

    private static Color Blend(Color top, Color under) => Color.FromArgb(
        (top.R * top.A + under.R * (255 - top.A)) / 255,
        (top.G * top.A + under.G * (255 - top.A)) / 255,
        (top.B * top.A + under.B * (255 - top.A)) / 255);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmDpiChanged && m.LParam != IntPtr.Zero)
        {
            var rect = Marshal.PtrToStructure<NativeRect>(m.LParam);
            SuspendLayout();
            try
            {
                UpdateDpi(unchecked((int)m.WParam.ToInt64()) & 0xffff);
                if (WindowState == FormWindowState.Normal)
                    Bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                Arrange();
            }
            finally { ResumeLayout(); }
            Invalidate(true);
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    private void UpdateDpi(int dpi)
    {
        if (dpi <= 0 || dpi == _dpi) return;
        _dpi = dpi;
        var old = _fonts;
        _fonts = new UiFonts(dpi / 96f);
        Ui = new UiContext(Palette, dpi / 96f, _fonts);
        Font = _fonts[UiFont.Body];
        OnUiScaleChanged();
        old?.Dispose();
    }

    /// <summary>Called after fonts and scale change so hosted native inputs can pick up new fonts.</summary>
    protected virtual void OnUiScaleChanged() { }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _fonts?.Dispose();
    }

    private static int DpiForScreen(Screen screen)
    {
        var b = screen.Bounds;
        var monitor = MonitorFromPoint(new Point(b.Left + b.Width / 2, b.Top + b.Height / 2), 2);
        return GetDpiForMonitor(monitor, 0, out int dpi, out _) == 0 ? dpi : 96;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, int flags);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "ShowWindow")] private static extern bool ShowNativeWindow(IntPtr hwnd, int command);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out int x, out int y);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
