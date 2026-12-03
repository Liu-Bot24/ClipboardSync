using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ClipboardSync.Core;

namespace ClipboardSync.UI;

internal enum IconKind { None, History, Refresh }

/// <summary>Painting primitives shared by the custom widgets.</summary>
internal static class Draw
{
    public const TextFormatFlags Line = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine |
        TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        radius = Math.Max(0, Math.Min(radius, Math.Min(r.Width, r.Height) / 2));
        if (radius < 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }
        float d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Fills and strokes a 1 px bordered rounded box aligned to the pixel grid.</summary>
    public static void Box(Graphics g, Rectangle bounds, float radius, Color fill, Color border, float borderWidth = 1f)
    {
        if (bounds.Width <= 1 || bounds.Height <= 1) return;
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        float inset = borderWidth / 2;
        using var path = RoundedRect(new RectangleF(bounds.X + inset, bounds.Y + inset,
            bounds.Width - borderWidth, bounds.Height - borderWidth), radius);
        if (fill.A > 0) using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
        if (border.A > 0 && borderWidth > 0) using (var pen = new Pen(border, borderWidth)) g.DrawPath(pen, path);
        g.Restore(state);
    }

    public static void Ring(Graphics g, Rectangle bounds, float radius, Color color, float width)
    {
        if (color.A == 0) return;
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using var path = RoundedRect(new RectangleF(bounds.X + width / 2, bounds.Y + width / 2,
            bounds.Width - width, bounds.Height - width), radius);
        using var pen = new Pen(color, width);
        g.DrawPath(pen, path);
        g.Restore(state);
    }

