using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClipboardSync.Core;

namespace ClipboardSync.Platform;

public sealed record Win32WindowSnapshot(
    long Hwnd,
    int Pid,
    string ClassName,
    string? ProcessName,
    string Title);

public sealed record UiaFocusSnapshot(
    bool? CanPaste,
    int? FocusedPid = null,
    int? ControlTypeId = null);

public interface IWin32WindowBackend
{
    Win32WindowSnapshot ReadForegroundWindow();
    Win32WindowSnapshot ReadClipboardOwnerWindow();
}

public interface IUiaFocusProbe : IDisposable
{
    UiaFocusSnapshot ProbeFocusedElement();
}

public sealed class Win32WindowBackend : IWin32WindowBackend
{
    public static readonly Win32WindowBackend Instance = new();

    private const uint WM_GETTEXT = 0x000D;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    public Win32WindowSnapshot ReadForegroundWindow() => ReadWindow(GetForegroundWindow());

    public Win32WindowSnapshot ReadClipboardOwnerWindow() => ReadWindow(GetClipboardOwner());

    public static Win32WindowSnapshot ReadWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return new Win32WindowSnapshot(0, 0, string.Empty, null, string.Empty);
        }

        GetWindowThreadProcessId(hwnd, out int pid);

        var classBuilder = new StringBuilder(256);
        int classLen = GetClassNameW(hwnd, classBuilder, classBuilder.Capacity);
        string className = classLen > 0 ? classBuilder.ToString() : string.Empty;

        // Non-blocking title read: aborts immediately if target window is hung, max 100ms timeout.
        var titleBuilder = new StringBuilder(512);
        IntPtr msgResult = SendMessageTimeoutW(
            hwnd,
            WM_GETTEXT,
            (IntPtr)titleBuilder.Capacity,
            titleBuilder,
            SMTO_ABORTIFHUNG,
            100,
            out UIntPtr copiedChars);
        string title = msgResult != IntPtr.Zero && copiedChars.ToUInt64() > 0
            ? titleBuilder.ToString()
            : string.Empty;

        string? processName = TryReadProcessNameFast(pid);
        return new Win32WindowSnapshot(hwnd.ToInt64(), pid, className, processName, title);
    }

    public static string? TryReadProcessNameFast(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, bInheritHandle: false, (uint)pid);
        if (hProc == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var pathBuf = new StringBuilder(1024);
            uint size = (uint)pathBuf.Capacity;
            if (QueryFullProcessImageNameW(hProc, 0, pathBuf, ref size) && size > 0)
            {
                return Path.GetFileNameWithoutExtension(pathBuf.ToString());
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd,
        uint Msg,
        IntPtr wParam,
        StringBuilder lParam,
        uint fuFlags,
        uint uTimeout,
        out UIntPtr lpdwResult);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}

/// <summary>
/// Direct COM interop against Windows native UIAutomationCore.dll (CUIAutomation) without WPF UIAutomationClient.dll.
/// Must be called from a background MTA thread.
/// </summary>
public sealed class ComUiaFocusProbe : IUiaFocusProbe
{
    private static readonly Guid CLSID_CUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");

    private const int UIA_ProcessIdPropertyId = 30002;
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_IsTextPatternAvailablePropertyId = 30040;
    private const int UIA_IsValuePatternAvailablePropertyId = 30043;

    private const int UIA_ComboBoxControlTypeId = 50003;
    private const int UIA_EditControlTypeId = 50004;
    private const int UIA_DocumentControlTypeId = 50030;

    private IUIAutomation? _automation;
    private bool _disposed;

