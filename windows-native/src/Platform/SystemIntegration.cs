using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClipboardSync.Core;
using Microsoft.Win32;

namespace ClipboardSync.Platform;

/// <summary>
/// Session-scoped named mutex + auto-reset event single-instance guard (port of src/client/single-instance.js).
/// Names are injectable so tests never collide with a running instance.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\ClipboardSync.Native.SingleInstance";
    public const string DefaultActivateEventName = @"Local\ClipboardSync.Native.ActivateEvent";

    private readonly string _mutexName;
    private readonly string _activateEventName;

    private Mutex? _mutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _waitRegistration;
    private bool _ownsMutex;
    private bool _disposed;

    public SingleInstanceGuard(
        string mutexName = DefaultMutexName,
        string activateEventName = DefaultActivateEventName)
    {
        if (string.IsNullOrWhiteSpace(mutexName)) throw new ArgumentNullException(nameof(mutexName));
        if (string.IsNullOrWhiteSpace(activateEventName)) throw new ArgumentNullException(nameof(activateEventName));
        _mutexName = mutexName;
        _activateEventName = activateEventName;
    }

    public bool IsPrimaryInstance => _ownsMutex;

    public bool TryAcquire(Action? onSecondInstanceActivated)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SingleInstanceGuard));

        _activateEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, _activateEventName);
        _mutex = new Mutex(initiallyOwned: true, _mutexName, out bool createdNew);

        if (!createdNew)
        {
            bool acquired = false;
            try
            {
                acquired = _mutex.WaitOne(0, exitContext: false);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                // Signal existing primary instance to show its popup, then let caller exit cleanly.
                try { _activateEvent.Set(); } catch { }
                return false;
            }
        }

        _ownsMutex = true;
        if (onSecondInstanceActivated != null)
        {
            _waitRegistration = ThreadPool.RegisterWaitForSingleObject(
                _activateEvent,
                (_, timedOut) =>
                {
                    if (!timedOut && !_disposed)
                    {
                        try { onSecondInstanceActivated(); } catch { }
                    }
                },
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _waitRegistration?.Unregister(null); } catch { }
        _waitRegistration = null;

        if (_ownsMutex && _mutex != null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
            _ownsMutex = false;
        }

        try { _mutex?.Dispose(); } catch { }
        _mutex = null;

        try { _activateEvent?.Dispose(); } catch { }
        _activateEvent = null;
    }
}

public interface IAutoLaunchRegistryBackend
{
    IReadOnlyDictionary<string, string> ReadAllValues();
    void SetValue(string valueName, string valueData);
    void DeleteValue(string valueName);
}

public sealed class Win32AutoLaunchRegistryBackend : IAutoLaunchRegistryBackend
{
    public const string DefaultRunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly string _subKeyPath;

    public Win32AutoLaunchRegistryBackend(string subKeyPath = DefaultRunSubKeyPath)
    {
        _subKeyPath = subKeyPath ?? throw new ArgumentNullException(nameof(subKeyPath));
    }

    public IReadOnlyDictionary<string, string> ReadAllValues()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.CurrentUser.OpenSubKey(_subKeyPath, writable: false);
        if (key == null) return result;