    /// <summary>A checkbox drawn like Chromium's with <c>accent-color</c> set.</summary>
    public static void Check(Graphics g, Rectangle box, GroupCheckState state, UiContext ui)
    {
        var p = ui.Palette;
        float radius = ui.F(2.5f);
        if (state == GroupCheckState.Off)
        {
            Box(g, box, radius, p.CheckBack, p.CheckBorder);
            return;
        }
        Box(g, box, radius, p.AccentStrong, Color.Empty, 0);
        var saved = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        float w = box.Width, h = box.Height;
        using var pen = new Pen(p.CheckMark, Math.Max(1.5f, w * 0.13f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        if (state == GroupCheckState.Mixed)
            g.DrawLine(pen, box.X + w * 0.27f, box.Y + h * 0.5f, box.X + w * 0.73f, box.Y + h * 0.5f);
        else
            g.DrawLines(pen, new[]
            {
                new PointF(box.X + w * 0.24f, box.Y + h * 0.52f),
                new PointF(box.X + w * 0.42f, box.Y + h * 0.70f),
                new PointF(box.X + w * 0.77f, box.Y + h * 0.32f)
            });
        g.Restore(saved);
    }

    /// <summary>The 24x24 stroke icons from the Electron markup, drawn at 16 CSS px.</summary>
    public static void Icon(Graphics g, IconKind kind, RectangleF area, Color color, float scale)
    {
        if (kind == IconKind.None) return;
        float size = 16 * scale, unit = size / 24f;
        float ox = area.X + (area.Width - size) / 2, oy = area.Y + (area.Height - size) / 2;
        PointF P(float x, float y) => new(ox + x * unit, oy + y * unit);
        var saved = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using var pen = new Pen(color, 2 * unit) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var path = new GraphicsPath();
        if (kind == IconKind.History)
        {
            // M3 12a9 9 0 1 0 3-6.7 M3 4v5h5 M12 7v5l3 2
            SvgArc(path, P(3, 12), P(6, 5.3f), 9 * unit, large: true, sweep: false);
            path.StartFigure();
            path.AddLines(new[] { P(3, 4), P(3, 9), P(8, 9) });
            path.StartFigure();
            path.AddLines(new[] { P(12, 7), P(12, 12), P(15, 14) });
        }
        else
        {
            // M20 7v5h-5 M4 17v-5h5 M18.6 9A7 7 0 0 0 6 7.1 M5.4 15A7 7 0 0 0 18 16.9
            path.AddLines(new[] { P(20, 7), P(20, 12), P(15, 12) });
            path.StartFigure();
            path.AddLines(new[] { P(4, 17), P(4, 12), P(9, 12) });
            path.StartFigure();
            SvgArc(path, P(18.6f, 9), P(6, 7.1f), 7 * unit, large: false, sweep: false);
            path.StartFigure();
            SvgArc(path, P(5.4f, 15), P(18, 16.9f), 7 * unit, large: false, sweep: false);
        }
        g.DrawPath(pen, path);
        g.Restore(saved);
    }

    /// <summary>SVG elliptical-arc endpoint parameterization for a circle.</summary>
    private static void SvgArc(GraphicsPath path, PointF from, PointF to, float r, bool large, bool sweep)
    {
        double x1p = (from.X - to.X) / 2.0, y1p = (from.Y - to.Y) / 2.0;
        double rr = r;
        double lambda = (x1p * x1p + y1p * y1p) / (rr * rr);
        if (lambda > 1) rr *= Math.Sqrt(lambda);
        double num = rr * rr * rr * rr - rr * rr * y1p * y1p - rr * rr * x1p * x1p;
        double den = rr * rr * y1p * y1p + rr * rr * x1p * x1p;
        double coef = (large == sweep ? -1 : 1) * Math.Sqrt(Math.Max(0, num / den));
        double cxp = coef * y1p, cyp = -coef * x1p;
        double cx = cxp + (from.X + to.X) / 2.0, cy = cyp + (from.Y + to.Y) / 2.0;
        double start = Math.Atan2((y1p - cyp) / rr, (x1p - cxp) / rr);
        double end = Math.Atan2((-y1p - cyp) / rr, (-x1p - cxp) / rr);
        double delta = end - start;
        if (!sweep && delta > 0) delta -= 2 * Math.PI;
        if (sweep && delta < 0) delta += 2 * Math.PI;
        float d = (float)(2 * rr);
        path.AddArc((float)(cx - rr), (float)(cy - rr), d, d, (float)(start * 180 / Math.PI), (float)(delta * 180 / Math.PI));
    }

    /// <summary>The CSS image placeholder: two gradients and a centered bold label.</summary>
    public static void ImagePlaceholder(Graphics g, Rectangle r, string text, UiContext ui)
    {
        var p = ui.Palette;
        var saved = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = RoundedRect(r, ui.F(6));
        g.SetClip(path, CombineMode.Intersect);
        using (var middle = new SolidBrush(p.PlaceholderMiddle)) g.FillRectangle(middle, r);
        int edge = (int)Math.Round(r.Width * 0.18);
        using (var side = new SolidBrush(p.PlaceholderEdge))
        {
            g.FillRectangle(side, r.X, r.Y, edge, r.Height);
            g.FillRectangle(side, r.Right - edge, r.Y, edge, r.Height);
        }
        if (p.PlaceholderTint1.A > 0)
            using (var tint = new LinearGradientBrush(r, p.PlaceholderTint1, p.PlaceholderTint2, 45f)) g.FillRectangle(tint, r);
        g.Restore(saved);
        TextRenderer.DrawText(g, text, ui.Fonts[UiFont.SmallBold], r, p.PlaceholderText,
            Line | TextFormatFlags.HorizontalCenter);
    }

    // The overload without a device context pads its result; measure on a memory DC like painting does.
    private static readonly Bitmap MeasureSurface = new(1, 1);
    private static readonly Graphics MeasureGraphics = Graphics.FromImage(MeasureSurface);

    public static Size Measure(string text, Font font) =>
        TextRenderer.MeasureText(MeasureGraphics, text, font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

    public static Size Measure(string text, Font font, int width, TextFormatFlags flags) =>
        TextRenderer.MeasureText(MeasureGraphics, text, font, new Size(width, int.MaxValue), flags);
}

/// <summary>Base for the owner-drawn widgets: transparent over the shell, DPI and theme from the form.</summary>
internal abstract class UiWidget : Control
{
    protected UiWidget()
    {
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.Transparent;
    }

    protected UiContext Ui => (FindForm() as DpiForm)?.Ui ?? UiContext.Fallback;
    protected bool Hover { get; private set; }
    protected bool Pressed { get; private set; }
    protected bool ShowFocus => Focused && ShowFocusCues;

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Hover = false; Pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { Pressed = true; Invalidate(); }
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (Pressed) { Pressed = false; Invalidate(); }
    }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

    /// <summary>Accessible object whose default action is a click on the widget.</summary>
    protected class ClickAccessible : ControlAccessibleObject
    {
        private readonly UiWidget _widget;
        public ClickAccessible(UiWidget widget) : base(widget) => _widget = widget;
        public override string DefaultAction => "Press";
        public override void DoDefaultAction() { if (_widget.Enabled) _widget.Activate(); }
    }

    /// <summary>Keyboard, mouse and accessibility activation.</summary>
    protected virtual void Activate() { }
}

/// <summary>Single-line or wrapping text painted over the shell.</summary>
internal sealed class TextLabel : UiWidget
{
    private UiFont _font = UiFont.Body;
    private Func<ThemePalette, Color> _color = p => p.Text;
    private TextFormatFlags _flags = Draw.Line;

    public TextLabel()
    {
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
    }

    public UiFont FontKind { get => _font; set { _font = value; Invalidate(); } }
    public Func<ThemePalette, Color> ColorOf { get => _color; set { _color = value; Invalidate(); } }
    public TextFormatFlags Flags { get => _flags; set { _flags = value; Invalidate(); } }
    public bool Wrap
    {
        set => Flags = value
            ? TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter
            : Draw.Line;
    }

    public bool IsTruncated => Draw.Measure(Text, Ui.Fonts[_font]).Width > Width;

    protected override void OnPaint(PaintEventArgs e) =>
        TextRenderer.DrawText(e.Graphics, Text, Ui.Fonts[_font], ClientRectangle, _color(Ui.Palette), _flags);
}

internal enum ButtonKind { Normal, Icon, Danger }

/// <summary>The CSS <c>button</c>: 1 px border, 8 px radius, hover tint, 1 px press offset.</summary>
internal sealed class FlatButton : UiWidget
{
    private IconKind _icon;

    public FlatButton(ButtonKind kind = ButtonKind.Normal, IconKind icon = IconKind.None)
    {
        Kind = kind;
        _icon = icon;
        TabStop = true;
        AccessibleRole = AccessibleRole.PushButton;
    }

    public ButtonKind Kind { get; }
    public UiFont FontKind { get; set; } = UiFont.Small;

    public int PreferredWidth(float paddingX) =>
        Kind == ButtonKind.Icon ? Ui.Px(32) : Draw.Measure(Text, Ui.Fonts[FontKind]).Width + Ui.Px(paddingX * 2 + 2);

    public void PerformClick() { if (Enabled && Visible) OnClick(EventArgs.Empty); }
    protected override void Activate() => PerformClick();

    protected override void OnMouseUp(MouseEventArgs e)
    {
        bool click = Pressed && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location);
        base.OnMouseUp(e);
        if (click) PerformClick();
    }

    // Clicks are raised from OnMouseUp so that a press dragged off the button is cancelled.
    protected override void OnClick(EventArgs e)
    {
        if (e is MouseEventArgs) return;
        base.OnClick(e);
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Enter or Keys.Space || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Enter) { e.Handled = true; PerformClick(); }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.KeyCode == Keys.Space) { e.Handled = true; PerformClick(); }
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new ClickAccessible(this);

    protected override void OnPaint(PaintEventArgs e)
    {
        var ui = Ui;
        var p = ui.Palette;
        var g = e.Graphics;
        bool hot = Hover && Enabled;
        var bounds = ClientRectangle;
        if (Pressed && hot) bounds.Offset(0, 1);
        Draw.Box(g, bounds, ui.F(8), hot ? p.ButtonHoverBack : p.ButtonBack, hot ? p.ButtonHoverBorder : p.Border);
        if (ShowFocus) Draw.Ring(g, ClientRectangle, ui.F(8), p.FocusRing, ui.F(2));
        Color text = !Enabled ? p.Muted : Kind == ButtonKind.Danger ? p.Danger : p.Text;
        if (_icon != IconKind.None) Draw.Icon(g, _icon, bounds, text, ui.Scale);
        else TextRenderer.DrawText(g, Text, ui.Fonts[FontKind], bounds, text, Draw.Line | TextFormatFlags.HorizontalCenter);
    }
}

/// <summary>A label with a leading checkbox; optionally drawn as the history window's "pin" chip.</summary>
internal sealed class CheckField : UiWidget
{
    private bool _checked;

    public CheckField()
    {
        TabStop = true;
        AccessibleRole = AccessibleRole.CheckButton;
    }

