using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClipboardSync.Core;

public interface ITimerHandle : IDisposable
{
    void Cancel();
}

public interface ITimerScheduler
{
    ITimerHandle ScheduleOnce(int delayMs, Action callback);
    ITimerHandle SchedulePeriodic(int intervalMs, Action callback);
}

public sealed class ThreadPoolTimerScheduler : ITimerScheduler
{
    private readonly SynchronizationContext? _callbackContext;

    public ThreadPoolTimerScheduler(SynchronizationContext? callbackContext = null)
    {
        _callbackContext = callbackContext;
    }

    private sealed class TimerWrapper : ITimerHandle
    {
        private Timer? _timer;
        private int _cancelled;

        public TimerWrapper(int dueTimeMs, int periodMs, Action callback, SynchronizationContext? callbackContext)
        {
            _timer = new Timer(_ =>
            {
                if (Volatile.Read(ref _cancelled) != 0) return;
                if (callbackContext != null && SynchronizationContext.Current != callbackContext)
                {
                    callbackContext.Post(_ =>
                    {
                        if (Volatile.Read(ref _cancelled) != 0) return;
                        callback();
                    }, null);
                }
                else
                {
                    callback();
                }
            }, null, Math.Max(0, dueTimeMs), periodMs);
        }

        public void Cancel()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) == 0)
            {
                _timer?.Dispose();
                _timer = null;
            }
        }

        public void Dispose() => Cancel();
    }

    public ITimerHandle ScheduleOnce(int delayMs, Action callback) =>
        new TimerWrapper(delayMs, Timeout.Infinite, callback, _callbackContext);

    public ITimerHandle SchedulePeriodic(int intervalMs, Action callback) =>
        new TimerWrapper(intervalMs, Math.Max(1, intervalMs), callback, _callbackContext);
}

public sealed record ClientStatus(string State, string? Message = null)
{
    public static bool IsTransient(ClientStatus? status) =>
        status?.State is "clipboard-error" or "hub-error" or "config-error";
}

public sealed class StatusTracker : IDisposable
{
    private readonly Action<ClientStatus> _onChange;
    private readonly int _transientMs;
    private readonly ITimerScheduler _scheduler;
    private ClientStatus _connection = new("starting");
    private ClientStatus? _transient;
    private ITimerHandle? _timer;

    public StatusTracker(
        Action<ClientStatus>? onChange = null,
        int transientMs = 10_000,
        ITimerScheduler? scheduler = null)
    {
        _onChange = onChange ?? (_ => { });
        _transientMs = transientMs;
        _scheduler = scheduler ?? new ThreadPoolTimerScheduler();
    }

    public ClientStatus Current => _transient ?? _connection;

    public void Set(ClientStatus status)
    {
        _timer?.Cancel();
        _timer = null;

        if (!ClientStatus.IsTransient(status))
        {
            _transient = null;
            _connection = status;
            _onChange(Current);
            return;
        }

        bool repeated = _transient != null
            && _transient.State == status.State
            && _transient.Message == status.Message;

        _transient = status;
        _timer = _scheduler.ScheduleOnce(_transientMs, () =>
        {
            _timer = null;
            _transient = null;
            _onChange(Current);
        });

        if (!repeated)
        {
            _onChange(Current);
        }
    }

    public void Dispose()
    {
        _timer?.Cancel();
        _timer = null;
    }
}

public sealed class HistoryRefreshController
{
    private readonly int _retryDelayMs;
    private readonly int _maxRetryDelayMs;
    private readonly ITimerScheduler _scheduler;

    private long _revision;
    private long _request;
    private int _retryAttempts;
    private ITimerHandle? _retryTimer;
    private bool _followUp;
    private bool _enabled = true;

    public HistoryRefreshController(
        int retryDelayMs = 250,
        int maxRetryDelayMs = 10_000,
        ITimerScheduler? scheduler = null)
    {
        _retryDelayMs = retryDelayMs;
        _maxRetryDelayMs = maxRetryDelayMs;
        _scheduler = scheduler ?? new ThreadPoolTimerScheduler();
    }

    public long Revision => _revision;
    public bool Enabled => _enabled;

