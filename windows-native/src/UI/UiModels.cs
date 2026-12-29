using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using ClipboardSync.Core;
using ClipboardSync.Platform;

namespace ClipboardSync.UI;

internal sealed record StartupOptions(string Directory, bool IsDefault)
{
    public static StartupOptions Parse(string[] args, string? environmentDirectory, string defaultDirectory)
    {
        string? directory = environmentDirectory;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] != "--config") continue;
            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("--config");
            directory = args[i];
        }
        string Normalize(string path)
        {
            string fullPath = Path.GetFullPath(path);
            return fullPath.Length == Path.GetPathRoot(fullPath).Length ? fullPath : fullPath.TrimEnd('\\', '/');
        }
        string defaultPath = Normalize(defaultDirectory);
        string resolved = string.IsNullOrWhiteSpace(directory) ? defaultPath : Normalize(directory!);
        return new StartupOptions(resolved, string.Equals(resolved, defaultPath, StringComparison.OrdinalIgnoreCase));
    }

    public (string Mutex, string ActivateEvent) InstanceNames()
    {
        string suffix = IsDefault ? "" : "." + Hashing.Sha256Hex(Hashing.EncodeUtf8(Directory.ToUpperInvariant()));
        return (SingleInstanceGuard.DefaultMutexName + suffix, SingleInstanceGuard.DefaultActivateEventName + suffix);
    }
}

internal static class PopupLayout
{
    public static bool ShouldDismiss(long openMs, bool hovering, bool mouseDown) =>
        !hovering && (mouseDown || openMs >= 3_000);

    public static Point Position(Rectangle workArea, Size size, int margin)
    {
        return new Point(
            Math.Max(workArea.Left + margin, workArea.Right - size.Width - margin),
            Math.Max(workArea.Top + margin, workArea.Bottom - size.Height - margin));
    }
}

internal sealed class FormEdits
{
    private long _edit;
    private long _save;
    private bool _dirty;

    public bool CanRender(bool focused) => !_dirty && !focused;
    public void Edited() { _dirty = true; _edit++; }
    public (long Edit, long Save) BeginSave()
    {
        _dirty = true;
        return (_edit, ++_save);
    }
    public bool Complete((long Edit, long Save) version, bool saved)
    {
        if (version != (_edit, _save)) return false;
        _dirty = !saved;
        return true;
    }
}

internal sealed class HiddenWindowLifetime : IDisposable
{
    public const int IdleMs = 120_000;
    private readonly ITimerScheduler _scheduler;
    private ITimerHandle? _timer;
    private long _generation;

    public HiddenWindowLifetime(ITimerScheduler scheduler) => _scheduler = scheduler;

    public void Hidden(Action destroy)
    {
        Cancel();
        long generation = _generation;
        _timer = _scheduler.ScheduleOnce(IdleMs, () =>
        {
            if (generation != _generation) return;
            Cancel();
            destroy();
        });
    }

    public void Cancel()
    {
        _generation++;
        _timer?.Cancel();
        _timer = null;
    }

    public void Dispose() => Cancel();
}

internal sealed record DeviceRow(string Key, string Label, GroupCheckState Send, GroupCheckState Receive)
{
    private static string LabelFor(DeviceGroup group, string language)
    {
        if (group.Ip != null) return group.Ip;
        if (group.Key.StartsWith("mobile-", StringComparison.Ordinal) && group.Key.Length == 43)
            return (group.Devices[0].DeviceName ?? "Mobile") + " · " + group.Key.Substring(7, 4);
        return I18n.T(language, "devices.unknownIp");
    }

    public static DeviceRow[] Build(IReadOnlyList<Device> devices, ClientSettings settings) =>
        DeviceGroup.PeerGroups(devices, settings.DeviceId).Select(group => new DeviceRow(
            group.Key, LabelFor(group, settings.Language),
            group.GetState(RuleColumn.Send, settings), group.GetState(RuleColumn.Receive, settings))).ToArray();
}

internal static class StatusText
{
    public static string Label(ClientStatus status, string language) => I18n.T(language, status.State switch
    {
        "connected" => "status.connected",
        "disconnected" => "status.disconnected",
        "invalid-hub-url" => "status.invalidHubUrl",
        "duplicate-device" => "status.duplicateDevice",
        "connection-error" => "status.connectionError",
        "clipboard-error" => "status.clipboardError",
        "hub-error" => "status.hubError",
        "config-error" => "status.configError",
        _ => "status.starting"
    });

    public static string Join(string label, string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? label : label.Length == 0 ? detail! : label + " · " + detail;
}

internal enum TrayAction { None, Separator, Settings, History, PauseSend, PauseReceive, AutoLaunch, Language, Quit }

internal sealed record TrayEntry(
    TrayAction Action, string Text = "", bool Checked = false, string? Value = null,
    IReadOnlyList<TrayEntry>? Children = null);

internal static class TrayMenuModel
{
    public static IEnumerable<TrayEntry> Build(ClientSettings settings, ClientStatus status)
    {
        string T(string key) => I18n.T(settings.Language, key);
        yield return new(TrayAction.None, T("menu.statusPrefix") + StatusText.Label(status, settings.Language));
        if (!string.IsNullOrWhiteSpace(status.Message)) yield return new(TrayAction.None, status.Message!);
        yield return new(TrayAction.Settings, T("menu.deviceSettings"));
        yield return new(TrayAction.History, T("history.section"));
        yield return new(TrayAction.Separator);
        yield return new(TrayAction.PauseSend, T("settings.pauseSend"), settings.PauseSend);
        yield return new(TrayAction.PauseReceive, T("settings.pauseReceive"), settings.PauseReceive);
        yield return new(TrayAction.AutoLaunch, T("settings.autoLaunch"), settings.AutoLaunch);
        yield return new(TrayAction.Language, T("menu.language"), Children: I18n.SupportedLanguages
            .Select(item => new TrayEntry(TrayAction.Language, item.Label, item.Code == I18n.NormalizeLanguage(settings.Language), item.Code))
            .ToArray());
        yield return new(TrayAction.Separator);
        yield return new(TrayAction.Quit, T("action.quit"));
    }

    public static string DisplayLabel(string text) => I18n.MenuSafeLabel(text, escapeMnemonic: true);
}