    public event Action<bool>? Toggled;
    public bool Chip { get; set; }
    public float BoxSize { get; set; } = 15;
    public float Gap { get; set; } = 5;
    /// <summary>Chromium's default 4 px left margin on a checkbox.</summary>
    public float LeadMargin { get; set; }
    public UiFont FontKind { get; set; } = UiFont.Body;
    public bool Checked
    {
        get => _checked;
        set { if (_checked == value) return; _checked = value; Invalidate(); AccessibilityNotifyClients(AccessibleEvents.StateChange, -1); }
    }

    public int PreferredWidth() =>
        Ui.Px(LeadMargin + BoxSize + Gap + (Chip ? 22 : 0) + 1) + Draw.Measure(Text, Ui.Fonts[FontKind]).Width;

    protected override void Activate()
    {
        if (!Enabled) return;
        Checked = !Checked;
        Toggled?.Invoke(Checked);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        bool click = Pressed && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location);
        base.OnMouseUp(e);
        if (click) { Focus(); Activate(); }
    }

    protected override bool IsInputKey(Keys keyData) => keyData == Keys.Space || base.IsInputKey(keyData);

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.KeyCode == Keys.Space) { e.Handled = true; Activate(); }
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new CheckAccessible(this);

    protected override void OnPaint(PaintEventArgs e)
    {
        var ui = Ui;
        var p = ui.Palette;
        var g = e.Graphics;
        int x = ui.Px(LeadMargin);
        if (Chip)
        {
            Draw.Box(g, ClientRectangle, ui.F(8), p.PinBack, p.PinBorder);
            x += ui.Px(11);
        }
        int size = ui.Px(BoxSize);
        var box = new Rectangle(x, (Height - size) / 2, size, size);
        Draw.Check(g, box, _checked ? GroupCheckState.On : GroupCheckState.Off, ui);
        if (ShowFocus)
        {
            var ring = box;
            ring.Inflate(ui.Px(3), ui.Px(3));
            Draw.Ring(g, ring, ui.F(4), p.FocusRing, ui.F(2));
        }
        var textBounds = Rectangle.FromLTRB(box.Right + ui.Px(Gap), 0, Width - (Chip ? ui.Px(11) : 0), Height);
        Color color = !Enabled ? p.Muted : Chip ? p.PinText : p.Label;
        TextRenderer.DrawText(g, Text, ui.Fonts[FontKind], textBounds, color, Draw.Line);
    }

    private sealed class CheckAccessible : ClickAccessible
    {
        private readonly CheckField _owner;
        public CheckAccessible(CheckField owner) : base(owner) => _owner = owner;
        public override string DefaultAction => _owner.Checked ? "Uncheck" : "Check";
        public override AccessibleStates State =>
            base.State | (_owner.Checked ? AccessibleStates.Checked : AccessibleStates.None);
    }
}

internal enum CardKind { Card, Soft, Section }

/// <summary>A rounded panel: <c>.panel</c>/<c>details</c> cards and the softer controls strip.</summary>
internal sealed class Card : UiWidget
{
    public Card(CardKind kind)
    {
        Kind = kind;
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
    }

    public CardKind Kind { get; }
    /// <summary>Y position of the divider under a section header, or -1.</summary>
    public int DividerY { get; set; } = -1;

    protected override void OnPaint(PaintEventArgs e)
    {
        var ui = Ui;
        var p = ui.Palette;
        bool soft = Kind == CardKind.Soft;
        Draw.Box(e.Graphics, ClientRectangle, ui.F(12), soft ? p.SoftSurface : p.Surface, soft ? p.BorderSoft : p.Border);
        if (DividerY > 0)
            using (var pen = new Pen(p.BorderSoft)) e.Graphics.DrawLine(pen, 1, DividerY, Width - 2, DividerY);
    }
}

/// <summary>The <c>summary</c> row of a collapsible section: disclosure triangle plus bold title.</summary>
internal sealed class DisclosureHeader : UiWidget
{
    private bool _expanded;

    public DisclosureHeader()
    {
        TabStop = true;
        AccessibleRole = AccessibleRole.OutlineButton;
        Cursor = Cursors.Hand;
    }

    public event Action? Toggled;
    public bool Expanded
    {
        get => _expanded;
        set { if (_expanded == value) return; _expanded = value; Invalidate(); AccessibilityNotifyClients(AccessibleEvents.StateChange, -1); }
    }

    protected override void Activate()
    {
        Expanded = !Expanded;
        Toggled?.Invoke();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        bool click = Pressed && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location);
        base.OnMouseUp(e);
        if (click) Activate();
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Enter or Keys.Space || base.IsInputKey(keyData);
    protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.KeyCode == Keys.Enter) { e.Handled = true; Activate(); } }
    protected override void OnKeyUp(KeyEventArgs e) { base.OnKeyUp(e); if (e.KeyCode == Keys.Space) { e.Handled = true; Activate(); } }
    protected override AccessibleObject CreateAccessibilityInstance() => new HeaderAccessible(this);

    protected override void OnPaint(PaintEventArgs e)
    {
        var ui = Ui;
        var p = ui.Palette;
        var g = e.Graphics;
        float x = ui.F(12), cy = Height / 2f, s = ui.F(8);
        var saved = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var brush = new SolidBrush(p.Text))
        {
            PointF[] triangle = _expanded
                ? new[] { new PointF(x, cy - s * 0.35f), new PointF(x + s, cy - s * 0.35f), new PointF(x + s / 2, cy + s * 0.5f) }
                : new[] { new PointF(x + s * 0.12f, cy - s / 2), new PointF(x + s * 0.12f, cy + s / 2), new PointF(x + s * 0.92f, cy) };
            g.FillPolygon(brush, triangle);
        }
        g.Restore(saved);
        var text = Rectangle.FromLTRB((int)(x + s + ui.F(5)), 0, Width - ui.Px(12), Height);
        TextRenderer.DrawText(g, Text, ui.Fonts[UiFont.SmallBold], text, p.Text, Draw.Line);
        if (ShowFocus)
        {
            var ring = ClientRectangle;
            ring.Inflate(-ui.Px(3), -ui.Px(3));
            Draw.Ring(g, ring, ui.F(6), p.FocusRing, ui.F(2));
        }
    }

    private sealed class HeaderAccessible : ClickAccessible
    {
        private readonly DisclosureHeader _owner;
        public HeaderAccessible(DisclosureHeader owner) : base(owner) => _owner = owner;
        public override string DefaultAction => _owner.Expanded ? "Collapse" : "Expand";
        public override AccessibleStates State =>
            base.State | (_owner.Expanded ? AccessibleStates.Expanded : AccessibleStates.Collapsed);
    }
}

