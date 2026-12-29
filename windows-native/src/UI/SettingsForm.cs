using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using ClipboardSync.Core;
using ClipboardSync.Platform;

namespace ClipboardSync.UI;

/// <summary>
/// The tray popup, laid out like the Electron <c>ui.html</c>: title and status with two icon
/// buttons, the options strip, the collapsible connection and ignore sections, the device
/// table filling the rest, and the quit button. The middle part scrolls when it does not fit.
/// </summary>
internal sealed class SettingsForm : DpiForm
{
    private readonly AppController _app;
    private readonly ToolTip _tips = new() { ShowAlways = true };
    private readonly TextLabel _title = new() { FontKind = UiFont.Title };
    private readonly TextLabel _status = new() { FontKind = UiFont.Small, ColorOf = p => p.Muted };
    private readonly FlatButton _history = new(ButtonKind.Icon, IconKind.History), _refresh = new(ButtonKind.Icon, IconKind.Refresh);
    private readonly ScrollHost _body = new();
    private readonly Card _options = new(CardKind.Soft);
    private readonly CheckField _pauseSend = Option(), _pauseReceive = Option(), _autoLaunch = Option();
    private readonly Card _connection = new(CardKind.Section), _ignore = new(CardKind.Section);
    private readonly DisclosureHeader _connectionHeader = new(), _ignoreHeader = new();
    private readonly TextLabel _serverLabel = FieldLabel(), _recentLabel = FieldLabel(), _rulesLabel = FieldLabel();
    private readonly InputBox _server = new(), _rules = new(multiline: true);
    private readonly CheckField _ignoreUnknown = new() { FontKind = UiFont.Small, Gap = 9, LeadMargin = 4 };
    private readonly TextLabel _noSources = new() { FontKind = UiFont.Tiny, ColorOf = p => p.Muted };
    private readonly List<SourceRow> _sourceRows = new();
    private readonly FlatButton _pairing = new(), _saveConnection = new(), _saveIgnore = new();
    private readonly DeviceTable _devices = new();
    private readonly FlatButton _quit = new() { FontKind = UiFont.BodySemibold };
    private readonly FormEdits _connectionEdits = new(), _ignoreEdits = new();
    private IReadOnlyList<SourceSuggestion>? _sources;
    private DeviceRow[] _rows = Array.Empty<DeviceRow>();
    private string _language = "";
    private readonly Stopwatch _sinceOpen = new();
    private readonly Timer _dismissCheck = new() { Interval = 200 };
    private bool _rendering, _arranging, _ready, _opening;
    private string? _saveError;

