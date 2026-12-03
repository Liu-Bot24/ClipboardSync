using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ClipboardSync.Core;

namespace ClipboardSync.UI;

/// <summary>
/// Tray icon with a native Win32 context menu, like the Electron client's <c>Menu</c>:
/// it follows the system menu look (light or dark) instead of a custom-drawn strip.
/// </summary>
internal sealed class TrayMenuController : IDisposable
{
    private readonly Icon _icon = LoadIcon();
    private readonly NotifyIcon _tray;
    private readonly ContextMenu _menu = new();
    private readonly Func<(ClientSettings Settings, ClientStatus Status)> _state;
    private readonly Action<TrayEntry> _onAction;

    public TrayMenuController(
        Func<(ClientSettings Settings, ClientStatus Status)> state,
        Action onLeftClick, Action<TrayEntry> onAction)
    {
        _state = state;
        _onAction = onAction;
        _menu.Popup += (_, _) => Rebuild();
        _tray = new NotifyIcon { Icon = _icon, Text = "Clipboard Sync", ContextMenu = _menu, Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) onLeftClick(); };
        ApplyTheme(ThemePalette.Read());
    }

    /// <summary>Switches native popup menus of this process between the light and dark system look.</summary>
    public void ApplyTheme(ThemePalette palette)
    {
        // uxtheme ordinals 135/136 (SetPreferredAppMode / FlushMenuThemes) exist from Windows 10 1903.
        if (Environment.OSVersion.Version.Build < 18362) return;
        try
        {
            SetPreferredAppMode(palette.HighContrast ? 0 : palette.Dark ? 2 : 3);
            FlushMenuThemes();
        }
        catch (EntryPointNotFoundException) { }
        catch (DllNotFoundException) { }
    }

    private void Rebuild()
    {
        foreach (MenuItem item in _menu.MenuItems) item.Dispose();
        _menu.MenuItems.Clear();
        var (settings, status) = _state();
        foreach (var entry in TrayMenuModel.Build(settings, status)) _menu.MenuItems.Add(CreateItem(entry));
    }

    private MenuItem CreateItem(TrayEntry entry)
    {
        if (entry.Action == TrayAction.Separator) return new MenuItem("-");
        var item = new MenuItem(TrayMenuModel.DisplayLabel(entry.Text))
        {
            Enabled = entry.Action != TrayAction.None,
            Checked = entry.Checked,
            RadioCheck = entry.Action == TrayAction.Language && entry.Value != null
        };
        if (entry.Children != null)
        {
            foreach (var child in entry.Children) item.MenuItems.Add(CreateItem(child));
        }
        else if (item.Enabled) item.Click += (_, _) => _onAction(entry);
        return item;
    }

    private static Icon LoadIcon()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ClipboardSync.TrayIcon.png")
            ?? throw new InvalidOperationException("ClipboardSync.TrayIcon.png");
        using var original = new Bitmap(stream);
        var size = SystemInformation.SmallIconSize;
        using var scaled = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.DrawImage(original, new Rectangle(Point.Empty, size));
        }
        IntPtr hIcon = scaled.GetHicon();
        try { return (Icon)Icon.FromHandle(hIcon).Clone(); }
        finally { DestroyIcon(hIcon); }
    }

    public void Dispose()
    {
        _tray.Visible = false;
        _tray.Dispose();
        _menu.Dispose();
        _icon.Dispose();
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("uxtheme.dll", EntryPoint = "#135")] private static extern int SetPreferredAppMode(int mode);
    [DllImport("uxtheme.dll", EntryPoint = "#136")] private static extern void FlushMenuThemes();
}