/// <summary>Native edit control with a painted placeholder (also for multi-line boxes).</summary>
internal sealed class CueTextBox : TextBox
{
    private string _cue = "";
    public Color CueColor { get; set; } = SystemColors.GrayText;

    public CueTextBox()
    {
        BorderStyle = BorderStyle.None;
    }

    public string Cue
    {
        get => _cue;
        set
        {
            if (value == _cue) return;
            _cue = value;
            AccessibleDescription = value;
            Invalidate();
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SendMessage(Handle, 0x00d3, (IntPtr)3, IntPtr.Zero); // EM_SETMARGINS: left and right = 0
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (TextLength == 0) Invalidate();
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != 0x000f || TextLength != 0 || _cue.Length == 0) return;
        using var graphics = Graphics.FromHwnd(Handle);
        var flags = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding |
            (Multiline ? TextFormatFlags.WordBreak : TextFormatFlags.SingleLine);
        TextRenderer.DrawText(graphics, _cue, Font, ClientRectangle, CueColor, BackColor, flags);
    }

    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
}

/// <summary>The CSS text input/textarea: rounded border, accent border and soft ring on focus.</summary>
internal sealed class InputBox : UiWidget
{
    public InputBox(bool multiline = false, bool password = false)
    {
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        Box = new CueTextBox { Multiline = multiline, AcceptsReturn = multiline, UseSystemPasswordChar = password, WordWrap = true };
        Controls.Add(Box);
        Box.GotFocus += (_, _) => Invalidate();
        Box.LostFocus += (_, _) => Invalidate();
        if (multiline) Box.TextChanged += (_, _) => UpdateScrollBars();
    }

    public CueTextBox Box { get; }

    /// <summary>Outside space reserved for the 3 px focus ring.</summary>
    public int RingMargin => Ui.Px(3);

    public void ApplyTheme()
    {
        var ui = Ui;
        Box.Font = ui.Fonts[UiFont.Small];
        Box.BackColor = ui.Palette.InputBack;
        Box.ForeColor = ui.Palette.Text;
        Box.CueColor = ui.Palette.Muted;
        if (Box.IsHandleCreated) SetWindowTheme(Box.Handle, ui.Palette.Dark ? "DarkMode_Explorer" : "Explorer", null);
        LayoutBox();
        Invalidate();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        LayoutBox();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Box.Focus();
    }

    private void LayoutBox()
    {
        var ui = Ui;
        int m = RingMargin, border = Math.Max(1, ui.Px(1));
        var frame = Rectangle.Inflate(ClientRectangle, -m, -m);
        int padX = ui.Px(8) + border;
        if (Box.Multiline)
        {
            int padY = ui.Px(4) + border;
            Box.SetBounds(frame.X + padX, frame.Y + padY, Math.Max(1, frame.Width - 2 * padX + ui.Px(4)), Math.Max(1, frame.Height - 2 * padY));
            UpdateScrollBars();
        }
        else
        {
            int h = Box.PreferredHeight;
            Box.SetBounds(frame.X + padX, frame.Y + (frame.Height - h) / 2, Math.Max(1, frame.Width - 2 * padX), h);
        }
    }

    private void UpdateScrollBars()
    {
        if (!Box.Multiline || !Box.IsHandleCreated) return;
        int lineHeight = Math.Max(1, Draw.Measure("Ag", Box.Font).Height);
        int lines = Box.GetLineFromCharIndex(Math.Max(0, Box.TextLength)) + 1;
        var wanted = lines * lineHeight > Box.ClientSize.Height ? ScrollBars.Vertical : ScrollBars.None;
        if (Box.ScrollBars != wanted) Box.ScrollBars = wanted;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var ui = Ui;
        var p = ui.Palette;
        int m = RingMargin;
        var frame = Rectangle.Inflate(ClientRectangle, -m, -m);
        bool focused = Box.Focused;
        if (focused && p.InputFocusRing.A > 0) Draw.Ring(e.Graphics, ClientRectangle, ui.F(11), p.InputFocusRing, ui.F(3));
        Draw.Box(e.Graphics, frame, ui.F(8), p.InputBack, focused ? p.Accent : p.Border);
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);
}

/// <summary>One "recent copy source" suggestion with its add/ignore button.</summary>
internal sealed class SourceRow : UiWidget
{
    public SourceRow(string label, string detail, string action, bool enabled)
    {
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        Label = label;
        Detail = detail;
        Button = new FlatButton { Text = action, Enabled = enabled, AccessibleName = action + " " + label };
        Controls.Add(Button);
        AccessibleRole = AccessibleRole.Grouping;
        AccessibleName = label;
        AccessibleDescription = detail;
    }

    public string Label { get; }
    public string Detail { get; }
    public FlatButton Button { get; }

    public void Arrange()
    {
        var ui = Ui;
        int w = Button.PreferredWidth(8), h = ui.Px(24);
        Button.SetBounds(Width - ui.Px(6) - w, (Height - h) / 2, w, h);
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); Arrange(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var ui = Ui;
        var p = ui.Palette;
        var g = e.Graphics;
        Draw.Box(g, ClientRectangle, ui.F(8), p.SourceBack, p.SourceBorder);
        int left = ui.Px(9), right = Button.Left - ui.Px(8);
        var labelFont = ui.Fonts[UiFont.SmallBold];
        var detailFont = ui.Fonts[UiFont.Tiny];
        int lh = labelFont.Height, dh = detailFont.Height;
        int top = (Height - lh - dh) / 2;
        TextRenderer.DrawText(g, Label, labelFont, Rectangle.FromLTRB(left, top, right, top + lh), p.Text, Draw.Line);
        TextRenderer.DrawText(g, Detail, detailFont, Rectangle.FromLTRB(left, top + lh, right, top + lh + dh), p.Muted, Draw.Line);
    }
}

/// <summary>Thin overlay scrollbar matching the CSS <c>::-webkit-scrollbar</c> styling.</summary>
internal sealed class ThinScroll
{
    private int _dragStartY, _dragStartOffset;

    public int Offset { get; private set; }
    public int Content { get; private set; }
    public int Viewport { get; private set; }
    public Rectangle Track { get; private set; }
    public bool Dragging { get; private set; }
    public bool Visible => Content > Viewport && Viewport > 0;
    public int Max => Math.Max(0, Content - Viewport);

    public void Update(int content, int viewport, Rectangle track)
    {
        Content = content;
        Viewport = viewport;
        Track = track;
        Offset = Math.Max(0, Math.Min(Offset, Max));
    }

