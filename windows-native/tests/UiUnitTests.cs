using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ClipboardSync.Core;
using ClipboardSync.Platform;
using ClipboardSync.UI;

namespace ClipboardSync.Tests;

internal static class UiUnitTests
{
    public static void Register(TestRegistry r)
    {
        r.AddNative("Windows UI", "Tray preserves Windows menu order, checkmarks, languages and direct history entry", () =>
        {
            var settings = new ClientSettings { Language = "en-US", PauseReceive = true, AutoLaunch = false };
            var menu = TrayMenuModel.Build(settings, new ClientStatus("connected")).ToArray();
            AssertEx.SequenceEqual(new[] { TrayAction.None, TrayAction.Settings, TrayAction.History, TrayAction.Separator,
                TrayAction.PauseSend, TrayAction.PauseReceive, TrayAction.AutoLaunch, TrayAction.Language, TrayAction.Separator,
                TrayAction.Quit }, menu.Select(item => item.Action).ToArray());
            AssertEx.Equal("Status: Connected", menu[0].Text);
            AssertEx.False(menu[4].Checked);
            AssertEx.True(menu[5].Checked);
            AssertEx.False(menu[6].Checked);
            AssertEx.Null(menu[2].Children);
            var languages = menu[7].Children!;
            AssertEx.SequenceEqual(new[] { "简体中文", "English" }, languages.Select(item => item.Text).ToArray());
            AssertEx.False(languages[0].Checked);
            AssertEx.True(languages[1].Checked);
            var detailed = TrayMenuModel.Build(settings with { Language = "zh-CN" },
                new ClientStatus("connected", "设备 A&B")).ToArray();
            AssertEx.Equal("状态：已连接", detailed[0].Text);
            AssertEx.Equal("设备 A&B", detailed[1].Text);
        });

        r.AddNative("Windows UI", "Tray compacts whitespace and truncates before escaping ampersands", () =>
        {
            AssertEx.Equal("A && B &&&& C", TrayMenuModel.DisplayLabel(" \n A\t&\r B && C  "));
            AssertEx.Equal(new string('x', 94) + "&&…", TrayMenuModel.DisplayLabel(new string('x', 94) + "&tail"));
            AssertEx.Equal(new string('x', 96), TrayMenuModel.DisplayLabel(new string('x', 96)));
        });

        r.AddNative("Windows UI", "Device rows omit self, group by IP and represent mixed, on and off", () =>
        {
            var settings = new ClientSettings
            {
                DeviceId = "self", Language = "en",
                DeviceRules = new Dictionary<string, DeviceRule> { ["a"] = new(false, false) },
                DeviceRulesByIp = new Dictionary<string, DeviceRule> { ["192.0.2.3"] = new(true, false) }
            };
            var rows = DeviceRow.Build(new[]
            {
                new Device("self", Ip: "192.0.2.3"), new Device("a", Ip: "192.0.2.3"),
                new Device("b", Ip: "192.0.2.3"), new Device("no-address"),
                new Device("mobile-12345678-0000-0000-0000-123456789012", "iPhone")
            }, settings);
            AssertEx.Equal(3, rows.Length);
            AssertEx.Equal("iPhone · 1234", rows[2].Label);
            AssertEx.Equal(new DeviceRow("192.0.2.3", "192.0.2.3", GroupCheckState.Mixed, GroupCheckState.Off), rows[0]);
            AssertEx.Equal(new DeviceRow("no-address", "Unknown IP", GroupCheckState.On, GroupCheckState.On), rows[1]);
        });

        r.AddNative("Windows UI", "Dirty forms reject broadcasts, failed saves and stale replies independently", () =>
        {
            var connection = new FormEdits();
            var ignored = new FormEdits();
            AssertEx.True(connection.CanRender(focused: false));
            AssertEx.False(connection.CanRender(focused: true));
            connection.Edited();
            var original = connection.BeginSave();
            connection.Edited();
            AssertEx.False(connection.Complete(original, saved: true));
            AssertEx.False(connection.CanRender(focused: false));
            AssertEx.True(ignored.CanRender(focused: false));

            var older = connection.BeginSave();
            var latest = connection.BeginSave();
            AssertEx.False(connection.Complete(older, saved: true));
            AssertEx.True(connection.Complete(latest, saved: false));
            AssertEx.False(connection.CanRender(focused: false));
            AssertEx.True(connection.Complete(connection.BeginSave(), saved: true));
            AssertEx.True(connection.CanRender(focused: false));
        });

        r.AddNative("Windows UI", "Windows popup anchors in primary work area with physical margins and clamps oversize panels", () =>
        {
            var wide = new Rectangle(-2560, 100, 5120, 2040);
            AssertEx.Equal(new Point(1858, 988), PopupLayout.Position(wide, new Size(690, 1140), 12));
            AssertEx.Equal(new Point(1624, 604), PopupLayout.Position(wide, new Size(920, 1520), 16));
            AssertEx.Equal(new Point(-2552, 108), PopupLayout.Position(wide, new Size(6000, 3000), 8));
        });

        r.AddNative("Windows UI", "A transient tray blur allows time to reach the popup without delaying outside clicks", () =>
        {
            AssertEx.False(PopupLayout.ShouldDismiss(0, hovering: false, mouseDown: false));
            AssertEx.False(PopupLayout.ShouldDismiss(2_999, hovering: false, mouseDown: false));
            AssertEx.True(PopupLayout.ShouldDismiss(3_000, hovering: false, mouseDown: false));
            AssertEx.False(PopupLayout.ShouldDismiss(15_000, hovering: true, mouseDown: false));
            AssertEx.False(PopupLayout.ShouldDismiss(100, hovering: true, mouseDown: true));
            AssertEx.True(PopupLayout.ShouldDismiss(100, hovering: false, mouseDown: true));
        });

        r.AddNative("Windows UI", "Hidden windows expire after two minutes and cancel on show or disposal", () =>
        {
            var scheduler = new ManualTimerScheduler();
            using var lifetime = new HiddenWindowLifetime(scheduler);
            int destroyed = 0;
            lifetime.Hidden(() => destroyed++);
            scheduler.AdvanceBy(119_999);
            AssertEx.Equal(0, destroyed);
            lifetime.Cancel();
            scheduler.AdvanceBy(1);
            AssertEx.Equal(0, destroyed);
            lifetime.Hidden(() => destroyed++);
            scheduler.AdvanceBy(120_000);
            AssertEx.Equal(1, destroyed);
            lifetime.Hidden(() => destroyed++);
            lifetime.Dispose();
            scheduler.AdvanceBy(120_000);
            AssertEx.Equal(1, destroyed);
        });

        r.AddNative("Windows UI", "Command line precedes environment and named objects scope to the canonical config directory", () =>
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ClipboardSync-UiUnit"));
            string standard = Path.Combine(root, "default");
            string profile = Path.Combine(root, "profile");
            var original = StartupOptions.Parse(Array.Empty<string>(), null, standard);
            AssertEx.True(original.IsDefault);
            AssertEx.Equal((SingleInstanceGuard.DefaultMutexName, SingleInstanceGuard.DefaultActivateEventName), original.InstanceNames());
            var overridden = StartupOptions.Parse(new[] { "--config", profile }, standard, standard);
            var viaEnvironment = StartupOptions.Parse(Array.Empty<string>(), profile.ToUpperInvariant() + "\\", standard);
            AssertEx.False(overridden.IsDefault);
            AssertEx.Equal(overridden.InstanceNames(), viaEnvironment.InstanceNames());
            AssertEx.NotEqual(overridden.InstanceNames(), original.InstanceNames());
            AssertEx.Throws<ArgumentException>(() => StartupOptions.Parse(new[] { "--config" }, profile, standard));
        });

        r.AddNative("Windows UI", "Recent sources omit missing patterns as in the Electron source collector", () =>
        {
            var source = new ClipboardSourceInfo(Platform: "win32");
            AssertEx.True(SourceSuggestionBuilder.BuildForUi(source).Unknown);
            AssertEx.Equal(0, SourceSuggestionBuilder.MergeRecent(null, source).Count);
        });

        r.AddNativeAsync("Windows UI", "History refresh can run again after a synchronous load", async () =>
        {
            var refresh = new HistoryRefreshController(scheduler: new ManualTimerScheduler());
            int applied = 0;
            AssertEx.True(await refresh.RefreshAsync(() => Task.FromResult(1), value => applied = value, retryOnStale: true));
            AssertEx.True(await refresh.RefreshAsync(() => Task.FromResult(2), value => applied = value, retryOnStale: true));
            AssertEx.Equal(2, applied);
        });
    }
}