    public void Invalidate() => _revision += 1;

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (!enabled)
        {
            Invalidate();
            _retryTimer?.Cancel();
            _retryTimer = null;
            _followUp = false;
        }
    }

    public Task<bool> RefreshAsync<T>(
        Func<Task<T>> load,
        Action<T> apply,
        bool retryOnStale = false,
        Action<Exception>? onError = null)
    {
        if (!retryOnStale)
        {
            return RefreshOnceAsync(load, apply);
        }

        return RefreshCoalescedAsync(
            async () => (object?)(await load().ConfigureAwait(false)),
            val => apply((T)val!),
            onError ?? (_ => { }));
    }

    private Task<bool>? _genericPending;
    private (Func<Task<object?>> Load, Action<object?> Apply, Action<Exception> OnError)? _genericLatest;

    private Task<bool> RefreshCoalescedAsync(
        Func<Task<object?>> load,
        Action<object?> apply,
        Action<Exception> onError)
    {
        _genericLatest = (load, apply, onError);
        if (!_enabled)
        {
            return Task.FromResult(false);
        }
        if (_genericPending != null)
        {
            _followUp = true;
            return _genericPending;
        }

        _retryTimer?.Cancel();
        _retryTimer = null;
        _followUp = false;

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _genericPending = completion.Task;
        _ = RunCoalescedOnceAsync(load, apply, onError, completion);
        return completion.Task;
    }

    private async Task RunCoalescedOnceAsync(
        Func<Task<object?>> load,
        Action<object?> apply,
        Action<Exception> onError,
        TaskCompletionSource<bool> completion)
    {
        bool applied = false;
        try
        {
            applied = await RefreshOnceAsync(load, apply);
        }
        catch (Exception ex)
        {
            try
            {
                onError(ex);
            }
            catch
            {
                // Reporting must not break background refresh.
            }
            applied = false;
        }

        if (applied)
        {
            _retryAttempts = 0;
        }
        else
        {
            _followUp = true;
        }

        if (ReferenceEquals(_genericPending, completion.Task))
        {
            _genericPending = null;
        }

        if (_enabled && _followUp && _genericLatest.HasValue)
        {
            int shift = Math.Min(_retryAttempts++, 6);
            int delay = Math.Min(_maxRetryDelayMs, _retryDelayMs * (1 << shift));
            _retryTimer = _scheduler.ScheduleOnce(delay, () =>
            {
                if (_genericLatest.HasValue)
                {
                    var latest = _genericLatest.Value;
                    _ = RefreshCoalescedAsync(latest.Load, latest.Apply, latest.OnError);
                }
            });
        }

        completion.TrySetResult(applied);
    }

    public async Task<bool> RefreshOnceAsync<T>(Func<Task<T>> load, Action<T> apply)
    {
        long revision = _revision;
        long request = ++_request;
        T value = await load();
        if (revision != _revision || request != _request)
        {
            return false;
        }
        apply(value);
        return true;
    }
}

public sealed class SingleFlightSampler<TInput, TResult>
{
    private Task<TResult?>? _pending;
    private long _generation;

    public void Invalidate() => _generation += 1;

    public Task<TResult?> SampleAsync(Func<Task<TInput>> read, Func<TInput, TResult?> apply)
    {
        var pending = Volatile.Read(ref _pending);
        if (pending != null)
        {
            return pending;
        }
        var current = ExecuteAsync(read, apply, _generation);
        // A read that completes synchronously must not stay cached as the in-flight sample.
        if (current.IsCompleted)
        {
            return current;
        }
        _pending = current;
        current.ContinueWith(done => Interlocked.CompareExchange(ref _pending, null, done),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return current;
    }

    private async Task<TResult?> ExecuteAsync(Func<Task<TInput>> read, Func<TInput, TResult?> apply, long generation)
    {
        TInput value = await read().ConfigureAwait(false);
        return generation != _generation ? default : apply(value);
    }
}

public static class HistorySelection
{
    public static ClipboardEvent? ForSelection(
        IReadOnlyList<ClipboardEvent>? events,
        ClientSettings? settings,
        string? eventId,
        int limit = 15)
    {
        if (string.IsNullOrEmpty(eventId))
        {
            return null;
        }
        var visible = ClipboardPolicy.FilterVisibleHistory(events, settings, limit);
        for (int i = 0; i < visible.Count; i++)
        {
            if (visible[i].Id == eventId)
            {
                return visible[i];
            }
        }
        return null;
    }
}

public enum HistoryResolveStatus
{
    Found,
    NotFound,
    FetchFailed
}

public sealed record HistoryResolveResult(
    HistoryResolveStatus Status,
    ClipboardEvent? Event = null,
    string? ErrorMessage = null);

/// <summary>
/// Manages in-memory history, evicts large image payloads (> threshold) after idle delay to save LOH memory,
/// and resolves evicted items on demand from the Hub with explicit failure/missing fallbacks (Requirement A).
/// </summary>
public sealed class ClientHistoryManager
{
    private readonly int _evictThresholdChars;
    private readonly long _evictDelayMs;
    private readonly Func<long> _now;
    private readonly List<(ClipboardEvent Event, long AddedAtMs)> _entries = new();

