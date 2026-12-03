using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using ClipboardSync.Core;

namespace ClipboardSync.Platform;

public enum DirectPasteOutcome
{
    Succeeded,
    InvalidTarget,
    Cancelled,
    ForegroundBlocked,
    ForegroundMismatch,
    ClipboardChanged,
    SendInputBlocked
}

public interface IDirectPasteBackend
{
    bool SetForegroundWindow(long hwnd);
    (long Hwnd, int Pid) GetForegroundWindowAndPid();
    Task DelayAsync(int milliseconds, CancellationToken cancellationToken);
    bool SendCtrlV();
}

public sealed class Win32DirectPasteBackend : IDirectPasteBackend
{
    public static readonly Win32DirectPasteBackend Instance = new();

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_V = 0x56;

    public bool SetForegroundWindow(long hwnd) =>
        hwnd != 0 && SetForegroundWindowNative((IntPtr)hwnd);

    public (long Hwnd, int Pid) GetForegroundWindowAndPid()
    {
        IntPtr fg = GetForegroundWindowNative();
        if (fg == IntPtr.Zero)
        {
            return (0, 0);
        }
        GetWindowThreadProcessId(fg, out int pid);
        return (fg.ToInt64(), pid);
    }

    public Task DelayAsync(int milliseconds, CancellationToken cancellationToken) =>
        Task.Delay(milliseconds, cancellationToken);

    public bool SendCtrlV()
    {
        INPUT[] inputs =
        {
            KeyInput(VK_CONTROL, keyUp: false),
            KeyInput(VK_V, keyUp: false),
            KeyInput(VK_V, keyUp: true),
            KeyInput(VK_CONTROL, keyUp: true)
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        return sent == inputs.Length;
    }

    private static INPUT KeyInput(ushort vk, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = 0,
                dwFlags = keyUp ? KEYEVENTF_KEYUP : 0u,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            }
        }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindowNative(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindowNative();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);
}

/// <summary>
/// Port of src/client/direct-paste.js:pasteIntoWindowsTarget with final HWND/PID + clipboard write confirmation.
/// </summary>
public sealed class DirectPaster
{
    public const int FocusSettleDelayMs = 140;

    private readonly IDirectPasteBackend _backend;
    private readonly int _ownPid;
    private readonly int _settleDelayMs;

    public DirectPaster(
        IDirectPasteBackend? backend = null,
        int? ownPid = null,
        int settleDelayMs = FocusSettleDelayMs)
    {
        _backend = backend ?? Win32DirectPasteBackend.Instance;
        _ownPid = ownPid ?? Process.GetCurrentProcess().Id;
        _settleDelayMs = Math.Max(0, settleDelayMs);
    }

    public async Task<DirectPasteOutcome> TryPasteAsync(
        ForegroundTargetInfo? target,
        Func<bool>? confirmClipboardStillValid = null,
        CancellationToken cancellationToken = default)
    {
        if (!PasteTargetMemory.IsUsablePasteTarget(target, _ownPid))
        {
            return DirectPasteOutcome.InvalidTarget;
        }
        if (cancellationToken.IsCancellationRequested)
        {
            return DirectPasteOutcome.Cancelled;
        }

        if (!_backend.SetForegroundWindow(target!.Hwnd))
        {
            return DirectPasteOutcome.ForegroundBlocked;
        }

        try
        {
            if (_settleDelayMs > 0)
            {
                await _backend.DelayAsync(_settleDelayMs, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            return DirectPasteOutcome.Cancelled;
        }

        if (cancellationToken.IsCancellationRequested) return DirectPasteOutcome.Cancelled;
        var (fgHwnd, fgPid) = _backend.GetForegroundWindowAndPid();
        if (fgHwnd != target.Hwnd || fgPid != target.Pid)
        {
            return DirectPasteOutcome.ForegroundMismatch;
        }

        if (confirmClipboardStillValid != null && !confirmClipboardStillValid())
        {
            return DirectPasteOutcome.ClipboardChanged;
        }

        if (!_backend.SendCtrlV())
        {
            return DirectPasteOutcome.SendInputBlocked;
        }

        return DirectPasteOutcome.Succeeded;
    }
}