    public bool ScrollTo(int offset)
    {
        int next = Math.Max(0, Math.Min(offset, Max));
        if (next == Offset) return false;
        Offset = next;
        return true;
    }

    public Rectangle Thumb(UiContext ui)
    {
        if (!Visible) return Rectangle.Empty;
        int h = Math.Max(ui.Px(44), (int)((long)Track.Height * Viewport / Content));
        h = Math.Min(h, Track.Height);
        int y = Track.Y + (Max == 0 ? 0 : (int)((long)(Track.Height - h) * Offset / Max));
        return new Rectangle(Track.X, y, Track.Width, h);
    }

    public bool BeginDrag(Point point, UiContext ui)
    {
        if (!Visible || !Track.Contains(point)) return false;
        var thumb = Thumb(ui);
        if (!thumb.Contains(point))
        {
            // Clicking the track pages toward the pointer.
            ScrollTo(Offset + (point.Y < thumb.Y ? -Viewport : Viewport));
            return true;
        }
        Dragging = true;
        _dragStartY = point.Y;
        _dragStartOffset = Offset;
        return true;
    }

    public bool Drag(Point point, UiContext ui)
    {
        if (!Dragging) return false;
        var thumb = Thumb(ui);
        int travel = Track.Height - thumb.Height;
        if (travel <= 0) return false;
        return ScrollTo(_dragStartOffset + (int)((long)(point.Y - _dragStartY) * Max / travel));
    }

    public void EndDrag() => Dragging = false;

    public void Paint(Graphics g, UiContext ui, bool hot)
    {
        if (!Visible) return;
        var thumb = Thumb(ui);
        int border = ui.Px(3);
        var inner = Rectangle.Inflate(thumb, -border, -border);
        if (inner.Width <= 0 || inner.Height <= 0) return;
        Draw.Box(g, inner, inner.Width / 2f, hot || Dragging ? ui.Palette.ScrollThumbHover : ui.Palette.ScrollThumb, Color.Empty, 0);
    }
}

/// <summary>Accessible child item of an owner-drawn list.</summary>
internal sealed class ItemAccessible : AccessibleObject
{
    private readonly AccessibleObject _parent;
    private readonly Func<Rectangle> _bounds;
    private readonly Action? _action;
    private readonly AccessibleStates _state;

    public ItemAccessible(AccessibleObject parent, string name, AccessibleRole role, AccessibleStates state,
        Func<Rectangle> bounds, Action? action, string? actionName)
    {
        _parent = parent;
        Name = name;
        Role = role;
        _state = state;
        _bounds = bounds;
        _action = action;
        DefaultAction = actionName ?? "";
    }

    public override string Name { get; set; }
    public override AccessibleRole Role { get; }
    public override AccessibleStates State => _state;
    public override string DefaultAction { get; }
    public override AccessibleObject Parent => _parent;
    public override Rectangle Bounds => _bounds();
    public override void DoDefaultAction() => _action?.Invoke();
}

/// <summary>
/// The device rules table drawn inside its own rounded card (header row, 38 px rows,
/// tri-state send/receive checkboxes in 76 px centered columns).
/// </summary>
internal sealed class DeviceTable : UiWidget
{
    private readonly ThinScroll _scroll = new();
    private readonly ToolTip _tip = new() { ShowAlways = true };
    private DeviceRow[] _rows = Array.Empty<DeviceRow>();
    private int _hoverRow = -1, _focusRow, _focusColumn;
    private bool _scrollHot;
    private string _tipText = "";

    public DeviceTable()
    {
        TabStop = true;
        AccessibleRole = AccessibleRole.Table;
    }

    public event Action<DeviceRow, RuleColumn>? Toggle;
    public string EmptyText { get; set; } = "";
    public string IpHeader { get; set; } = "IP";
    public string SendHeader { get; set; } = "";
    public string ReceiveHeader { get; set; } = "";
    public string SendMixed { get; set; } = "";
    public string ReceiveMixed { get; set; } = "";

    public void SetRows(DeviceRow[] rows)
    {
        string? focusedKey = _focusRow < _rows.Length ? _rows[_focusRow].Key : null;
        _rows = rows;
        int index = Array.FindIndex(rows, row => row.Key == focusedKey);
        _focusRow = index >= 0 ? index : Math.Min(_focusRow, Math.Max(0, rows.Length - 1));
        UpdateScroll();
        Invalidate();
        AccessibilityNotifyClients(AccessibleEvents.Reorder, -1);
    }

    private int RowHeight => Ui.Px(38);
    private int ColumnWidth => Ui.Px(76);
    private int ContentHeight => RowHeight * Math.Max(1, _rows.Length);
    private Rectangle Body => Rectangle.FromLTRB(1, RowHeight + 1, Width - 1, Height - 1);