    public ClientHistoryManager(
        int evictThresholdChars = 512 * 1024,
        long evictDelayMs = 15_000,
        Func<long>? now = null)
    {
        _evictThresholdChars = evictThresholdChars;
        _evictDelayMs = evictDelayMs;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public IReadOnlyList<ClipboardEvent> RawEvents
    {
        get
        {
            var list = new List<ClipboardEvent>(_entries.Count);
            for (int i = 0; i < _entries.Count; i++)
            {
                list.Add(_entries[i].Event);
            }
            return list;
        }
    }

    public void Clear() => _entries.Clear();

    // The Hub echoes a persisted update to its sender before acknowledging it.
    // A matching live event already contains the history row, including its image.
    public bool NeedsRefreshForAck(ClipboardAck ack, string selfDeviceId)
    {
        if (string.IsNullOrEmpty(ack.Id)) return false;
        if (ack.Status != "stored" || string.IsNullOrEmpty(ack.ClientEventId)) return true;
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            var evt = _entries[i].Event;
            if (evt.Id == ack.Id && evt.SourceDeviceId == selfDeviceId && evt.ClientEventId == ack.ClientEventId)
                return false;
        }
        return true;
    }

    public void ReplaceAll(IReadOnlyList<ClipboardEvent> events)
    {
        long now = _now();
        // A refresh re-delivers events already held; keep their arrival time so repeated
        // refreshes do not postpone the eviction of large image payloads.
        var addedAt = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (evt, at) in _entries)
        {
            if (evt.Id != null) addedAt[evt.Id] = at;
        }
        _entries.Clear();
        for (int i = 0; i < events.Count; i++)
        {
            var evt = events[i];
            _entries.Add((evt, evt.Id != null && addedAt.TryGetValue(evt.Id, out long at) ? at : now));
        }
    }

    public void AddLiveEvent(ClipboardEvent evt, ClientSettings settings, int displayLimit)
    {
        if (string.IsNullOrEmpty(evt.Id))
        {
            return;
        }
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Event.Id == evt.Id)
            {
                return;
            }
        }
        long now = _now();
        _entries.Add((evt, now));
        var visibleNewestFirst = ClipboardPolicy.FilterVisibleHistory(RawEvents, settings, displayLimit);
        var timestamps = new Dictionary<string, long>(StringComparer.Ordinal);
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Event.Id != null)
            {
                timestamps[_entries[i].Event.Id!] = _entries[i].AddedAtMs;
            }
        }
        _entries.Clear();
        for (int i = visibleNewestFirst.Count - 1; i >= 0; i--)
        {
            var item = visibleNewestFirst[i];
            long addedAt = item.Id != null && timestamps.TryGetValue(item.Id, out long ts) ? ts : now;
            _entries.Add((item, addedAt));
        }
    }

    public int EvictEligibleLargeImages(Action<ClipboardEvent>? beforeEviction = null)
    {
        long now = _now();
        int evicted = 0;
        for (int i = 0; i < _entries.Count; i++)
        {
            var (evt, addedAt) = _entries[i];
            if (!evt.IsContentEvicted
                && evt.IsImage
                && evt.Content != null
                && evt.Content.Length > _evictThresholdChars
                && now - addedAt >= _evictDelayMs)
            {
                beforeEviction?.Invoke(evt);
                if (string.IsNullOrEmpty(evt.Sha256)) evt = evt with { Sha256 = Hashing.HashEventPayload(evt) };
                _entries[i] = (evt.EvictContent(), addedAt);
                evicted++;
            }
        }
        return evicted;
    }

    public async Task<HistoryResolveResult> ResolveForApplyAsync(
        string? eventId,
        ClientSettings settings,
        int displayLimit,
        Func<int, Task<IReadOnlyList<ClipboardEvent>>> fetchFromHubAsync)
    {
        var selected = HistorySelection.ForSelection(RawEvents, settings, eventId, displayLimit);
        if (selected == null)
        {
            return new HistoryResolveResult(HistoryResolveStatus.NotFound);
        }

        if (!selected.IsContentEvicted && selected.Content != null)
        {
            return new HistoryResolveResult(HistoryResolveStatus.Found, selected);
        }

        IReadOnlyList<ClipboardEvent> remoteEvents;
        try
        {
            remoteEvents = await fetchFromHubAsync(displayLimit).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new HistoryResolveResult(
                HistoryResolveStatus.FetchFailed,
                Event: null,
                ErrorMessage: ex.Message);
        }

        if (remoteEvents != null)
        {
            for (int i = 0; i < remoteEvents.Count; i++)
            {
                var candidate = remoteEvents[i];
                if (candidate.Id == selected.Id && !string.IsNullOrEmpty(candidate.Content))
                {
                    if (candidate.ContentType != selected.ContentType || candidate.Encoding != selected.Encoding ||
                        !string.Equals(Hashing.HashEventPayload(candidate), selected.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return new HistoryResolveResult(HistoryResolveStatus.FetchFailed);
                    }
                    return new HistoryResolveResult(HistoryResolveStatus.Found, selected with
                    {
                        Content = candidate.Content,
                        IsContentEvicted = false
                    });
                }
            }
        }

        return new HistoryResolveResult(HistoryResolveStatus.NotFound);
    }
}
