using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using ClipboardSync.Core;
using ClipboardSync.Platform;

namespace ClipboardSync.UI;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 3 && (args[0] == "--pair-export" || args[0] == "--pair-check" || args[0] == "--pair-probe"))
        {
            try { DeviceBinding.Command(args).GetAwaiter().GetResult(); return 0; }
            catch (Exception e) { File.WriteAllText(args[2] + ".error", e.GetBaseException().GetType().Name); return 1; }
        }
        var defaultDirectory = Path.GetDirectoryName(ConfigStore.DefaultNativeConfigPath())!;
        StartupOptions startup;
        try
        {
            startup = StartupOptions.Parse(args, Environment.GetEnvironmentVariable("CLIPBOARD_SYNC_USER_DATA_DIR"), defaultDirectory);
        }
        catch (ArgumentException) { return 2; }

        bool interactive = IsInteractiveStation();
        string? expectedDesktop = Environment.GetEnvironmentVariable("CLIPBOARD_SYNC_EXPECTED_DESKTOP");
        if (expectedDesktop != null && (startup.IsDefault || interactive || !IsExpectedDesktop(expectedDesktop))) return 2;

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            Trace.TraceError(e.Exception.GetType().FullName);
            Application.ExitThread();
        };

        using var context = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(context);
        var names = startup.InstanceNames();
        using var singleInstance = new SingleInstanceGuard(names.Mutex, names.ActivateEvent);
        AppController? app = null;
        if (!singleInstance.TryAcquire(() => context.Post(_ => app?.ActivateFromSecondInstance(), null))) return 0;

        bool useDefaultIntegration = startup.IsDefault && interactive;
        var store = new ConfigStore(new ConfigStoreOptions
        {
            Path = Path.Combine(startup.Directory, "config.json"),
            BootstrapPaths = useDefaultIntegration ? ConfigStore.DefaultBootstrapPaths(AppDomain.CurrentDomain.BaseDirectory) : null,
            ElectronMigrationPaths = useDefaultIntegration
                ? ConfigStore.DefaultElectronMigrationPaths(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData))
                : null,
            EnableElectronMigration = useDefaultIntegration
        });

        try
        {
            store.LoadAsync().GetAwaiter().GetResult();
            DeviceBinding.Load(startup.Directory, store.Get());
            if (DeviceBinding.Active is { } paired && (store.Get().HubUrl != paired.Origin || store.Get().Token.Length != 0))
                store.UpdateAsync(new SettingsPatch { HubUrl = paired.Origin, Token = "" }).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Trace.TraceError(ex.GetType().FullName);
            MessageBox.Show(I18n.T(store.Get().Language, "connection.saveFailed"), "Clipboard Sync",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        NetworkDefaults.ConfigureProcessWide();
        using (app = new AppController(store, context, useDefaultIntegration)) Application.Run(app);
        return 0;
    }

    private static bool IsInteractiveStation() =>
        GetUserObjectInformation(GetProcessWindowStation(), 1, out UserObjectFlags flags, 12, out _) && (flags.Flags & 1) != 0;

    private static bool IsExpectedDesktop(string expected)
    {
        string ReadName(IntPtr handle)
        {
            var name = new StringBuilder(256);
            return handle != IntPtr.Zero && GetUserObjectName(handle, 2, name, name.Capacity * sizeof(char), out _)
                ? name.ToString() : "";
        }
        string station = ReadName(GetProcessWindowStation());
        string desktop = ReadName(GetThreadDesktop(GetCurrentThreadId()));
        return station.Length != 0 && !station.Equals("WinSta0", StringComparison.OrdinalIgnoreCase) &&
            desktop.Length != 0 && (station + "\\" + desktop).Equals(expected, StringComparison.Ordinal);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UserObjectFlags { public int Inherit, Reserved, Flags; }
    [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW")]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, out UserObjectFlags flags, int capacity, out int required);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetUserObjectInformationW", ExactSpelling = true)]
    private static extern bool GetUserObjectName(IntPtr handle, int index, StringBuilder name, int capacity, out int required);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
