using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ClipboardSync.Core;
using ClipboardSync.Platform;
using ClipboardSync.UI;

namespace ClipboardSync.Tests;

internal static class PanelVisibilityTests
{
    public static void Register(TestRegistry tests)
    {
        foreach (string mode in new[] { "hidden-start", "reopen", "early-blur" })
        {
            tests.AddIntegrationAsync("Integration.PanelVisibility", mode, async () =>
            {
                string exe = Process.GetCurrentProcess().MainModule!.FileName!;
                using var station = await IsolatedWindowStationSession.StartAsync(exe);
                var result = await station.RunProcessToCompletionAsync(exe, "--panel-worker " + mode,
                    startHidden: mode == "hidden-start");
                AssertEx.True(result.ExitCode == 0 && !result.TimedOut, mode + ": " + result.StdErr);
                AssertEx.Contains("PANEL_OK", result.StdOut);
            });
        }
    }

    public static int RunWorker(string mode)
    {
        Exception? error = null;
        var worker = new Thread(() =>
        {
            try
            {
                if (!LoopbackAndClipboardIntegrationTests.IsExpectedDesktop(
                        IsolatedWindowStationLauncher.GetCurrentProcessStationName(),
                        IsolatedWindowStationLauncher.GetCurrentThreadDesktopName()))
                    throw new InvalidOperationException("Expected a private test desktop.");
                Application.EnableVisualStyles();
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
                using var sandbox = new TempSandboxDir();
                // Reserve a loopback endpoint without admitting a production Hub or device.
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                try
                {
                    string path = sandbox.Combine("config.json");
                    File.WriteAllText(path, "{\"deviceId\":\"test-pc\",\"autoLaunch\":false,\"language\":\"en\"," +
                        "\"hubUrl\":\"http://" + listener.LocalEndpoint + "\"}");
                    var config = new ConfigStore(new ConfigStoreOptions { Path = path });
                    config.LoadAsync().GetAwaiter().GetResult();
                    DeviceBinding.Load(sandbox.Path, config.Get());
                    using var ui = new WindowsFormsSynchronizationContext();
                    SynchronizationContext.SetSynchronizationContext(ui);
                    using var app = new AppController(config, ui, false);
                    ui.Post(async _ =>
                    {
                        try { await CheckPanels(app, mode); }
                        catch (Exception ex) { error = ex; }
                        finally { app.ExitThread(); }
                    }, null);
                    Application.Run(app);
                }
                finally { listener.Stop(); }
            }
            catch (Exception ex) { error = ex; }
        });
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        worker.Join();
        if (error != null) { Console.Error.WriteLine(error); return 1; }
        Console.WriteLine("PANEL_OK");
        return 0;
    }

    // IsWindowVisible also tests the desktop, which is deliberately invisible here.
    private static bool Shown(Form f) => f.Visible && f.IsHandleCreated &&
        (GetWindowLongW(f.Handle, -16) & 0x10000000) != 0 && f.WindowState != FormWindowState.Minimized;

    private static async Task CheckPanels(AppController app, string mode)
    {
        app.ActivateFromSecondInstance();
        await Task.Delay(120);
        var popup = Application.OpenForms.OfType<SettingsForm>().Single();
        AssertEx.True(Shown(popup), "Settings did not open.");
        var history = popup.Controls.OfType<FlatButton>().Single(b => b.AccessibleName == I18n.T("en", "action.history"));
        if (mode == "early-blur")
        {
            // A transient activation transfer can follow the original tray click.
            using var temporary = new Form();
            temporary.Show();
            await Task.Delay(150);
            AssertEx.True(Shown(popup), "Settings disappeared before the user could click.");
            popup.Activate();
        }
        for (int i = 0; i < (mode == "reopen" ? 2 : 1); i++)
        {
            if (i > 0)
            {
                app.ActivateFromSecondInstance();
                await Task.Delay(120);
                AssertEx.True(Shown(popup), "Settings disappeared immediately on reopen.");
            }
            history.PerformClick();
            await Task.Delay(100);
            var panel = Application.OpenForms.OfType<HistoryForm>().Single();
            AssertEx.True(Shown(panel), "History is hidden after an explicit click.");
            AssertEx.False(popup.Visible, "Settings must close when history opens.");
            panel.Close();
            await Task.Delay(80);
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(IntPtr window, int index);
}
