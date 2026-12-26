using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using ClipboardSync.Core;

namespace ClipboardSync.UI;

/// <summary>
/// The history ("main") window, laid out like the Electron <c>history.html</c>: title and
/// status on the left, the always-on-top chip, the clear button and refresh on the right,
/// and the history list filling the rest of the shell.
/// </summary>
internal sealed class HistoryForm : DpiForm
{
    // Previews are cut by pixel width when painted, so wide windows show more of each entry.
    private const int PreviewChars = 400;
    private readonly AppController _app;
    private readonly ToolTip _tips = new() { ShowAlways = true };
    private readonly TextLabel _title = new() { FontKind = UiFont.Title };
    private readonly TextLabel _status = new() { FontKind = UiFont.Small, ColorOf = p => p.Muted };
    private readonly CheckField _pin = new() { Chip = true, BoxSize = 14, Gap = 5, FontKind = UiFont.SmallSemibold };
    private readonly FlatButton _clear = new() { FontKind = UiFont.SmallBold };
    private readonly FlatButton _refresh = new(ButtonKind.Icon, IconKind.Refresh);
    private readonly FlatButton _more = new() { Text = "…", FontKind = UiFont.SmallBold };
    private readonly ContextMenuStrip _actions = new() { ShowImageMargin = false };
    private readonly ToolStripMenuItem _deleteShared = new();
    private readonly HistoryList _list = new();
    private ClientSettings _settings = new();
    private bool _rendering, _placed, _ready;
    private long _renderedRevision = -1;
    private string _renderedLanguage = "";
    private string _statusKey = "history.latest";
    private long _action;

