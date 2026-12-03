using System;
using System.Collections.Generic;

namespace ClipboardSync.Core;

public enum PasteTargetAction
{
    Keep,
    Clear,
    Update
}

public sealed record ForegroundTargetInfo(
    long Hwnd,
    int Pid,
    string ClassName = "",
    string? ProcessName = null,
    string Title = "",
    bool? CanPaste = null,
    long? CapturedAt = null);

public static class PasteTargetMemory
{
    public const long PasteTargetTtlMs = 30_000;

    public static readonly ISet<string> IgnoredWindowsClassNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "Shell_TrayWnd",
        "NotifyIconOverflowWindow",
        "Progman",
        "WorkerW"
    };

    public static bool IsUsablePasteTarget(ForegroundTargetInfo? target, int ownPid)
    {
        if (target == null)
        {
            return false;
        }
        if (target.Hwnd <= 0 || target.Pid <= 0)
        {
            return false;
        }
        if (target.Pid == ownPid)
        {
            return false;
        }
        return target.CanPaste != false;
    }

    public static bool IsRecentPasteTarget(
        ForegroundTargetInfo? target,
        Func<long>? now = null,
        long ttlMs = PasteTargetTtlMs)
    {
        if (target?.CapturedAt == null)
        {
            return false;
        }
        long current = (now ?? DefaultNow)();
        return current - target.CapturedAt.Value <= ttlMs;
    }

    public static PasteTargetAction GetAction(ForegroundTargetInfo? target, int ownPid, bool isWindows = true)
    {
        if (target == null)
        {
            return PasteTargetAction.Keep;
        }
        if (target.Pid == ownPid)
        {
            return PasteTargetAction.Keep;
        }
        if (isWindows && !string.IsNullOrEmpty(target.ClassName) && IgnoredWindowsClassNames.Contains(target.ClassName))
        {
            return PasteTargetAction.Keep;
        }
        if (!IsUsablePasteTarget(target, ownPid))
        {
            return PasteTargetAction.Clear;
        }
        return PasteTargetAction.Update;
    }

    public static ForegroundTargetInfo? NextMemory(
        ForegroundTargetInfo? currentTarget,
        ForegroundTargetInfo? candidate,
        int ownPid,
        Func<long>? now = null,
        bool isWindows = true)
    {
        var action = GetAction(candidate, ownPid, isWindows);
        return action switch
        {
            PasteTargetAction.Update => candidate! with { CapturedAt = (now ?? DefaultNow)() },
            PasteTargetAction.Clear => null,
            _ => currentTarget
        };
    }

    private static long DefaultNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