    public SettingsForm(AppController app)
    {
        _app = app;
        Text = "Clipboard Sync";
        ShowInTaskbar = false;
        TopMost = true;
        FormBorderStyle = FormBorderStyle.None;
        KeyPreview = true;

        _options.Controls.AddRange(new Control[] { _pauseSend, _pauseReceive, _autoLaunch });
        _connection.Controls.AddRange(new Control[] { _connectionHeader, _serverLabel, _server, _pairing, _saveConnection });
        _ignore.Controls.AddRange(new Control[] { _ignoreHeader, _ignoreUnknown, _recentLabel, _noSources, _rulesLabel, _rules, _saveIgnore });
        _body.Controls.AddRange(new Control[] { _options, _connection, _ignore, _devices });
        Controls.AddRange(new Control[] { _title, _status, _history, _refresh, _body, _quit });
        int tab = 0;
        foreach (var control in new Control[] { _history, _refresh, _body, _quit }) control.TabIndex = tab++;
        tab = 0;
        foreach (var control in new Control[] { _options, _connection, _ignore, _devices }) control.TabIndex = tab++;
        tab = 0;
        foreach (var control in new Control[] { _connectionHeader, _server, _pairing, _saveConnection }) control.TabIndex = tab++;
        tab = 0;
        foreach (var control in new Control[] { _ignoreHeader, _ignoreUnknown, _rules, _saveIgnore }) control.TabIndex = tab++;
        _rules.Box.ScrollBars = ScrollBars.None;
        _status.AccessibleRole = AccessibleRole.StatusBar;

        _history.Click += (_, _) => _app.ShowHistory();
        _refresh.Click += async (_, _) => await _app.RefreshAsync();
        _quit.Click += (_, _) => _app.ExitThread();
        _pauseSend.Toggled += async value => { if (!_rendering) await _app.UpdateAsync(new() { PauseSend = value }); };
        _pauseReceive.Toggled += async value => { if (!_rendering) await _app.UpdateAsync(new() { PauseReceive = value }); };
        _autoLaunch.Toggled += async value => { if (!_rendering) await _app.UpdateAsync(new() { AutoLaunch = value }); };
        _server.Box.TextChanged += (_, _) => { if (!_rendering) _connectionEdits.Edited(); };

        _rules.Box.TextChanged += (_, _) => { if (!_rendering) _ignoreEdits.Edited(); };
        _ignoreUnknown.Toggled += _ => { if (!_rendering) _ignoreEdits.Edited(); };
        _server.Box.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SaveAsync(connection: true); } };

        _pairing.Click += (_, _) => { using var window = new PairingForm(_app, _language); window.ShowDialog(this); Arrange(); };
        _saveConnection.Click += async (_, _) => await SaveAsync(connection: true);
        _saveIgnore.Click += async (_, _) => await SaveAsync(connection: false);
        _connectionHeader.Toggled += Arrange;
        _ignoreHeader.Toggled += Arrange;
        _devices.Toggle += async (row, column) =>
            await _app.UpdateRuleAsync(row.Key, column, (column == RuleColumn.Send ? row.Send : row.Receive) != GroupCheckState.On);
        _body.Scrolled += Arrange;
        foreach (var input in new[] { _server, _rules })
            input.Box.GotFocus += (_, _) => _body.ScrollIntoView(input);
        Activated += (_, _) => _dismissCheck.Stop();
        VisibleChanged += (_, _) => { if (!Visible) _dismissCheck.Stop(); };
        Deactivate += (_, _) => DismissAfterBlur();
        _dismissCheck.Tick += (_, _) => DismissAfterBlur();
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        };
        _ready = true;
    }

    private static CheckField Option() => new() { FontKind = UiFont.Body, Gap = 8, LeadMargin = 4 };
    private static TextLabel FieldLabel() => new() { FontKind = UiFont.Small, ColorOf = p => p.Label };
    private string T(string key) => I18n.T(_language, key);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) { e.Handled = true; Hide(); }
    }

    public void ShowNearTray()
    {
        _dismissCheck.Stop();
        PutOnScreen(Screen.PrimaryScreen, new Size(460, 760), popup: true);
        _sinceOpen.Restart();
        _opening = true;
        try { ShowAndActivate(); }
        finally { _opening = false; }
    }

    private void DismissAfterBlur()
    {
        if (!Visible || !Enabled)
        {
            _dismissCheck.Stop();
            return;
        }
        // Opening the tray popup can transfer activation twice. Allow time
        // to reach it and keep it open while the pointer is over the panel.
        if (_opening || !PopupLayout.ShouldDismiss(_sinceOpen.ElapsedMilliseconds,
                Bounds.Contains(Cursor.Position), MouseButtons != MouseButtons.None))
        {
            _dismissCheck.Start();
            return;
        }
        Hide();
    }

    public void Render(ClientSettings settings, ClientStatus status, IReadOnlyList<Device> devices, IReadOnlyList<SourceSuggestion> sources)
    {
        _rendering = true;
        try
        {
            bool languageChanged = _language != settings.Language;
            _language = settings.Language;
            if (languageChanged) Translate();
            _pauseSend.Checked = settings.PauseSend;
            _pauseReceive.Checked = settings.PauseReceive;
            _autoLaunch.Checked = settings.AutoLaunch;
            if (_connectionEdits.CanRender(_server.Box.Focused)) LoadConnection(settings);
            _server.Box.ReadOnly = DeviceBinding.Active != null;
            if (_ignoreEdits.CanRender(_rules.Box.Focused || _ignoreUnknown.Focused)) LoadIgnore(settings);
            if (settings.HubUrl.Length == 0) _connectionHeader.Expanded = true;
            if (languageChanged || !ReferenceEquals(_sources, sources)) LoadSources(sources);
            var rows = DeviceRow.Build(devices, settings);
            if (languageChanged || !_rows.SequenceEqual(rows)) _devices.SetRows(_rows = rows);
            ShowStatus(status);
        }
        finally { _rendering = false; }
        Arrange();
    }

    private void Translate()
    {
        _title.Text = AccessibleName = T("app.sharedClipboard");
        _pauseSend.Text = T("settings.pauseSend");
        _pauseReceive.Text = T("settings.pauseReceive");
        _autoLaunch.Text = T("settings.autoLaunch");
        _connectionHeader.Text = T("connection.section");
        _ignoreHeader.Text = T("ignore.section");
        _server.Box.AccessibleName = _serverLabel.Text = T("connection.server");
        _pairing.Text = _language == "en" ? "Pair devices" : "配对设备";
        _ignoreUnknown.Text = T("ignore.unknownSource");
        _recentLabel.Text = T("ignore.recentSources");
        _noSources.Text = T("ignore.noRecentSources");
        _rules.Box.AccessibleName = _rulesLabel.Text = T("ignore.rules");
        _rules.Box.Cue = T("ignore.rulesPlaceholder");
        _saveConnection.Text = _saveIgnore.Text = T("action.save");
        _saveConnection.AccessibleName = T("connection.section") + " " + T("action.save");
        _saveIgnore.AccessibleName = T("ignore.section") + " " + T("action.save");
        _devices.SendHeader = T("devices.send");
        _devices.ReceiveHeader = T("devices.receive");
        _devices.SendMixed = T("devices.sendMixed");
        _devices.ReceiveMixed = T("devices.receiveMixed");
        _devices.EmptyText = T("devices.noOtherDevices");
        _devices.AccessibleName = T("menu.deviceSettings");
        _devices.Invalidate();
        _quit.Text = T("action.quit");
        _tips.SetToolTip(_history, _history.AccessibleName = T("action.history"));
        _tips.SetToolTip(_refresh, _refresh.AccessibleName = T("action.refresh"));
    }

    private void LoadConnection(ClientSettings settings)
    {
        _server.Box.Text = settings.HubUrl;
    }

    private void LoadIgnore(ClientSettings settings)
    {
        _ignoreUnknown.Checked = settings.IgnoreUnknownSource;
        _rules.Box.Text = string.Join(Environment.NewLine, settings.IgnoredSourcePatterns);
    }

    private void ShowStatus(ClientStatus status)
    {
        string label = StatusText.Join(StatusText.Label(status, _language), status.Message);
        _status.Text = _saveError == null ? label : StatusText.Join(T("connection.saveFailed"), _saveError);
        _status.AccessibleName = _status.Text;
        _tips.SetToolTip(_status, _status.Text);
    }

    private async Task SaveAsync(bool connection)
    {
        if (connection && DeviceBinding.Active != null) return;
        var edits = connection ? _connectionEdits : _ignoreEdits;
        var version = edits.BeginSave();
        var patch = connection
            ? new SettingsPatch { HubUrl = _server.Box.Text.Trim() }
            : new SettingsPatch { IgnoreUnknownSource = _ignoreUnknown.Checked,
                IgnoredSourcePatterns = SourceIgnorePolicy.NormalizeIgnoredSourcePatterns(_rules.Box.Text) };

        var result = await _app.UpdateAsync(patch);
        if (IsDisposed || !edits.Complete(version, result.SettingsSaved)) return;
        _saveError = result.SettingsSaved ? null : result.Status.Message ?? "";
        _rendering = true;
        try
        {
            if (result.SettingsSaved)
            {
                if (connection) LoadConnection(result.Settings);
                else LoadIgnore(result.Settings);
            }
            ShowStatus(_app.CurrentStatus);
        }
        finally { _rendering = false; }
        Arrange();
    }

    private void LoadSources(IReadOnlyList<SourceSuggestion> sources)
    {
        _sources = sources;
        foreach (var row in _sourceRows) row.Dispose();
        _sourceRows.Clear();
        foreach (var source in sources)
        {
            var row = new SourceRow(
                source.Unknown ? T("ignore.unknownSourceLabel") : source.Label ?? source.Pattern ?? "",
                source.Unknown ? T("ignore.unknownSourceDetail") : source.Detail ?? source.Pattern ?? "",
                T(source.Unknown ? "action.ignore" : "action.add"),
                source.Unknown || !string.IsNullOrEmpty(source.Pattern));
            _tips.SetToolTip(row, row.Label + Environment.NewLine + row.Detail);
            row.Button.Click += async (_, _) =>
            {
                if (source.Unknown) _ignoreUnknown.Checked = true;
                else
                {
                    var patterns = SourceIgnorePolicy.NormalizeIgnoredSourcePatterns(_rules.Box.Text);
                    if (!patterns.Contains(source.Pattern!, StringComparer.OrdinalIgnoreCase)) patterns.Add(source.Pattern!);
                    _rules.Box.Text = string.Join(Environment.NewLine, patterns);
                }
                await SaveAsync(connection: false);
            };
            _sourceRows.Add(row);
            _ignore.Controls.Add(row);
        }
        // Keep the suggestions between the checkbox and the rules box in tab order.
        for (int i = 0; i < _sourceRows.Count; i++) _sourceRows[i].TabIndex = 2 + i;
        _rules.TabIndex = 2 + _sourceRows.Count;
        _saveIgnore.TabIndex = 3 + _sourceRows.Count;
        _noSources.Visible = sources.Count == 0;
    }

    protected override void OnUiScaleChanged()
    {
        if (!_ready) return;
        foreach (var input in new[] { _server, _rules }) input.ApplyTheme();
    }

    protected override void ApplyTheme()
    {
        foreach (var input in new[] { _server, _rules }) input.ApplyTheme();
        Arrange();
    }

    protected override void Arrange()
    {
        if (!_ready || _arranging) return;
        _arranging = true;
        SuspendLayout();
        try { ArrangeCore(); }
        finally { ResumeLayout(false); _arranging = false; }
        Invalidate(true);
    }

    private void ArrangeCore()
    {
        var fonts = Ui.Fonts;
        int width = ClientSize.Width, height = ClientSize.Height, pad = Px(18);

        // Top bar: title over status, icon buttons centered on the text block.
        int titleH = fonts[UiFont.Title].Height, statusH = fonts[UiFont.Small].Height;
        int topH = Math.Max(Px(28), titleH + Px(3) + statusH);
        int iconW = Px(32), iconH = Px(28), iconY = pad + (topH - iconH) / 2;
        Place(_refresh, width - pad - iconW, iconY, iconW, iconH);
        Place(_history, _refresh.Left - Px(8) - iconW, iconY, iconW, iconH);
        int textW = _history.Left - Px(10) - pad;
        Place(_title, pad, pad, textW, titleH);
        Place(_status, pad, pad + titleH + Px(3), Math.Min(Px(300), textW), statusH);

        // Footer.
        int quitW = _quit.PreferredWidth(12), quitH = Px(30);
        Place(_quit, width - pad - quitW, height - pad - quitH, quitW, quitH);

        // Scrolling middle: spans the shell's inner width so its thin bar sits in the right padding.
        int bodyTop = pad + topH, bodyBottom = _quit.Top - Px(12);
        Place(_body, 1, bodyTop, width - 2, bodyBottom - bodyTop);
        int x = pad - 1, w = width - 2 * pad, offset = _body.Offset;
        int y = Px(14);

        // Options strip (wraps like a flex row when the labels are long).
        int optionLine = Px(21), optionPadY = Px(8), optionPadX = Px(10);
        var options = new[] { _pauseSend, _pauseReceive, _autoLaunch };
        int ox = optionPadX + 1, oy = optionPadY + 1, lines = 1;
        foreach (var option in options)
        {
            int ow = Math.Min(option.PreferredWidth(), w - 2 * optionPadX - 2);
            if (ox > optionPadX + 1 && ox + ow > w - optionPadX - 1) { ox = optionPadX + 1; oy += optionLine + Px(6); lines++; }
            Place(option, ox, oy - Px(1), ow, optionLine + Px(2));
            ox += ow + Px(10);
        }
        int optionsH = 2 + 2 * optionPadY + lines * optionLine + (lines - 1) * Px(6) - Px(2);
        Place(_options, x, y - offset, w, optionsH);
        y += optionsH + Px(12) + Px(14);

        // Shared grid metrics for both sections.
        int headerH = Px(32), gridPadX = Px(12), labelW = Px(72), fieldX = 1 + gridPadX + labelW + Px(8);
        int fieldW = w - fieldX - 1 - gridPadX, inputH = Px(28), gap = Px(6), saveH = Px(28);

        // Connection section.
        bool connectionOpen = _connectionHeader.Expanded;
        int cy = 1 + headerH + 1 + Px(8);
        Place(_connectionHeader, 1, 1, w - 2, headerH);
        cy += PlaceField(_serverLabel, _server, cy, inputH) + gap;
        Place(_pairing, gridPadX, cy, _pairing.PreferredWidth(12), saveH);
        int saveW = _saveConnection.PreferredWidth(12);
        Place(_saveConnection, w - 1 - gridPadX - saveW, cy, saveW, saveH);
        cy += saveH + Px(10) + 1;
        int connectionH = connectionOpen ? cy : 1 + headerH + 1;
        _connection.DividerY = connectionOpen ? 1 + headerH : -1;
        foreach (Control child in new Control[] { _serverLabel, _server, _pairing, _saveConnection }) child.Visible = connectionOpen;
        _saveConnection.Visible = connectionOpen && DeviceBinding.Active == null;
        Place(_connection, x, y - offset, w, connectionH);
        y += connectionH + Px(14);

        // Ignore section.
        bool ignoreOpen = _ignoreHeader.Expanded;
        int iy = 1 + headerH + 1 + Px(8);
        Place(_ignoreHeader, 1, 1, w - 2, headerH);
        int wideH = Px(21);
        Place(_ignoreUnknown, 1 + gridPadX, iy, Math.Min(_ignoreUnknown.PreferredWidth(), w - 2 - 2 * gridPadX), wideH);
        iy += wideH + gap;
        int recentLine = (int)Math.Round(Ui.F(12) * 1.8f);
        int recentLabelH = FitLabel(_recentLabel, 1 + gridPadX, iy, recentLine, center: false);
        int ry = iy;
        if (_sourceRows.Count == 0)
        {
            Place(_noSources, fieldX, ry, fieldW, recentLine);
            ry += recentLine;
        }
        else
        {
            int rowH = Math.Max(Px(30), fonts[UiFont.SmallBold].Height + fonts[UiFont.Tiny].Height + Px(8));
            for (int i = 0; i < _sourceRows.Count; i++)
            {
                if (i > 0) ry += Px(4);
                Place(_sourceRows[i], fieldX, ry, fieldW, rowH);
                ry += rowH;
            }
        }
        iy = Math.Max(ry, iy + recentLabelH) + gap;
        iy += PlaceField(_rulesLabel, _rules, iy, Px(52)) + gap;
        saveW = _saveIgnore.PreferredWidth(12);
        Place(_saveIgnore, w - 1 - gridPadX - saveW, iy, saveW, saveH);
        iy += saveH + Px(10) + 1;
        int ignoreH = ignoreOpen ? iy : 1 + headerH + 1;
        _ignore.DividerY = ignoreOpen ? 1 + headerH : -1;
        foreach (Control child in _ignore.Controls) if (child != _ignoreHeader) child.Visible = ignoreOpen && (child != _noSources || _sourceRows.Count == 0);
        Place(_ignore, x, y - offset, w, ignoreH);
        y += ignoreH + Px(14);

        // Device table fills what is left, never shorter than 120 px.
        int tableH = Math.Max(Px(120), _body.Height - y);
        _body.SetContentHeight(y + tableH);
        if (offset != _body.Offset)
        {
            // Content shrank (a section closed): re-run with the clamped offset.
            ArrangeCore();
            return;
        }
        Place(_devices, x, y - offset, w, tableH);
    }

    /// <summary>Places a label/input grid row and returns the row height.</summary>
    private int PlaceField(TextLabel label, InputBox input, int y, int h)
    {
        int gridPadX = Px(12), labelW = Px(72), fieldX = 1 + gridPadX + labelW + Px(8);
        int w = ClientSize.Width - 2 * Px(18);
        int fieldW = w - fieldX - 1 - gridPadX;
        int rowH = FitLabel(label, 1 + gridPadX, y, h, center: true);
        int ring = input.RingMargin, inputY = y + (rowH - h) / 2;
        Place(input, fieldX - ring, inputY - ring, fieldW + 2 * ring, h + 2 * ring);
        return rowH;
    }

    /// <summary>
    /// Like the CSS grid's 72 px label column: a label may run into the 8 px gap on one
    /// line and only wraps when it is longer than that.
    /// </summary>
    private int FitLabel(TextLabel label, int x, int y, int h, bool center)
    {
        var font = Ui.Fonts[UiFont.Small];
        int room = Px(72 + 8) - 1;
        bool wraps = Draw.Measure(label.Text, font).Width > room;
        int labelH = h;
        if (wraps)
        {
            const TextFormatFlags wrap = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding;
            labelH = Math.Max(h, Draw.Measure(label.Text, font, Px(72), wrap).Height);
            label.Flags = wrap | (center ? TextFormatFlags.VerticalCenter : 0);
        }
        else label.Flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter;
        // Top-aligned wrapped text starts where the first 1.8 line-height line would.
        int lead = wraps && !center ? Math.Max(0, (h - font.Height) / 2) : 0;
        Place(label, x, y + lead, wraps ? Px(72) : room, labelH);
        return labelH + lead;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _dismissCheck.Dispose();
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }
}
