using System;
using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows.Forms;
using ClipboardSync.Core;
using ClipboardSync.Platform;

namespace ClipboardSync.UI;

internal sealed class PairingForm : Form
{
    private readonly AppController _app;
    private readonly bool _english;
    private readonly Timer _timer = new() { Interval = 2_000 };
    private readonly FlowLayoutPanel _controls = new() { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
    private readonly PictureBox _qr = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.White };
    private readonly Label _message = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly ListView _devices = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
        HideSelection = false, MultiSelect = false, HeaderStyle = ColumnHeaderStyle.Nonclickable };
    private readonly TableLayoutPanel _layout = new() { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(14) };
    private readonly Button _invite, _export, _allow, _deny, _revoke;
    private DeviceBinding? _candidate;
    private DateTime _expires, _requestEnd;
    private bool _busy;
    private string _roster = "";

    private string T(string zh, string en) => _english ? en : zh;

    internal PairingForm(AppController app, string language)
    {
        _app = app;
        _english = language == "en";
        Text = T("ClipboardSync · 配对设备", "ClipboardSync · Pair devices");
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        Font = SystemFonts.MessageBoxFont;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(500, 560);
        MinimumSize = new Size(440, 450);
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = false;
        _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _layout.RowStyles.Add(new RowStyle(SizeType.Percent, 57));
        _layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        _layout.RowStyles.Add(new RowStyle(SizeType.Percent, 43));
        _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _layout.Controls.Add(_controls, 0, 0);
        _layout.Controls.Add(_qr, 0, 1);
        _layout.Controls.Add(_message, 0, 2);
        _layout.Controls.Add(_devices, 0, 3);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        _layout.Controls.Add(footer, 0, 4);
        Controls.Add(_layout);
        _devices.Columns.Add(T("设备", "Device"), 185);
        _devices.Columns.Add(T("状态", "Status"), 95);
        _devices.Columns.Add(T("识别码", "Identity"), 124);
        _devices.SelectedIndexChanged += (_, _) => Buttons();
        _invite = Add(_controls, T("添加手机", "Add phone"), Invite);
        _export = Add(_controls, T("导出电脑配对文件", "Export pairing file"), Export);
        Add(_controls, T("打开配对文件…", "Open pairing file…"), Join);
        _allow = Add(footer, T("允许", "Allow"), () => Decide("allow"));
        _deny = Add(footer, T("拒绝", "Deny"), () => Decide("deny"));
        _revoke = Add(footer, T("撤销授权", "Revoke"), () => Decide("revoke"));
        _message.Text = DeviceBinding.Active == null
            ? T("在已配对电脑导出配对文件，在本机打开，再到原电脑点允许。","Export a pairing file from a trusted PC or Mac, open it here and approve there.")
            : T("选择“添加手机”显示一次性二维码。请只批准识别码一致的电脑。","Add a phone to show a QR code. Only approve matching requests.");
        _timer.Tick += async (_, _) => await Run(RefreshRoster);
        Shown += async (_, _) => { Buttons(); _timer.Start(); await Run(RefreshRoster); };
        FormClosed += async (_, _) =>
        {
            _timer.Stop();
            _timer.Dispose();
            if (_qr.Image != null && DeviceBinding.Active is { } pair)
            {
                _qr.Image.Dispose();
                try { await pair.Call("/v1/pair/cancel", new JsonObject()); } catch { }
            }
        };
    }

    private Button Add(Control parent, string title, Func<Task> action)
    {
        var button = new Button { Text = title, AutoSize = true, Padding = new Padding(5, 3, 5, 3) };
        button.Click += async (_, _) => await Run(action);
        parent.Controls.Add(button);
        return button;
    }

    private async Task Run(Func<Task> action)
    {
        if (_busy || IsDisposed) return;
        _busy = true;
        try { await action(); }
        catch (Exception) { if (!IsDisposed) _message.Text = T("无法完成操作，请检查 Hub 连接或重新配对。", "Check the Hub connection or pair again."); }
        finally { _busy = false; if (!IsDisposed) Buttons(); }
    }

    private JsonObject? Selected => _devices.SelectedItems.Count == 1 ? _devices.SelectedItems[0].Tag as JsonObject : null;

    private void Buttons()
    {
        _invite.Enabled = _export.Enabled = DeviceBinding.Active != null;
        var row = Selected;
        _allow.Enabled = _deny.Enabled = row?.GetStringOrNull("requestId") != null;
        _revoke.Enabled = row != null && !_allow.Enabled && row.GetStringOrNull("deviceId") != DeviceBinding.Active?.DeviceId;
    }

    private async Task Invite()
    {
        var pair = DeviceBinding.Active!;
        var result = await pair.Call("/v1/pair/invite", new JsonObject());
        if (IsDisposed) { await pair.Call("/v1/pair/cancel", new JsonObject()); return; }
        using var stream = new MemoryStream(Convert.FromBase64String(result.GetStringOrNull("qr")!));
        using var image = Image.FromStream(stream);
        _qr.Image?.Dispose();
        _qr.Image = new Bitmap(image);
        _expires = DateTime.UtcNow.AddSeconds(120);
        _message.Text = T("请在手机端扫码。仅限一次，2 分钟内有效，请勿转发。","Scan in the mobile app within two minutes. Single use. Keep private.");
    }

    private Task Export()
    {
        using var panel = new SaveFileDialog { Filter = "ClipboardSync|*.clipboardsync", FileName = "ClipboardSync.clipboardsync" };
        if (panel.ShowDialog(this) == DialogResult.OK) DeviceBinding.Active!.Save(panel.FileName);
        return Task.CompletedTask;
    }

    private async Task Join()
    {
        using var panel = new OpenFileDialog { Filter = "ClipboardSync|*.clipboardsync" };
        if (panel.ShowDialog(this) != DialogResult.OK) return;
        var candidate = _app.Candidate(panel.FileName);
        var result = await candidate.Call("/v1/pair/request", candidate.Identity());
        if (IsDisposed) return;
        _candidate = candidate;
        _requestEnd = DateTime.UtcNow.AddMinutes(5);
        _message.Text = T("请在原电脑核对并允许 · ", "Approve on the original computer · ") + result.GetStringOrNull("code");
        await RefreshRoster();
    }

    private async Task Decide(string action)
    {
        var row = Selected;
        if (row == null) return;
        bool revoke = action == "revoke";
        if (revoke && MessageBox.Show(this, T("撤销此设备的访问权限？", "Revoke device access?"),
            Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        var body = new JsonObject();
        body.Set("action", JsonValue.FromString(action));
        string key = revoke ? "deviceId" : "requestId";
        body.Set(key, JsonValue.FromString(row.GetStringOrNull(key)));
        await DeviceBinding.Active!.Call("/v1/pair/" + (revoke ? "revoke" : "decide"), body);
        await RefreshRoster();
    }

    private async Task RefreshRoster()
    {
        if (_candidate is { } candidate)
        {
            if (DateTime.UtcNow >= _requestEnd)
            {
                _candidate = null;
                _message.Text = T("申请已过期，请重新打开配对文件。","Request expired. Reopen the pairing file.");
                return;
            }
            try { await candidate.Call("/health"); }
            catch (HttpRequestException) { return; }
            if (IsDisposed) return;
            _candidate = null;
            await _app.JoinAsync(candidate);
            _message.Text = T("配对成功","Paired");
        }
        if (DeviceBinding.Active is not { } pair || IsDisposed) return;
        var list = await pair.Call("/v1/pair/list");
        if (IsDisposed) return;
        string snapshot = JsonLite.SerializeObject(list);
        if (_qr.Image != null && (DateTime.UtcNow >= _expires || _roster != snapshot))
        {
            _qr.Image.Dispose();
            _qr.Image = null;
            _message.Text = T("请查看下方设备列表。如需添加手机，请重新生成二维码。","Check the device list. Generate a new QR to add another phone.");
        }
        if (snapshot == _roster) return;
        _roster = snapshot;
        _devices.Items.Clear();
        foreach (string section in new[] { "pending", "devices" })
        foreach (var item in list.GetArrayOrNull(section) ?? Array.Empty<JsonValue>())
        {
            var record = item.AsObject();
            string id = record.GetStringOrNull("deviceId") ?? "";
            string state = section == "pending" ? T("待确认","Pending") : id == pair.DeviceId ? T("本机","This PC") : T("已配对","Paired");
            _devices.Items.Add(new ListViewItem(new[] { record.GetStringOrNull("deviceName") ?? "", state,
                record.GetStringOrNull("code") ?? id.Substring(Math.Max(0, id.Length - 6)) }) { Tag = record });
        }
    }
}
