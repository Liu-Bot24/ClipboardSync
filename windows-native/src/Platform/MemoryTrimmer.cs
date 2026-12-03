using System;
using System.Runtime;
using System.Threading;
using ClipboardSync.Core;

namespace ClipboardSync.Platform;

/// <summary>
/// Debounced LOH compaction and generation-2 garbage collection after large clipboard payloads (> 256 KB)
/// or window teardown so working set and private bytes return to baseline.
/// </summary>
public sealed class MemoryTrimmer : IDisposable
{
    public const int DefaultLargePayloadThresholdBytes = 256 * 1024;
    public const int DefaultIdleDelayMs = 3_000;

    private readonly object _sync = new();
    private readonly ITimerScheduler _scheduler;
    private readonly int _thresholdBytes;
    private readonly int _idleDelayMs;
    private readonly Action _collectAction;

    private ITimerHandle? _pendingTimer;
    private int _trimCount;
    private bool _disposed;

    public MemoryTrimmer(
        int thresholdBytes = DefaultLargePayloadThresholdBytes,
        int idleDelayMs = DefaultIdleDelayMs,
        ITimerScheduler? scheduler = null,
        Action? collectActionOverride = null)
    {
        _thresholdBytes = Math.Max(1, thresholdBytes);
        _idleDelayMs = Math.Max(1, idleDelayMs);
        _scheduler = scheduler ?? new ThreadPoolTimerScheduler();
        _collectAction = collectActionOverride ?? CompactLargeObjectHeapNow;
    }

    public int TrimCount => Volatile.Read(ref _trimCount);
    public int ThresholdBytes => _thresholdBytes;

    public void NotifyPayloadProcessed(int byteLength)
    {
        if (byteLength < _thresholdBytes)
        {
            return;
        }
        ScheduleTrim();
    }

    public void NotifyWindowDestroyed() => ScheduleTrim();

    public void TrimNow()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _pendingTimer?.Cancel();
            _pendingTimer = null;
        }
        ExecuteTrim();
    }

    private void ScheduleTrim()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _pendingTimer?.Cancel();
            _pendingTimer = _scheduler.ScheduleOnce(_idleDelayMs, ExecuteTrim);
        }
    }

    private void ExecuteTrim()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _pendingTimer = null;
        }

        try
        {
            _collectAction();
            Interlocked.Increment(ref _trimCount);
        }
        catch
        {
            // Memory trimming is best-effort maintenance.
        }
    }

    public static void CompactLargeObjectHeapNow()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _pendingTimer?.Cancel();
            _pendingTimer = null;
        }
    }
}