    public UiaFocusSnapshot ProbeFocusedElement()
    {
        if (_disposed)
        {
            return new UiaFocusSnapshot(CanPaste: null);
        }

        IUIAutomationElement? focused = null;
        try
        {
            if (_automation == null)
            {
                var uiaType = Type.GetTypeFromCLSID(CLSID_CUIAutomation, throwOnError: true)!;
                _automation = (IUIAutomation)Activator.CreateInstance(uiaType)!;
            }

            _automation.GetFocusedElement(out focused);
            if (focused == null)
            {
                return new UiaFocusSnapshot(CanPaste: null);
            }

            focused.GetCurrentPropertyValue(UIA_ProcessIdPropertyId, out object? rawPid);
            focused.GetCurrentPropertyValue(UIA_ControlTypePropertyId, out object? rawControlType);
            focused.GetCurrentPropertyValue(UIA_IsValuePatternAvailablePropertyId, out object? rawHasValue);
            focused.GetCurrentPropertyValue(UIA_IsTextPatternAvailablePropertyId, out object? rawHasText);

            int? focusedPid = rawPid is int p ? p : null;
            int? controlTypeId = rawControlType is int ct ? ct : null;
            bool supportsValue = rawHasValue is bool bv && bv;
            bool supportsText = rawHasText is bool bt && bt;
            bool looksEditable = controlTypeId is UIA_EditControlTypeId or UIA_DocumentControlTypeId or UIA_ComboBoxControlTypeId;

            bool? canPaste = (supportsValue || supportsText || looksEditable) ? true : null;
            return new UiaFocusSnapshot(canPaste, focusedPid, controlTypeId);
        }
        catch
        {
            return new UiaFocusSnapshot(CanPaste: null);
        }
        finally
        {
            if (focused != null && Marshal.IsComObject(focused))
            {
                try { Marshal.FinalReleaseComObject(focused); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var uia = Interlocked.Exchange(ref _automation, null);
        if (uia != null && Marshal.IsComObject(uia))
        {
            try { Marshal.FinalReleaseComObject(uia); } catch { }
        }
    }

    [ComImport]
    [Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void SetFocus();
        void GetRuntimeId(out IntPtr runtimeId);
        void FindFirst(int scope, IntPtr condition, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement found);
        void FindAll(int scope, IntPtr condition, out IntPtr found);
        void FindFirstBuildCache(int scope, IntPtr condition, IntPtr cacheRequest, out IntPtr found);
        void FindAllBuildCache(int scope, IntPtr condition, IntPtr cacheRequest, out IntPtr found);
        void BuildUpdatedCache(IntPtr cacheRequest, out IntPtr updatedElement);
        void GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object? retVal);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [ComImport]
    [Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void CompareElements(IntPtr el1, IntPtr el2, [MarshalAs(UnmanagedType.Bool)] out bool areSame);
        void CompareRuntimeIds(IntPtr runtimeId1, IntPtr runtimeId2, [MarshalAs(UnmanagedType.Bool)] out bool areSame);
        void GetRootElement([MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement root);
        void ElementFromHandle(IntPtr hwnd, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement element);
        void ElementFromPoint(NativePoint pt, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement element);
        void GetFocusedElement([MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
    }
}

public sealed class ForegroundSamplerOptions
{
    public int SampleIntervalMs { get; init; } = 1_000;
    public int RequestTimeoutMs { get; init; } = 1_500;
    public int StallMs { get; init; } = 15_000;
    public int MaxAbandonedWorkers { get; init; } = 2;
    public IWin32WindowBackend? WindowBackend { get; init; }
    public Func<IUiaFocusProbe>? UiaProbeFactory { get; init; }
    public ITimerScheduler? Scheduler { get; init; }
    public Func<long>? Now { get; init; }
}

/// <summary>
/// Replaces Electron's external PowerShell/watcher child process with:
/// 1) Pure non-blocking Win32 clipboard-owner source identification (zero UIA dependency);
/// 2) Dedicated background MTA thread running native COM UIA with 1.5s caller timeout fallback and 15s stall replacement.
/// </summary>
public sealed class ForegroundSampler : IDisposable
{
    private sealed class WorkerState
    {
        public AutoResetEvent WakeSignal { get; } = new(initialState: false);
        public volatile bool Abandoned;
        public long LastHeartbeatMs;
        public long CurrentCallStartedMs;
        public volatile bool InUiaCall;
    }

    private sealed class PendingRequest
    {
        public required long Id { get; init; }
        public required TaskCompletionSource<ForegroundTargetInfo?> Tcs { get; init; }
        public ITimerHandle? TimeoutTimer { get; set; }
    }

    private readonly object _sync = new();
    private readonly ForegroundSamplerOptions _options;
    private readonly IWin32WindowBackend _windowBackend;
    private readonly Func<IUiaFocusProbe> _uiaFactory;
    private readonly ITimerScheduler _scheduler;
    private readonly Func<long> _now;
    private readonly List<PendingRequest> _pending = new();

    private WorkerState? _activeWorker;
    private ITimerHandle? _watchdogTimer;
    private long _nextRequestId;
    private int _abandonedWorkerCount;
    private int _workerSpawnCount;
    private bool _running;
    private bool _disposed;

    public ForegroundSampler(ForegroundSamplerOptions? options = null)
    {
        _options = options ?? new ForegroundSamplerOptions();
        _windowBackend = _options.WindowBackend ?? Win32WindowBackend.Instance;
        _uiaFactory = _options.UiaProbeFactory ?? (() => new ComUiaFocusProbe());
        _scheduler = _options.Scheduler ?? new ThreadPoolTimerScheduler();
        _now = _options.Now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public event Action<ForegroundTargetInfo>? OnTargetSampled;

    public int AbandonedWorkerCount => Volatile.Read(ref _abandonedWorkerCount);
    public int WorkerSpawnCount => Volatile.Read(ref _workerSpawnCount);

    public ClipboardSourceInfo ReadClipboardSource()
    {
        var owner = _windowBackend.ReadClipboardOwnerWindow();
        return new ClipboardSourceInfo(
            Platform: "win32",
            OwnerHwnd: owner.Hwnd,
            OwnerPid: owner.Pid,
            ProcessName: owner.ProcessName ?? string.Empty,
            Title: owner.Title);
    }

    public Task<ClipboardSourceInfo?> ReadClipboardSourceAsync() =>
        Task.Run<ClipboardSourceInfo?>(() => ReadClipboardSource());

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _running) return;
            _running = true;
            SpawnWorkerLocked();
            int checkInterval = Math.Max(250, _options.StallMs / 3);
            _watchdogTimer = _scheduler.SchedulePeriodic(checkInterval, CheckWorkerStall);
        }
    }

    public void Stop()
    {
        WorkerState? workerToStop;
        List<PendingRequest> toCancel;
        lock (_sync)
        {
            _running = false;
            _watchdogTimer?.Cancel();
            _watchdogTimer = null;
            workerToStop = _activeWorker;
            _activeWorker = null;
            if (workerToStop != null)
            {
                workerToStop.Abandoned = true;
            }
            toCancel = new List<PendingRequest>(_pending);
            _pending.Clear();
        }

        if (workerToStop != null)
        {
            try { workerToStop.WakeSignal.Set(); } catch { }
        }

        for (int i = 0; i < toCancel.Count; i++)
        {
            toCancel[i].TimeoutTimer?.Cancel();
            toCancel[i].Tcs.TrySetResult(null);
        }
    }

    public Task<ForegroundTargetInfo?> RequestForegroundTargetAsync()
    {
        WorkerState? worker;
        PendingRequest req;

        lock (_sync)
        {
            if (!_running || _disposed)
            {
                return Task.FromResult(BuildWin32OnlyTarget(_windowBackend.ReadForegroundWindow()));
            }

            if (_activeWorker == null && Volatile.Read(ref _abandonedWorkerCount) < _options.MaxAbandonedWorkers)
            {
                SpawnWorkerLocked();
            }

            worker = _activeWorker;
            if (worker == null)
            {
                // Max abandoned UIA workers reached: degrade cleanly to non-blocking Win32 target (CanPaste = null).
                return Task.FromResult(BuildWin32OnlyTarget(_windowBackend.ReadForegroundWindow()));
            }

            long reqId = ++_nextRequestId;
            var tcs = new TaskCompletionSource<ForegroundTargetInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
            req = new PendingRequest { Id = reqId, Tcs = tcs };
            req.TimeoutTimer = _scheduler.ScheduleOnce(_options.RequestTimeoutMs, () =>
            {
                bool removed;
                lock (_sync)
                {
                    removed = _pending.Remove(req);
                }
                if (removed)
                {
                    // UIA timed out: fall back immediately to non-blocking Win32 window info with CanPaste = null.
                    var fallback = BuildWin32OnlyTarget(_windowBackend.ReadForegroundWindow());
                    req.Tcs.TrySetResult(fallback);
                }
            });
            _pending.Add(req);
        }

        try { worker.WakeSignal.Set(); } catch { }
        return req.Tcs.Task;
    }

    public void CheckWorkerStall()
    {
        lock (_sync)
        {
            if (!_running || _disposed || _activeWorker == null)
            {
                return;
            }

            var w = _activeWorker;
            long now = _now();
            bool stalled = (w.InUiaCall && now - Interlocked.Read(ref w.CurrentCallStartedMs) > _options.StallMs)
                        || (now - Interlocked.Read(ref w.LastHeartbeatMs) > _options.StallMs * 2L);

            if (!stalled)
            {
                return;
            }

            // Never call Thread.Abort() (corrupts CLR/COM state). Mark worker abandoned and replace if within budget.
            w.Abandoned = true;
            _activeWorker = null;
            int abandoned = Interlocked.Increment(ref _abandonedWorkerCount);
            if (abandoned <= _options.MaxAbandonedWorkers)
            {
                SpawnWorkerLocked();
            }
        }
    }

    private void SpawnWorkerLocked()
    {
        long now = _now();
        var state = new WorkerState
        {
            LastHeartbeatMs = now,
            CurrentCallStartedMs = now
        };
        _activeWorker = state;
        Interlocked.Increment(ref _workerSpawnCount);

        var thread = new Thread(() => RunMtaWorkerLoop(state))
        {
            IsBackground = true,
            Name = "ClipboardSync.UiaSampler"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    private void RunMtaWorkerLoop(WorkerState state)
    {
        IUiaFocusProbe? probe = null;
        bool wasCountedAbandoned = false;

        try
        {
            probe = _uiaFactory();
            while (!state.Abandoned && !_disposed)
            {
                state.WakeSignal.WaitOne(_options.SampleIntervalMs);
                if (state.Abandoned || _disposed)
                {
                    break;
                }

                long capturedReqId;
                lock (_sync)
                {
                    capturedReqId = _nextRequestId;
                }

                var fg = _windowBackend.ReadForegroundWindow();
                Interlocked.Exchange(ref state.CurrentCallStartedMs, _now());
                state.InUiaCall = true;
                UiaFocusSnapshot focus;
                try
                {
                    focus = probe.ProbeFocusedElement();
                }
                finally
                {
                    state.InUiaCall = false;
                    Interlocked.Exchange(ref state.LastHeartbeatMs, _now());
                }

                if (state.Abandoned || _disposed)
                {
                    wasCountedAbandoned = state.Abandoned;
                    break;
                }

                var target = BuildTarget(fg, focus);
                if (target != null)
                {
                    try { OnTargetSampled?.Invoke(target); } catch { }
                }
                ResolvePendingUpTo(capturedReqId, target);
            }
            wasCountedAbandoned = state.Abandoned;
        }
        finally
        {
            try { probe?.Dispose(); } catch { }
            try { state.WakeSignal.Dispose(); } catch { }

            if (wasCountedAbandoned && _running && !_disposed)
            {
                int remaining = Interlocked.Decrement(ref _abandonedWorkerCount);
                if (remaining < 0) Interlocked.Exchange(ref _abandonedWorkerCount, 0);
                lock (_sync)
                {
                    if (_running && !_disposed && _activeWorker == null && Volatile.Read(ref _abandonedWorkerCount) < _options.MaxAbandonedWorkers)
                    {
                        SpawnWorkerLocked();
                    }
                }
            }
        }
    }

    private void ResolvePendingUpTo(long completedReqId, ForegroundTargetInfo? sample)
    {
        List<PendingRequest>? resolved = null;
        lock (_sync)
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (_pending[i].Id <= completedReqId)
                {
                    resolved ??= new List<PendingRequest>();
                    resolved.Add(_pending[i]);
                    _pending.RemoveAt(i);
                }
            }
        }

        if (resolved != null)
        {
            for (int i = 0; i < resolved.Count; i++)
            {
                resolved[i].TimeoutTimer?.Cancel();
                resolved[i].Tcs.TrySetResult(sample);
            }
        }
    }

    private static ForegroundTargetInfo? BuildWin32OnlyTarget(Win32WindowSnapshot fg) =>
        BuildTarget(fg, new UiaFocusSnapshot(CanPaste: null));

    private static ForegroundTargetInfo? BuildTarget(Win32WindowSnapshot fg, UiaFocusSnapshot focus)
    {
        if (fg.Hwnd <= 0 || fg.Pid <= 0)
        {
            return null;
        }
        return new ForegroundTargetInfo(
            Hwnd: fg.Hwnd,
            Pid: fg.Pid,
            ClassName: fg.ClassName,
            ProcessName: fg.ProcessName,
            Title: fg.Title,
            CanPaste: focus.CanPaste);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