    private void UpdateScroll()
    {
        var body = Body;
        _scroll.Update(ContentHeight, body.Height, new Rectangle(Width - 1 - Ui.Px(10), body.Y, Ui.Px(10), body.Height));
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); UpdateScroll(); }

    private Rectangle CheckBox(int row, RuleColumn column)
    {
        int size = Ui.Px(15);
        int colX = Width - 1 - ColumnWidth * (column == RuleColumn.Send ? 2 : 1);
        int y = Body.Y + row * RowHeight - _scroll.Offset;
        return new Rectangle(colX + (ColumnWidth - size) / 2, y + (RowHeight - size) / 2, size, size);
    }

    private (int Row, RuleColumn? Column, bool OnIp) HitTest(Point point)
    {
        if (!Body.Contains(point)) return (-1, null, false);
        int row = (point.Y - Body.Y + _scroll.Offset) / RowHeight;
        if (row < 0 || row >= _rows.Length) return (-1, null, false);
        foreach (var column in new[] { RuleColumn.Send, RuleColumn.Receive })
        {
            var hit = CheckBox(row, column);
            hit.Inflate(Ui.Px(5), Ui.Px(5));
            if (hit.Contains(point)) return (row, column, false);
        }
        return (row, null, point.X < Width - 1 - ColumnWidth * 2);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_scroll.Drag(e.Location, Ui)) { Invalidate(); return; }
        bool scrollHot = _scroll.Visible && _scroll.Track.Contains(e.Location);
        var (row, column, onIp) = HitTest(e.Location);
        if (row != _hoverRow || scrollHot != _scrollHot) { _hoverRow = row; _scrollHot = scrollHot; Invalidate(); }
        string tip = "";
        if (row >= 0 && onIp) tip = _rows[row].Key;
        else if (row >= 0 && column == RuleColumn.Send && _rows[row].Send == GroupCheckState.Mixed) tip = SendMixed;
        else if (row >= 0 && column == RuleColumn.Receive && _rows[row].Receive == GroupCheckState.Mixed) tip = ReceiveMixed;
        if (tip != _tipText) { _tipText = tip; _tip.SetToolTip(this, tip.Length == 0 ? null : tip); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverRow = -1;
        _scrollHot = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (_scroll.BeginDrag(e.Location, Ui)) { Capture = true; Invalidate(); return; }
        var (row, column, _) = HitTest(e.Location);
        if (row < 0 || column == null) return;
        _focusRow = row;
        _focusColumn = column == RuleColumn.Send ? 0 : 1;
        Focus();
        Toggle?.Invoke(_rows[row], column.Value);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_scroll.Dragging) { _scroll.EndDrag(); Capture = false; Invalidate(); }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!_scroll.ScrollTo(_scroll.Offset - e.Delta * RowHeight * 3 / 120)) return;
        if (e is HandledMouseEventArgs handled) handled.Handled = true;
        Invalidate();
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Space || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_rows.Length == 0) return;
        switch (e.KeyCode)
        {
            case Keys.Up: _focusRow = Math.Max(0, _focusRow - 1); break;
            case Keys.Down: _focusRow = Math.Min(_rows.Length - 1, _focusRow + 1); break;
            case Keys.Left: _focusColumn = 0; break;
            case Keys.Right: _focusColumn = 1; break;
            default: return;
        }
        e.Handled = true;
        EnsureVisible(_focusRow);
        Invalidate();
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.KeyCode != Keys.Space || _focusRow >= _rows.Length) return;
        e.Handled = true;
        Toggle?.Invoke(_rows[_focusRow], _focusColumn == 0 ? RuleColumn.Send : RuleColumn.Receive);
    }

    private void EnsureVisible(int row)
    {
        int top = row * RowHeight, bottom = top + RowHeight;
        if (top < _scroll.Offset) _scroll.ScrollTo(top);
        else if (bottom > _scroll.Offset + Body.Height) _scroll.ScrollTo(bottom - Body.Height);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var ui = Ui;
        var p = ui.Palette;
        var g = e.Graphics;
        Draw.Box(g, ClientRectangle, ui.F(12), p.Surface, p.Border);
        using var clipPath = Draw.RoundedRect(new RectangleF(1, 1, Width - 2, Height - 2), ui.F(11));
        var saved = g.Save();
        g.SetClip(clipPath, CombineMode.Intersect);

        int rowH = RowHeight, colW = ColumnWidth, pad = ui.Px(12), right = Width - 1;
        var header = new Rectangle(1, 1, Width - 2, rowH);
        using (var brush = new SolidBrush(p.HeaderBack)) g.FillRectangle(brush, header);
        using var soft = new Pen(p.BorderSoft);
        g.DrawLine(soft, 1, header.Bottom - 1, right, header.Bottom - 1);
        var headFont = ui.Fonts[UiFont.SmallBold];
        TextRenderer.DrawText(g, IpHeader, headFont, Rectangle.FromLTRB(pad, header.Y, right - colW * 2, header.Bottom), p.HeaderText, Draw.Line);
        TextRenderer.DrawText(g, SendHeader, headFont, new Rectangle(right - colW * 2, header.Y, colW, rowH), p.HeaderText, Draw.Line | TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, ReceiveHeader, headFont, new Rectangle(right - colW, header.Y, colW, rowH), p.HeaderText, Draw.Line | TextFormatFlags.HorizontalCenter);

        var body = Body;
        g.SetClip(body, CombineMode.Intersect);
        if (_rows.Length == 0)
        {
            TextRenderer.DrawText(g, EmptyText, ui.Fonts[UiFont.Body], new Rectangle(body.X, body.Y, body.Width, rowH), p.Muted,
                Draw.Line | TextFormatFlags.HorizontalCenter);
        }
        else
        {
            var font = ui.Fonts[UiFont.Body];
            int first = Math.Max(0, _scroll.Offset / rowH), last = Math.Min(_rows.Length - 1, (_scroll.Offset + body.Height) / rowH);
            for (int i = first; i <= last; i++)
            {
                int y = body.Y + i * rowH - _scroll.Offset;
                var rowRect = new Rectangle(body.X, y, body.Width, rowH);
                if (i == _hoverRow) using (var hover = new SolidBrush(p.RowHover)) g.FillRectangle(hover, rowRect);
                if (i < _rows.Length - 1) g.DrawLine(soft, body.X, rowRect.Bottom - 1, right, rowRect.Bottom - 1);
                TextRenderer.DrawText(g, _rows[i].Label, font, Rectangle.FromLTRB(pad, y, right - colW * 2 - ui.Px(4), y + rowH), p.Text, Draw.Line);
                Draw.Check(g, CheckBox(i, RuleColumn.Send), _rows[i].Send, ui);
                Draw.Check(g, CheckBox(i, RuleColumn.Receive), _rows[i].Receive, ui);
            }
            if (ShowFocus && _focusRow < _rows.Length)
            {
                var ring = CheckBox(_focusRow, _focusColumn == 0 ? RuleColumn.Send : RuleColumn.Receive);
                ring.Inflate(ui.Px(3), ui.Px(3));
                Draw.Ring(g, ring, ui.F(4), p.FocusRing, ui.F(2));
            }
        }
        g.Restore(saved);
        _scroll.Paint(g, ui, _scrollHot);
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new TableAccessible(this);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }

    private sealed class TableAccessible : ControlAccessibleObject
    {
        private readonly DeviceTable _table;
        public TableAccessible(DeviceTable table) : base(table) => _table = table;
        public override int GetChildCount() => _table._rows.Length * 2;
        public override AccessibleObject? GetChild(int index)
        {
            int row = index / 2;
            if (row < 0 || row >= _table._rows.Length) return null;
            var device = _table._rows[row];
            var column = index % 2 == 0 ? RuleColumn.Send : RuleColumn.Receive;
            var value = column == RuleColumn.Send ? device.Send : device.Receive;
            string header = column == RuleColumn.Send ? _table.SendHeader : _table.ReceiveHeader;
            var state = value == GroupCheckState.On ? AccessibleStates.Checked : value == GroupCheckState.Mixed ? AccessibleStates.Mixed : AccessibleStates.None;
            return new ItemAccessible(this, device.Label + " " + header, AccessibleRole.CheckButton, state,
                () => _table.RectangleToScreen(_table.CheckBox(row, column)),
                () => _table.Toggle?.Invoke(device, column), value == GroupCheckState.On ? "Uncheck" : "Check");
        }
    }
}