    public HistoryForm(AppController app)
    {
        _app = app;
        Text = "Clipboard Sync";
        if (AppIcon.Load() is Icon icon) Icon = icon;
        Controls.AddRange(new Control[] { _title, _status, _pin, _clear, _refresh, _more, _list });
        int tab = 0;
        foreach (var control in new Control[] { _list, _pin, _clear, _refresh, _more }) control.TabIndex = tab++;
        _status.AccessibleRole = AccessibleRole.StatusBar;
        _clear.Click += (_, _) =>
        {
            if (!Confirm("history.confirmDevice", "history.clearDevice", MessageBoxIcon.Question)) return;
            ++_action;
            ShowStatus(_app.ClearDeviceHistory() ? "history.localCleared" : "history.clearFailed");
        };
        _actions.Items.Add(_deleteShared);
        _more.Click += (_, _) => _actions.Show(_more, new Point(_more.Width, _more.Height), ToolStripDropDownDirection.BelowLeft);
        _deleteShared.Click += async (_, _) =>
        {
            if (!Confirm("history.confirmGlobal", "history.clearGlobal", MessageBoxIcon.Warning)) return;
            long action = ++_action;
            _deleteShared.Enabled = false;
            bool cleared = await _app.DeleteSharedHistoryAsync();
            if (!IsDisposed) _deleteShared.Enabled = true;
            if (!IsDisposed && action == _action) ShowStatus(cleared ? "history.cleared" : "history.clearFailed");
        };
        _refresh.Click += async (_, _) =>
        {
            ShowStatus("history.latest");
            await _app.RefreshAsync();
        };
        _pin.Toggled += async value =>
        {
            if (!_rendering) await _app.UpdateAsync(new SettingsPatch { HistoryAlwaysOnTop = value });
        };
        _list.Activated += async id =>
        {
            long action = ++_action;
            string result = await _app.ApplyHistoryAsync(id);
            if (!IsDisposed && action == _action) ShowStatus(result);
        };
        Deactivate += (_, _) => _app.HistoryBlurred();
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        };
        _ready = true;
    }

    private string T(string key) => I18n.T(_settings.Language, key);

    private bool Confirm(string message, string title, MessageBoxIcon icon)
    {
        var target = _settings;
        return MessageBox.Show(this, T(message), T(title), MessageBoxButtons.OKCancel, icon,
            MessageBoxDefaultButton.Button2) == DialogResult.OK && !IsDisposed &&
            target.HubUrl == _settings.HubUrl && target.DeviceId == _settings.DeviceId;
    }

    public void ShowWindow()
    {
        if (!_placed)
        {
            PutOnScreen(Screen.FromPoint(Cursor.Position), new Size(720, 640), popup: false);
            _placed = true;
        }
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        _list.Focus();
    }

    public void Render(ClientSettings settings, long revision, IReadOnlyList<ClipboardEvent> events)
    {
        _settings = settings;
        _rendering = true;
        try
        {
            _title.Text = T("app.mainWindow");
            _pin.Text = T("settings.alwaysOnTop");
            _clear.Text = T("history.clear");
            _clear.Enabled = events.Count > 0;
            _deleteShared.Text = T("history.clearGlobal");
            _list.EmptyText = T("history.none");
            _list.AccessibleName = T("history.section");
            _tips.SetToolTip(_refresh, _refresh.AccessibleName = T("action.refresh"));
            _tips.SetToolTip(_clear, _clear.AccessibleName = T("history.clearDevice"));
            _tips.SetToolTip(_more, _more.AccessibleName = T("history.more"));
            TopMost = settings.HistoryAlwaysOnTop;
            _pin.Checked = settings.HistoryAlwaysOnTop;
            if (_renderedRevision != revision || _renderedLanguage != settings.Language)
            {
                _renderedRevision = revision;
                _renderedLanguage = settings.Language;
                var rows = events.Where(evt => !string.IsNullOrEmpty(evt.Id)).Select(evt =>
                    new HistoryRow(evt.Id!, evt.SourceIp ?? evt.SourceDeviceId ?? T("devices.unknownIp"),
                        ClipboardPreview.Format(evt, PreviewChars, evt.IsImage ? settings.Language : I18n.DefaultLanguage), evt.IsImage,
                        evt.IsImage ? _app.GetThumbnail(evt) : null)).ToArray();
                _list.SetRows(rows);
            }
            ShowStatus(_statusKey);
        }
        finally { _rendering = false; }
        Arrange();
    }

    private void ShowStatus(string key)
    {
        _statusKey = key;
        _status.Text = key == "history.latest"
            ? I18n.T(_settings.Language, key, new Dictionary<string, string?>
                { ["limit"] = _settings.HistoryDisplayLimit.ToString(CultureInfo.InvariantCulture) })
            : T(key);
        _status.AccessibleName = _status.Text;
        _tips.SetToolTip(_status, _status.Text);
    }

    protected override void ApplyTheme() => Arrange();

    protected override void OnUiScaleChanged()
    {
        MinimumSize = SizeFromClientSize(new Size(Px(420), Px(360)));
        if (_ready) _list.SetRows(_list.Rows);
    }

    protected override void Arrange()
    {
        if (!_ready) return;
        var fonts = Ui.Fonts;
        int width = ClientSize.Width, height = ClientSize.Height, pad = Px(18);
        int titleH = fonts[UiFont.Title].Height, statusH = fonts[UiFont.Small].Height;
        int topH = Math.Max(Px(30), titleH + Px(3) + statusH);

        int iconW = Px(32), iconH = Px(28), chipH = Px(30), gap = Px(8);
        Place(_more, width - pad - iconW, pad + (topH - iconH) / 2, iconW, iconH);
        Place(_refresh, _more.Left - gap - iconW, pad + (topH - iconH) / 2, iconW, iconH);
        int clearW = _clear.PreferredWidth(12);
        Place(_clear, _refresh.Left - gap - clearW, pad + (topH - chipH) / 2, clearW, chipH);
        int pinW = _pin.PreferredWidth();
        Place(_pin, _clear.Left - gap - pinW, pad + (topH - chipH) / 2, pinW, chipH);
        int textW = Math.Max(0, _pin.Left - Px(10) - pad);
        Place(_title, pad, pad, textW, titleH);
        Place(_status, pad, pad + titleH + Px(3), Math.Min(Px(300), textW), statusH);

        int listTop = pad + topH + Px(14);
        Place(_list, pad, listTop, width - 2 * pad, height - pad - listTop);
        Invalidate(true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tips.Dispose(); _actions.Dispose(); }
        base.Dispose(disposing);
    }
}