        foreach (string name in key.GetValueNames())
        {
            if (key.GetValue(name) is string val)
            {
                result[name] = val;
            }
        }
        return result;
    }

    public void SetValue(string valueName, string valueData)
    {
        using var key = Registry.CurrentUser.CreateSubKey(_subKeyPath, writable: true);
        key?.SetValue(valueName, valueData, RegistryValueKind.String);
    }

    public void DeleteValue(string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(_subKeyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}

/// <summary>
/// Manages HKCU\Software\Microsoft\Windows\CurrentVersion\Run startup registration.
/// Enabling it also removes the Electron client's startup entries.
/// </summary>
public sealed class AutoLaunchManager
{
    public const string NativeRunValueName = "ClipboardSync";

    private static readonly string[] LegacyElectronValueNames =
    {
        "electron.app.Clipboard Sync",
        "electron.app.ClipboardSync",
        "electron.app.clipboard-hub"
    };

    private readonly IAutoLaunchRegistryBackend _registry;
    private readonly Func<string, bool> _isElectronCommandValue;
    private readonly Func<bool> _isDisabledByEnv;

    public AutoLaunchManager(
        IAutoLaunchRegistryBackend? registry = null,
        Func<string, bool>? isElectronCommandValue = null,
        Func<bool>? isDisabledByEnv = null)
    {
        _registry = registry ?? new Win32AutoLaunchRegistryBackend();
        _isElectronCommandValue = isElectronCommandValue ?? DefaultIsElectronRunValue;
        _isDisabledByEnv = isDisabledByEnv ?? (() => Environment.GetEnvironmentVariable("CLIPBOARD_SYNC_DISABLE_AUTO_LAUNCH") == "1");
    }

    public static string QuoteCommandPath(string executablePath) =>
        $"\"{executablePath.Trim('\"')}\"";

    public void Apply(bool enabled, string nativeExecutablePath)
    {
        if (_isDisabledByEnv())
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(nativeExecutablePath))
        {
            throw new ArgumentNullException(nameof(nativeExecutablePath));
        }

        string quotedNative = QuoteCommandPath(nativeExecutablePath);
        var current = _registry.ReadAllValues();

        if (!enabled)
        {
            // Only remove NativeRunValueName if it currently points to our native executable.
            if (current.TryGetValue(NativeRunValueName, out string? existingVal)
                && PathsMatchCommand(existingVal, nativeExecutablePath))
            {
                _registry.DeleteValue(NativeRunValueName);
            }
            return;
        }

        for (int i = 0; i < LegacyElectronValueNames.Length; i++)
        {
            if (current.ContainsKey(LegacyElectronValueNames[i]))
            {
                _registry.DeleteValue(LegacyElectronValueNames[i]);
            }
        }

        foreach (var kv in current)
        {
            if (!string.Equals(kv.Key, NativeRunValueName, StringComparison.OrdinalIgnoreCase)
                && _isElectronCommandValue(kv.Value))
            {
                _registry.DeleteValue(kv.Key);
            }
        }

        _registry.SetValue(NativeRunValueName, quotedNative);
    }

    public static string? ExtractExecutableFromRunCommand(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        string trimmed = commandLine!.Trim();
        if (trimmed.StartsWith("\"", StringComparison.Ordinal))
        {
            int endQuote = trimmed.IndexOf('\"', 1);
            return endQuote > 1 ? trimmed.Substring(1, endQuote - 1) : trimmed.Trim('\"');
        }
        int exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exeIdx >= 0 ? trimmed.Substring(0, exeIdx + 4) : trimmed;
    }

    private static bool PathsMatchCommand(string commandValue, string exePath)
    {
        string? extracted = ExtractExecutableFromRunCommand(commandValue);
        if (string.IsNullOrEmpty(extracted)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(extracted),
                Path.GetFullPath(exePath.Trim('\"')),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(extracted, exePath.Trim('\"'), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool DefaultIsElectronRunValue(string commandValue)
    {
        string? exe = ExtractExecutableFromRunCommand(commandValue);
        if (string.IsNullOrEmpty(exe)) return false;
        string name = Path.GetFileNameWithoutExtension(exe);
        if (!name.Equals("ClipboardSync", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("Clipboard Sync", StringComparison.OrdinalIgnoreCase)
            && !(name.Equals("electron", StringComparison.OrdinalIgnoreCase) && commandValue.IndexOf("ClipboardSync", StringComparison.OrdinalIgnoreCase) >= 0))
        {
            return false;
        }
        return DirectoryLooksLikeElectronApp(Path.GetDirectoryName(exe));
    }

    private static bool DirectoryLooksLikeElectronApp(string? directoryPath)
    {
        if (string.IsNullOrEmpty(directoryPath) || !Directory.Exists(directoryPath))
        {
            return false;
        }
        return File.Exists(Path.Combine(directoryPath!, "chrome_100_percent.pak"))
            || File.Exists(Path.Combine(directoryPath!, "libGLESv2.dll"))
            || File.Exists(Path.Combine(directoryPath!, "resources", "app.asar"))
            || Directory.Exists(Path.Combine(directoryPath!, "resources", "app"));
    }
}

/// <summary>
/// Hooks OS sleep/resume and network interface changes to trigger immediate Hub reconnection.
/// </summary>
public sealed class PowerAndNetworkMonitor : IDisposable
{
    private readonly Action<string> _onReconnectRequested;
    private readonly ITimerScheduler _scheduler;
    private readonly int _networkDebounceMs;
    private readonly bool _hookSystemEvents;

    private ITimerHandle? _networkDebounceTimer;
    private bool _started;
    private bool _disposed;

    public PowerAndNetworkMonitor(
        Action<string> onReconnectRequested,
        ITimerScheduler? scheduler = null,
        int networkDebounceMs = 500,
        bool hookSystemEvents = true)
    {
        _onReconnectRequested = onReconnectRequested ?? throw new ArgumentNullException(nameof(onReconnectRequested));
        _scheduler = scheduler ?? new ThreadPoolTimerScheduler();
        _networkDebounceMs = Math.Max(50, networkDebounceMs);
        _hookSystemEvents = hookSystemEvents;
    }

    public void Start()
    {
        if (_disposed || _started) return;
        _started = true;
        if (_hookSystemEvents)
        {
            SystemEvents.PowerModeChanged += HandlePowerModeChanged;
            NetworkChange.NetworkAddressChanged += HandleNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged += HandleNetworkAvailabilityChanged;
        }
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        _networkDebounceTimer?.Cancel();
        _networkDebounceTimer = null;
        if (_hookSystemEvents)
        {
            try { SystemEvents.PowerModeChanged -= HandlePowerModeChanged; } catch { }
            try { NetworkChange.NetworkAddressChanged -= HandleNetworkAddressChanged; } catch { }
            try { NetworkChange.NetworkAvailabilityChanged -= HandleNetworkAvailabilityChanged; } catch { }
        }
    }

    public void SimulatePowerResume()
    {
        if (_disposed) return;
        _networkDebounceTimer?.Cancel();
        _networkDebounceTimer = null;
        _onReconnectRequested("power-resume");
    }

    public void SimulateNetworkChanged()
    {
        if (_disposed) return;
        _networkDebounceTimer?.Cancel();
        _networkDebounceTimer = _scheduler.ScheduleOnce(_networkDebounceMs, () =>
        {
            _networkDebounceTimer = null;
            if (!_disposed)
            {
                _onReconnectRequested("network-changed");
            }
        });
    }

    private void HandlePowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            SimulatePowerResume();
        }
    }

    private void HandleNetworkAddressChanged(object? sender, EventArgs e) => SimulateNetworkChanged();

    private void HandleNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            SimulateNetworkChanged();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