/// <summary>History rows drawn inside their own rounded, scrollable card.</summary>
internal sealed class HistoryList : UiWidget
{
    private readonly ThinScroll _scroll = new();
    private readonly ToolTip _tip = new() { ShowAlways = true };
    private HistoryRow[] _rows = Array.Empty<HistoryRow>();
    private int[] _tops = Array.Empty<int>();
    private int _hover = -1, _focus = -1, _content;
    private bool _scrollHot;
    private string _tipText = "";

    public HistoryList()
    {
        TabStop = true;
        AccessibleRole = AccessibleRole.List;
    }

    public event Action<string>? Activated;
    public string EmptyText { get; set; } = "";
    public HistoryRow[] Rows => _rows;

    public void SetRows(HistoryRow[] rows)
    {
        string? focusedId = _focus >= 0 && _focus < _rows.Length ? _rows[_focus].Id : null;
        string? firstId = RowAt(_scroll.Offset) is int top && top < _rows.Length ? _rows[top].Id : null;
        _rows = rows;
        _focus = Array.FindIndex(rows, row => row.Id == focusedId);
        if (_focus < 0 && Focused && rows.Length != 0) _focus = 0;
        Measure();
        int first = Array.FindIndex(rows, row => row.Id == firstId);
        if (first >= 0) _scroll.ScrollTo(_tops[first]);
        Invalidate();
        AccessibilityNotifyClients(AccessibleEvents.Reorder, -1);
    }

    private int RowHeight(HistoryRow row) => row.IsImage ? Ui.Px(8 + 38 + 8) : Math.Max(Ui.Px(40), Ui.Px(16) + Ui.Fonts[UiFont.Body].Height);

    private void Measure()
    {
        _tops = new int[_rows.Length];
        int y = 0;
        for (int i = 0; i < _rows.Length; i++)
        {
            _tops[i] = y;
            y += RowHeight(_rows[i]) + (i == 0 ? 0 : 0);
        }
        _content = y + Ui.Px(6);
        UpdateScroll();
    }

    private Rectangle Viewport => Rectangle.FromLTRB(1, 1, Width - 1, Height - 1);

    private void UpdateScroll()
    {
        var view = Viewport;
        _scroll.Update(_content, view.Height, new Rectangle(view.Right - Ui.Px(10), view.Y, Ui.Px(10), view.Height));
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); Measure(); }
    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); Measure(); }

    private int? RowAt(int contentY)
    {
        for (int i = 0; i < _rows.Length; i++)
            if (contentY >= _tops[i] && contentY < _tops[i] + RowHeight(_rows[i])) return i;
        return null;
    }

    private Rectangle RowRect(int index)
    {
        var view = Viewport;
        return new Rectangle(view.X, view.Y + _tops[index] - _scroll.Offset, view.Width - Ui.Px(3), RowHeight(_rows[index]));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_scroll.Drag(e.Location, Ui)) { Invalidate(); return; }
        bool scrollHot = _scroll.Visible && _scroll.Track.Contains(e.Location);
        int hover = !scrollHot && Viewport.Contains(e.Location) && RowAt(e.Y - Viewport.Y + _scroll.Offset) is int row ? row : -1;
        if (hover != _hover || scrollHot != _scrollHot) { _hover = hover; _scrollHot = scrollHot; Invalidate(); }
        Cursor = hover >= 0 ? Cursors.Hand : Cursors.Default;
        string tip = hover >= 0 && e.X < RowRect(hover).X + Ui.Px(10 + 96) ? _rows[hover].Source : "";
        if (tip != _tipText) { _tipText = tip; _tip.SetToolTip(this, tip.Length == 0 ? null : tip); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        _scrollHot = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Left && _scroll.BeginDrag(e.Location, Ui)) { Capture = true; Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        bool wasDragging = _scroll.Dragging;
        base.OnMouseUp(e);
        if (wasDragging) { _scroll.EndDrag(); Capture = false; Invalidate(); return; }
        if (e.Button != MouseButtons.Left || _scroll.Track.Contains(e.Location) && _scroll.Visible) return;
        if (Viewport.Contains(e.Location) && RowAt(e.Y - Viewport.Y + _scroll.Offset) is int row)
        {
            _focus = row;
            Invalidate();
            Activated?.Invoke(_rows[row].Id);
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!_scroll.ScrollTo(_scroll.Offset - e.Delta * Ui.Px(40) * 3 / 120)) return;
        if (e is HandledMouseEventArgs handled) handled.Handled = true;
        Invalidate();
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown or Keys.Enter or Keys.Space
        || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_rows.Length == 0) return;
        int page = Math.Max(1, Viewport.Height / Ui.Px(40));
        int next = e.KeyCode switch
        {
            Keys.Up => Math.Max(0, _focus - 1),
            Keys.Down => Math.Min(_rows.Length - 1, _focus + 1),
            Keys.Home => 0,
            Keys.End => _rows.Length - 1,
            Keys.PageUp => Math.Max(0, _focus - page),
            Keys.PageDown => Math.Min(_rows.Length - 1, _focus + page),
            _ => int.MinValue
        };
        if (e.KeyCode == Keys.Enter && _focus >= 0) { e.Handled = true; Activated?.Invoke(_rows[_focus].Id); return; }
        if (next == int.MinValue) return;
        e.Handled = true;
        _focus = next;
        int top = _tops[next], bottom = top + RowHeight(_rows[next]);
        if (top < _scroll.Offset) _scroll.ScrollTo(top);
        else if (bottom > _scroll.Offset + Viewport.Height) _scroll.ScrollTo(bottom - Viewport.Height);
        Invalidate();
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.KeyCode == Keys.Space && _focus >= 0 && _focus < _rows.Length) { e.Handled = true; Activated?.Invoke(_rows[_focus].Id); }
    }

    protected override void OnGotFocus(EventArgs e)
    {
        if (_focus < 0 && _rows.Length != 0) _focus = 0;
        base.OnGotFocus(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var ui = Ui;
        var p = ui.Palette;
        var g = e.Graphics;
        Draw.Box(g, ClientRectangle, ui.F(12), p.Surface, p.Border);
        var view = Viewport;
        using var clipPath = Draw.RoundedRect(new RectangleF(view.X, view.Y, view.Width, view.Height), ui.F(11));
        var saved = g.Save();
        g.SetClip(clipPath, CombineMode.Intersect);
        if (_rows.Length == 0)
        {
            var empty = new Rectangle(view.X + ui.Px(10), view.Y + ui.Px(24), view.Width - ui.Px(20), ui.Fonts[UiFont.Body].Height);
            TextRenderer.DrawText(g, EmptyText, ui.Fonts[UiFont.Body], empty, p.Muted, Draw.Line | TextFormatFlags.HorizontalCenter);
        }
        using var soft = new Pen(p.BorderSoft);
        var small = ui.Fonts[UiFont.Small];
        var body = ui.Fonts[UiFont.Body];
        for (int i = 0; i < _rows.Length; i++)
        {
            var r = RowRect(i);
            if (r.Bottom < view.Top) continue;
            if (r.Top > view.Bottom) break;
            var row = _rows[i];
            using (var back = new SolidBrush(i == _hover ? p.HistoryItemHover : p.HistoryItemBack)) g.FillRectangle(back, r);
            if (i > 0) g.DrawLine(soft, r.X, r.Y, r.Right, r.Y);
            int padX = ui.Px(10), padY = ui.Px(8);
            var source = new Rectangle(r.X + padX, r.Y + padY, ui.Px(96), small.Height);
            TextRenderer.DrawText(g, row.Source, small, source, p.Muted, Draw.Line);
            int previewX = source.Right + ui.Px(8);
            var preview = Rectangle.FromLTRB(previewX, r.Y + padY, r.Right - padX, r.Bottom - padY);
            if (!row.IsImage)
            {
                TextRenderer.DrawText(g, row.Preview, body, new Rectangle(preview.X, preview.Y, preview.Width, body.Height), p.Text, Draw.Line);
            }
            else
            {
                var thumb = new Rectangle(previewX, r.Y + padY, ui.Px(56), ui.Px(38));
                if (row.Thumbnail is Image image) PaintThumbnail(g, thumb, image, ui);
                else Draw.ImagePlaceholder(g, thumb, row.Preview, ui);
            }
            if (i == _focus && ShowFocus) Draw.Ring(g, r, 0, Color.FromArgb(148, p.Accent), ui.F(2));
        }
        g.Restore(saved);
        _scroll.Paint(g, ui, _scrollHot);
    }

    private static void PaintThumbnail(Graphics g, Rectangle box, Image image, UiContext ui)
    {
        var saved = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Draw.RoundedRect(box, ui.F(6));
        using (var back = new SolidBrush(ui.Palette.ThumbBack)) g.FillPath(back, path);
        g.SetClip(path, CombineMode.Intersect);
        float scale = Math.Min((float)box.Width / image.Width, (float)box.Height / image.Height);
        float w = image.Width * scale, h = image.Height * scale;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(image, new RectangleF(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h));
        g.Restore(saved);
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new ListAccessible(this);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _tip.Dispose();
        base.Dispose(disposing);
    }

    private sealed class ListAccessible : ControlAccessibleObject
    {
        private readonly HistoryList _list;
        public ListAccessible(HistoryList list) : base(list) => _list = list;
        public override int GetChildCount() => _list._rows.Length;
        public override AccessibleObject? GetChild(int index)
        {
            if (index < 0 || index >= _list._rows.Length) return null;
            var row = _list._rows[index];
            var state = AccessibleStates.Selectable | (index == _list._focus ? AccessibleStates.Focused : AccessibleStates.None);
            return new ItemAccessible(this, row.Source + " " + row.Preview, AccessibleRole.ListItem, state,
                () => _list.RectangleToScreen(_list.RowRect(index)), () => _list.Activated?.Invoke(row.Id), "Press");
        }
    }
}

internal sealed record HistoryRow(string Id, string Source, string Preview, bool IsImage, Image? Thumbnail)
{
    public override string ToString() => Source + " · " + Preview;
}

/// <summary>A transparent viewport that scrolls its children when they do not fit.</summary>
internal sealed class ScrollHost : UiWidget
{
    private readonly ThinScroll _scroll = new();
    private bool _scrollHot;

    public ScrollHost()
    {
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
    }

    public event Action? Scrolled;
    public int Offset => _scroll.Offset;
    public int Gutter => Ui.Px(10);

    public void SetContentHeight(int height)
    {
        _scroll.Update(height, Height, new Rectangle(Width - Gutter, 0, Gutter, Height));
        Invalidate();
    }

    public void ScrollIntoView(Control child)
    {
        if (!_scroll.Visible) return;
        var r = RectangleToClient(child.RectangleToScreen(child.ClientRectangle));
        bool moved = r.Top < 0 ? _scroll.ScrollTo(_scroll.Offset + r.Top)
            : r.Bottom > Height && _scroll.ScrollTo(_scroll.Offset + Math.Min(r.Top, r.Bottom - Height));
        if (moved) Scrolled?.Invoke();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!_scroll.ScrollTo(_scroll.Offset - e.Delta * Ui.Px(40) / 120)) return;
        if (e is HandledMouseEventArgs handled) handled.Handled = true;
        Scrolled?.Invoke();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_scroll.Drag(e.Location, Ui)) { Scrolled?.Invoke(); return; }
        bool hot = _scroll.Visible && _scroll.Track.Contains(e.Location);
        if (hot != _scrollHot) { _scrollHot = hot; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && _scroll.BeginDrag(e.Location, Ui)) { Capture = true; Scrolled?.Invoke(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_scroll.Dragging) { _scroll.EndDrag(); Capture = false; Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e) => _scroll.Paint(e.Graphics, Ui, _scrollHot);
}

/// <summary>The application icon embedded by the build; absent in test builds.</summary>
internal static class AppIcon
{
    public static Icon? Load()
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("ClipboardSync.AppIcon.ico");
        return stream == null ? null : new Icon(stream);
    }
}

internal sealed class ClipboardMessageWindow : NativeWindow, IDisposable
{
    private readonly Action _clipboardChanged;
    private readonly Action _themeChanged;
    private readonly bool _listening;

    public ClipboardMessageWindow(Action clipboardChanged, Action themeChanged)
    {
        _clipboardChanged = clipboardChanged;
        _themeChanged = themeChanged;
        // A hidden top-level window also receives system theme broadcasts.
        CreateHandle(new CreateParams());
        _listening = AddClipboardFormatListener(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x031d) _clipboardChanged();
        if (m.Msg == 0x001a || m.Msg == 0x031a || m.Msg == 0x0015) _themeChanged();
    }

    public void Dispose()
    {
        if (_listening) RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }

    [DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
