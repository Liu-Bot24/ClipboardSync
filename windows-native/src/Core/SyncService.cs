using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClipboardSync.Core;

public interface IPreparedClipboardWrite
{
    void Write();
    bool Matches(ClipboardSnapshot? snapshot);
}

internal interface IDetachedClipboardMatcher
{
    Func<ClipboardSnapshot?, bool> Matcher { get; }
}

public interface IClipboardAdapter
{
    ClipboardSnapshot? ReadSnapshot();
    void WriteEvent(ClipboardEvent evt);
    IPreparedClipboardWrite? PrepareWrite(ClipboardEvent evt, string payloadHash);
    void ResetCachedSnapshot();
}

internal interface ISettledClipboardCache
{
    ClipboardSnapshot? ReadSnapshot(string? settledHash);
    void ReleaseImagePayload(string hash);
}

public enum ClipboardWriteStatus
{
    Pending,
    Succeeded,
    Failed,
    Cancelled
}

public sealed record SyncTraceEvent(
    string Stage,
    int? Attempt = null,
    string? Reason = null,
    string? ContentType = null,
    string? SourceDeviceId = null,
    IReadOnlyList<string>? TargetDeviceIds = null,
    string? Hash = null,
    bool? PauseReceive = null,
    ClipboardSourceInfo? Source = null,
    string? Message = null);

public sealed class ClipboardWriteOperation
{
    private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal ClipboardWriteOperation(
        ClipboardEvent evt,
        string hash,
        bool remote,
        Func<ClipboardSnapshot?, bool>? acceptPrevious,
        string? observedHash,
        bool hasObservation)
    {
        Event = evt;
        Hash = hash;
        Remote = remote;
        AcceptPrevious = acceptPrevious;
        ObservedHash = observedHash;
        HasObservation = hasObservation;
    }

    public ClipboardEvent Event { get; }
    public string Hash { get; }
    public bool Remote { get; }
    internal Func<ClipboardSnapshot?, bool>? AcceptPrevious { get; set; }
    public ClipboardWriteStatus Status { get; internal set; } = ClipboardWriteStatus.Pending;
    public CancellationTokenSource Controller { get; } = new();
    public string? ObservedHash { get; internal set; }
    public bool HasObservation { get; internal set; }
    public bool HasWritten { get; internal set; }
    public string? ActualHash { get; internal set; }
    internal IPreparedClipboardWrite? Prepared { get; set; }
    internal object WriteToken { get; } = new();

    public Task<bool> Completion => _tcs.Task;

    internal void Resolve(bool succeeded) => _tcs.TrySetResult(succeeded);
}

public sealed class ClipboardSyncServiceOptions
{
    public required IClipboardAdapter Clipboard { get; init; }
    public required IHubClient Hub { get; init; }
    public required Func<ClientSettings> SettingsProvider { get; init; }
    public required Func<IReadOnlyList<Device>> DevicesProvider { get; init; }
    public required ClipboardLoopGuard LoopGuard { get; init; }
    public Action<Exception>? OnError { get; init; }
    public Action<SyncTraceEvent>? OnTrace { get; init; }
    public Action<ObservedClipboardSourceEvent>? OnSourceObserved { get; init; }
    public Func<ClipboardSnapshot, Task<ClipboardSourceInfo?>>? SourceProvider { get; init; }
    public int PollMs { get; init; } = 250;
    public long PendingAckMs { get; init; } = 5_000;
    public int RemoteWriteRetryMs { get; init; } = 250;
    public int RemoteWriteMaxAttempts { get; init; } = 8;
    public ITimerScheduler? Scheduler { get; init; }
    public Func<long>? Now { get; init; }
    public Func<string>? IdGenerator { get; init; }
}

/// <summary>
/// Line-by-line port of src/client/sync-service.js.
/// </summary>
public sealed class ClipboardSyncService
{
    public const int MaxUnconfirmedWrites = 2;

    public sealed class LocalEventIdentity
    {
        public LocalEventIdentity(string hash, string id)
        {
            Hash = hash;
            Id = id;
        }

        public string Hash { get; }
        public string Id { get; }
        public string? Route { get; set; }
    }

    private sealed record UnconfirmedWrite(object Token, Func<ClipboardSnapshot?, bool> Matches);

    private readonly Action<Exception> _onError;
    private readonly Action<SyncTraceEvent> _onTrace;
    private readonly ITimerScheduler _scheduler;
    private readonly Func<string> _idGenerator;

    private ITimerHandle? _timer;
    private readonly HashSet<ITimerHandle> _remoteWriteTimers = new();
    private string? _lastLocalHash;
    private readonly Dictionary<string, long> _pendingLocalHashes = new(StringComparer.Ordinal);
    private bool _hasLocalBaseline;
    private Task? _polling;
    private bool _stopped;
    private long _generation;
    private ClipboardWriteOperation? _currentWrite;
    private string? _lastObservedHash;
    private LocalEventIdentity? _localEvent;
    private string? _submittedLocalEventId;
    private readonly List<UnconfirmedWrite> _unconfirmedWrites = new();

    private readonly Action<ClipboardEvent> _boundClipboardListener;
    private readonly Action<ClipboardAck> _boundAckListener;

    public ClipboardSyncService(ClipboardSyncServiceOptions options)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        Clipboard = options.Clipboard;
        Hub = options.Hub;
        SettingsProvider = options.SettingsProvider;
        DevicesProvider = options.DevicesProvider;
        LoopGuard = options.LoopGuard;
        _onError = options.OnError ?? (_ => { });
        _onTrace = options.OnTrace ?? (_ => { });
        OnSourceObserved = options.OnSourceObserved;
        SourceProvider = options.SourceProvider ?? (_ => Task.FromResult<ClipboardSourceInfo?>(null));
        PollMs = options.PollMs;
        PendingAckMs = options.PendingAckMs;
        RemoteWriteRetryMs = options.RemoteWriteRetryMs;
        RemoteWriteMaxAttempts = options.RemoteWriteMaxAttempts;
        _scheduler = options.Scheduler ?? new ThreadPoolTimerScheduler();
        Now = options.Now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _idGenerator = options.IdGenerator ?? (() => Guid.NewGuid().ToString("D").ToLowerInvariant());

        _boundClipboardListener = ApplyRemoteEvent;
        _boundAckListener = AcknowledgeLocalEvent;
    }

    public IClipboardAdapter Clipboard { get; set; }
    public IHubClient Hub { get; set; }
    public Func<ClientSettings> SettingsProvider { get; set; }
    public Func<IReadOnlyList<Device>> DevicesProvider { get; set; }
    public ClipboardLoopGuard LoopGuard { get; }
    public Action<ObservedClipboardSourceEvent>? OnSourceObserved { get; set; }
    public Func<ClipboardSnapshot, Task<ClipboardSourceInfo?>> SourceProvider { get; set; }
    public int PollMs { get; set; }
    public long PendingAckMs { get; set; }
    public int RemoteWriteRetryMs { get; set; }
    public int RemoteWriteMaxAttempts { get; set; }
    public Func<long> Now { get; set; }

    public bool IsStopped => _stopped;
    public ClipboardWriteOperation? CurrentWrite => _currentWrite;
    public string? LastObservedHash => _lastObservedHash;
    public LocalEventIdentity? LocalEvent => _localEvent;
    public int PendingLocalHashesCount => _pendingLocalHashes.Count;

    public void Start()
    {
        Stop();
        _stopped = false;
        _hasLocalBaseline = false;
        EstablishLocalBaseline();
        Hub.OnClipboard += _boundClipboardListener;
        Hub.OnAck += _boundAckListener;
        _timer = _scheduler.SchedulePeriodic(PollMs, () => _ = PollLocalClipboard());
    }

    public void Stop()
    {
        _stopped = true;
        InvalidatePendingWork();
        _localEvent = null;
        _submittedLocalEventId = null;
        _pendingLocalHashes.Clear();
        _polling = null;
        _timer?.Cancel();
        _timer = null;
        foreach (var timer in _remoteWriteTimers)
        {
            timer.Cancel();
        }
        _remoteWriteTimers.Clear();
        Hub.OnClipboard -= _boundClipboardListener;
        Hub.OnAck -= _boundAckListener;
    }

    public void InvalidatePendingWork()
    {
        _generation += 1;
        CancelWrite();
    }

    public void UpdatePolicy(ClientSettings settings)
    {
        _generation += 1;
        var operation = _currentWrite;
        if (operation != null
            && ((operation.Remote && settings.PauseReceive) || !ClipboardPolicy.IsReceiveAllowed(operation.Event, settings)))
        {
            CancelWrite();
        }
    }

    public void CancelWrite()
    {
        var operation = _currentWrite;
        if (operation != null)
        {
            try { operation.Controller.Cancel(); } catch { }
            FinishWrite(operation, ClipboardWriteStatus.Cancelled);
        }
        _currentWrite = null;
        foreach (var timer in _remoteWriteTimers)
        {
            timer.Cancel();
        }
        _remoteWriteTimers.Clear();
    }

    private static void FinishWrite(ClipboardWriteOperation operation, ClipboardWriteStatus status)
    {
        if (operation.Status != ClipboardWriteStatus.Pending)
        {
            return;
        }
        operation.Status = status;
        operation.AcceptPrevious = null;
        operation.Prepared = null;
        operation.Resolve(status == ClipboardWriteStatus.Succeeded);
    }

    public ClipboardWriteOperation BeginWrite(
        ClipboardEvent evt,
        bool remote,
        Func<ClipboardSnapshot?, bool>? acceptPrevious = null,
        string? payloadHash = null)
    {
        InvalidatePendingWork();
        string hash = payloadHash ?? Hashing.HashEventPayload(evt);
        var operation = new ClipboardWriteOperation(
            evt,
            hash,
            remote,
            acceptPrevious,
            _lastObservedHash,
            _hasLocalBaseline);

        _currentWrite = operation;
        if (_stopped)
        {
            CancelWrite();
            return operation;
        }
        ApplyClipboardWrite(evt, operation.Hash, 1, operation);
        return operation;
    }

    public bool IsWriteCurrent(ClipboardWriteOperation? operation, bool confirm = false)
    {
        if (operation == null
            || !ReferenceEquals(_currentWrite, operation)
            || _stopped
            || operation.Controller.IsCancellationRequested)
        {
            return false;
        }

        var settings = SettingsProvider();
        if (operation.Remote && (settings.PauseReceive || !ClipboardPolicy.IsReceiveAllowed(operation.Event, settings)))
        {
            CancelWrite();
            return false;
        }

        if (confirm)
        {
            ResetClipboardReadCache();
            var actual = ReadSnapshot();
            if (!actual.Ok || actual.Snapshot?.Hash != operation.ActualHash)
            {
                if (actual.Ok && !IsKnownSnapshot(actual.Snapshot, operation))
                {
                    ObserveNewLocalSnapshot(actual.Snapshot);
                }
                else
                {
                    CancelWrite();
                }
                return false;
            }
        }

        return true;
    }

    private bool WriteMatches(ClipboardWriteOperation operation, ClipboardSnapshot? snapshot) =>
        operation.Prepared != null
            ? operation.Prepared.Matches(snapshot)
            : ClipboardContainsEvent(operation.Event, operation.Hash, snapshot);

    private bool ConfirmWrite(ClipboardWriteOperation operation, ClipboardSnapshot snapshot, int? attempt = null)
    {
        _generation += 1;
        Trace(new SyncTraceEvent(
            Stage: "clipboard-write-passed",
            Attempt: attempt,
            ContentType: operation.Event.ContentType,
            SourceDeviceId: operation.Event.SourceDeviceId,
            TargetDeviceIds: operation.Event.TargetDeviceIds,
            Hash: operation.Hash));

        LoopGuard.MarkApplied(operation.Hash);
        LoopGuard.MarkApplied(snapshot.Hash);
        _lastLocalHash = snapshot.Hash;
        _lastObservedHash = snapshot.Hash;
        _localEvent = null;
        _pendingLocalHashes.Clear();
        _hasLocalBaseline = true;
        operation.ActualHash = snapshot.Hash;
        _unconfirmedWrites.Clear();
        FinishWrite(operation, ClipboardWriteStatus.Succeeded);
        return true;
    }

    private void ReportError(Exception error)
    {
        try
        {
            _onError(error);
        }
        catch
        {
            // Error reporting must never crash the clipboard loop.
        }
    }

    private void Trace(SyncTraceEvent evt)
    {
        try
        {
            _onTrace(evt);
        }
        catch
        {
            // Smoke tracing must never affect clipboard behavior.
        }
    }

    private async Task<ClipboardSourceInfo?> ReadLocalSourceAsync(ClipboardSnapshot snapshot)
    {
        try
        {
            return await SourceProvider(snapshot).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace(new SyncTraceEvent(Stage: "clipboard-source-error", Message: ex.Message));
            return null;
        }
    }

    private void ObserveLocalSource(ClipboardSourceInfo? source, ClipboardSnapshot snapshot)
    {
        if (OnSourceObserved == null || source == null)
        {
            return;
        }
        try
        {
            var iso = DateTimeOffset.FromUnixTimeMilliseconds(Now()).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            OnSourceObserved(new ObservedClipboardSourceEvent(
                Source: source,
                ContentType: snapshot.ContentType,
                Hash: snapshot.Hash,
                CapturedAt: iso));
        }
        catch
        {
            // Source discovery is only for settings UI; it must not affect syncing.
        }
    }

    private (bool Ok, ClipboardSnapshot? Snapshot) ReadSnapshot()
    {
        try
        {
            if (Clipboard is not ISettledClipboardCache cache) return (true, Clipboard.ReadSnapshot());
            var snapshot = cache.ReadSnapshot(_lastLocalHash);
            if (snapshot != null && snapshot.Hash == _lastLocalHash)
                cache.ReleaseImagePayload(snapshot.Hash);
            return (true, snapshot);
        }
        catch (Exception ex)
        {
            ReportError(ex);
            return (false, null);
        }
    }

    private bool WriteEvent(ClipboardEvent evt, ClipboardWriteOperation operation)
    {
        try
        {
            var prepared = operation.Prepared ?? Clipboard.PrepareWrite(evt, operation.Hash);
            if (prepared != null)
            {
                operation.Prepared = prepared;
                prepared.Write();
            }
            else
            {
                Clipboard.WriteEvent(evt);
            }

            // Retain only the lightweight matcher (64-char hash/pixelHash) until readback or a distinct local copy resolves it.
            string expectedHash = operation.Hash;
            Func<ClipboardSnapshot?, bool> matches = prepared is IDetachedClipboardMatcher detached
                ? detached.Matcher
                : prepared != null ? prepared.Matches : (snapshot => snapshot != null && snapshot.Hash == expectedHash);

            object token = operation.WriteToken;
            _unconfirmedWrites.RemoveAll(w => ReferenceEquals(w.Token, token));
            _unconfirmedWrites.Add(new UnconfirmedWrite(token, matches));
            return true;
        }
        catch (Exception ex)
        {
            ReportError(ex);
            return false;
        }
    }

    private void ResetClipboardReadCache()
    {
        try
        {
            Clipboard.ResetCachedSnapshot();
        }
        catch
        {
            // Cache reset is a best-effort guard after our own writes.
        }
    }

    public bool ClipboardContainsEvent(ClipboardEvent evt, string hash, ClipboardSnapshot? snapshot)
    {
        if (snapshot == null)
        {
            return false;
        }
        if (evt.ContentType == "text/plain")
        {
            return snapshot.ContentType == "text/plain" && snapshot.Hash == hash;
        }
        if (evt.ContentType != null && evt.ContentType.StartsWith("image/", StringComparison.Ordinal))
        {
            if (snapshot.ContentType == null || !snapshot.ContentType.StartsWith("image/", StringComparison.Ordinal))
            {
                return false;
            }
            return snapshot.Hash == hash;
        }
        return false;
    }

    private void ScheduleClipboardWriteRetry(
        ClipboardEvent evt,
        string hash,
        int attempt,
        string reason,
        ClipboardWriteOperation operation)
    {
        Trace(new SyncTraceEvent(
            Stage: "clipboard-write-failed",
            Attempt: attempt,
            Reason: reason,
            ContentType: evt.ContentType,
            SourceDeviceId: evt.SourceDeviceId,
            TargetDeviceIds: evt.TargetDeviceIds,
            Hash: hash));

        if (attempt >= RemoteWriteMaxAttempts)
        {
            FinishWrite(operation, ClipboardWriteStatus.Failed);
            return;
        }

        ITimerHandle? handle = null;
        handle = _scheduler.ScheduleOnce(RemoteWriteRetryMs, () =>
        {
            if (handle != null)
            {
                _remoteWriteTimers.Remove(handle);
            }
            ApplyClipboardWrite(evt, hash, attempt + 1, operation);
        });
        _remoteWriteTimers.Add(handle);
    }

    public void EstablishLocalBaseline()
    {
        _submittedLocalEventId = null;
        var (ok, snapshot) = ReadSnapshot();
        if (!ok)
        {
            return;
        }
        if (!IsKnownSnapshot(snapshot, null))
        {
            _unconfirmedWrites.Clear();
        }
        _lastLocalHash = string.IsNullOrEmpty(snapshot?.Hash) ? null : snapshot!.Hash;
        _lastObservedHash = _lastLocalHash;
        _localEvent = null;
        _pendingLocalHashes.Clear();
        _hasLocalBaseline = true;
        ConsumeWriteEvidence(snapshot);
    }

    private bool HasPendingLocalHash(string hash)
    {
        if (!_pendingLocalHashes.TryGetValue(hash, out long sentAt))
        {
            return false;
        }
        if (Now() - sentAt < PendingAckMs)
        {
            return true;
        }
        _pendingLocalHashes.Remove(hash);
        return false;
    }

    public void AcknowledgeLocalHash(string hash)
    {
        _pendingLocalHashes.Remove(hash);
        if (_lastObservedHash == hash)
        {
            _lastLocalHash = hash;
            _hasLocalBaseline = true;
        }
    }

    private void RememberKnownSnapshot(ClipboardSnapshot? snapshot)
    {
        string? hash = snapshot?.Hash;
        if (hash != _lastObservedHash)
        {
            _generation += 1;
        }
        _lastObservedHash = hash;
        _lastLocalHash = _lastObservedHash;
        _hasLocalBaseline = true;
        if (_currentWrite != null && _currentWrite.Status == ClipboardWriteStatus.Pending)
        {
            _currentWrite.ObservedHash = _lastObservedHash;
            _currentWrite.HasObservation = true;
        }
        ConsumeWriteEvidence(snapshot);
    }

    private bool UnconfirmedWriteMatches(ClipboardSnapshot? snapshot)
    {
        for (int i = 0; i < _unconfirmedWrites.Count; i++)
        {
            if (_unconfirmedWrites[i].Matches(snapshot))
            {
                return true;
            }
        }
        return false;
    }

    private void ConsumeWriteEvidence(ClipboardSnapshot? snapshot)
    {
        int observed = -1;
        for (int i = _unconfirmedWrites.Count - 1; i >= 0; i--)
        {
            if (_unconfirmedWrites[i].Matches(snapshot))
            {
                observed = i;
                break;
            }
        }
        if (observed >= 0)
        {
            _unconfirmedWrites.RemoveRange(0, observed + 1);
        }
    }

    private bool IsKnownSnapshot(ClipboardSnapshot? snapshot, ClipboardWriteOperation? operation)
    {
        return IsKnownWriteObservation(snapshot, operation)
            || (operation != null
                && operation.Status == ClipboardWriteStatus.Pending
                && operation.AcceptPrevious != null
                && operation.AcceptPrevious(snapshot));
    }

    private bool IsKnownWriteObservation(ClipboardSnapshot? snapshot, ClipboardWriteOperation? operation)
    {
        string? hash = snapshot?.Hash;
        if (hash == _lastObservedHash || UnconfirmedWriteMatches(snapshot))
        {
            return true;
        }
        if (operation != null && operation.Status == ClipboardWriteStatus.Pending)
        {
            if ((operation.HasObservation && hash == operation.ObservedHash)
                || (operation.HasWritten && WriteMatches(operation, snapshot)))
            {
                return true;
            }
        }
        return false;
    }

    private void ObserveNewLocalSnapshot(ClipboardSnapshot? snapshot)
    {
        _generation += 1;
        _unconfirmedWrites.Clear();
        CancelWrite();
        _submittedLocalEventId = null;
        _lastLocalHash = null;
        LoopGuard.Reset();
        _lastObservedHash = snapshot?.Hash;
        _localEvent = snapshot != null ? new LocalEventIdentity(snapshot.Hash, _idGenerator()) : null;
        _pendingLocalHashes.Clear();
    }

    public void AcknowledgeLocalEvent(ClipboardAck ack)
    {
        if (!string.IsNullOrEmpty(ack.ClientEventId) && ack.ClientEventId == _localEvent?.Id)
        {
            AcknowledgeLocalHash(_localEvent!.Hash);
        }
        else if (string.IsNullOrEmpty(ack.ClientEventId)
                 && ack.LegacyEchoEvent != null
                 && ack.LegacyEchoEvent.SourceDeviceId == SettingsProvider().DeviceId)
        {
            AcknowledgeLocalHash(Hashing.HashEventPayload(ack.LegacyEchoEvent));
        }
    }

    public Task PollLocalClipboard()
    {
        if (_polling != null)
        {
            return _polling;
        }

        Task? result = PollLocalClipboardNow();
        if (result != null && !result.IsCompleted)
        {
            Task? polling = null;
            polling = WrapPollingAsync(result, () => polling);
            _polling = polling;
            return polling;
        }
        if (result != null && result.IsFaulted && result.Exception != null)
        {
            ReportError(result.Exception.InnerException ?? result.Exception);
        }
        return Task.CompletedTask;
    }

    private async Task WrapPollingAsync(Task inner, Func<Task?> getSelf)
    {
        try
        {
            await inner;
        }
        catch (Exception ex)
        {
            ReportError(ex);
        }
        finally
        {
            if (ReferenceEquals(_polling, getSelf()))
            {
                _polling = null;
            }
        }
    }

    private Task? PollLocalClipboardNow()
    {
        if (_stopped) return null;
        var (ok, snapshot) = ReadSnapshot();
        if (!ok)
        {
            return null;
        }
        return ProcessLocalSnapshot(snapshot);
    }

    private Task? ProcessLocalSnapshot(ClipboardSnapshot? snapshot)
    {
        if (_stopped) return null;

        var writing = _currentWrite;
        if (writing != null && writing.Status == ClipboardWriteStatus.Pending && IsWriteCurrent(writing))
        {
            if (writing.HasWritten && WriteMatches(writing, snapshot))
            {
                ConfirmWrite(writing, snapshot!);
                return null;
            }
            if (writing.AcceptPrevious != null && writing.AcceptPrevious(snapshot))
            {
                RememberKnownSnapshot(snapshot);
                return null;
            }
        }

        if (UnconfirmedWriteMatches(snapshot))
        {
            RememberKnownSnapshot(snapshot);
            return null;
        }

        if (snapshot?.Hash != _lastObservedHash)
        {
            ObserveNewLocalSnapshot(snapshot);
        }

        if (snapshot == null)
        {
            _lastLocalHash = null;
            _pendingLocalHashes.Clear();
            _hasLocalBaseline = true;
            return null;
        }

        if (!_hasLocalBaseline)
        {
            _lastLocalHash = snapshot.Hash;
            _hasLocalBaseline = true;
            return null;
        }

        if (snapshot.Hash == _lastLocalHash)
        {
            return null;
        }

        if (HasPendingLocalHash(snapshot.Hash))
        {
            return null;
        }

        if (LoopGuard.ShouldSuppress(snapshot.Hash))
        {
            _lastLocalHash = snapshot.Hash;
            return null;
        }

        var settings = SettingsProvider();
        if (settings.PauseSend)
        {
            _lastLocalHash = snapshot.Hash;
            return null;
        }

        if (settings.MaxSendBytes > 0 && Hashing.SnapshotByteLength(snapshot) > settings.MaxSendBytes)
        {
            _lastLocalHash = snapshot.Hash;
            return null;
        }

        if (OnSourceObserved != null
            || settings.IgnoreUnknownSource
            || (settings.IgnoredSourcePatterns != null && settings.IgnoredSourcePatterns.Count > 0))
        {
            return PollLocalClipboardWithSourceAsync(snapshot);
        }

        SendLocalSnapshot(snapshot);
        return null;
    }

    private async Task PollLocalClipboardWithSourceAsync(ClipboardSnapshot snapshot)
    {
        long generation = _generation;
        var source = await ReadLocalSourceAsync(snapshot);
        if (_stopped || generation != _generation)
        {
            return;
        }

        var settings = SettingsProvider();
        var current = ReadSnapshot();
        if (!current.Ok)
        {
            return;
        }
        if (current.Snapshot?.Hash != snapshot.Hash)
        {
            var nested = ProcessLocalSnapshot(current.Snapshot);
            if (nested != null)
            {
                await nested.ConfigureAwait(false);
            }
            return;
        }

        ObserveLocalSource(source, snapshot);
        if (SourceIgnorePolicy.ShouldIgnoreLocalClipboardSource(source, settings))
        {
            Trace(new SyncTraceEvent(
                Stage: "local-event-ignored",
                ContentType: snapshot.ContentType,
                Hash: snapshot.Hash,
                Source: source));
            _lastLocalHash = snapshot.Hash;
            return;
        }

        SendLocalSnapshot(snapshot);
    }

    private void SendLocalSnapshot(ClipboardSnapshot snapshot)
    {
        if (_stopped) return;
        var settings = SettingsProvider();
        if (settings.PauseSend || (settings.MaxSendBytes > 0 && Hashing.SnapshotByteLength(snapshot) > settings.MaxSendBytes))
        {
            _lastLocalHash = snapshot.Hash;
            return;
        }

        var devices = DevicesProvider();
        var targetDeviceIds = ClipboardPolicy.BuildTargetDeviceIds(devices, settings, settings.DeviceId);
        if (targetDeviceIds != null && targetDeviceIds.Count == 0)
        {
            if (ClipboardPolicy.ShouldDeferRestrictedSend(devices, settings, settings.DeviceId))
            {
                return;
            }
            _lastLocalHash = snapshot.Hash;
            return;
        }

        _localEvent ??= new LocalEventIdentity(snapshot.Hash, _idGenerator());
        string route = CanonicalRouteKey(targetDeviceIds);
        if (_localEvent.Route != null && _localEvent.Route != route)
        {
            _localEvent = new LocalEventIdentity(snapshot.Hash, _idGenerator());
        }
        _localEvent.Route = route;

        if (Hub.SendClipboard(snapshot, _localEvent.Id, targetDeviceIds))
        {
            _submittedLocalEventId = _localEvent.Id;
            _pendingLocalHashes[snapshot.Hash] = Now();
        }
    }

    private static string CanonicalRouteKey(IReadOnlyList<string>? targetDeviceIds)
    {
        if (targetDeviceIds == null)
        {
            return "null";
        }
        var sorted = new string[targetDeviceIds.Count];
        for (int i = 0; i < targetDeviceIds.Count; i++) sorted[i] = targetDeviceIds[i];
        Array.Sort(sorted, StringComparer.Ordinal);
        var arr = new List<JsonValue>(sorted.Length);
        for (int i = 0; i < sorted.Length; i++) arr.Add(JsonValue.FromString(sorted[i]));
        return JsonLite.Serialize(JsonValue.FromArray(arr), indented: false);
    }

    private bool ApplyClipboardWrite(ClipboardEvent evt, string hash, int attempt, ClipboardWriteOperation? operation)
    {
        if (!IsWriteCurrent(operation) || operation!.Status != ClipboardWriteStatus.Pending)
        {
            return false;
        }

        Trace(new SyncTraceEvent(
            Stage: "clipboard-write-attempt",
            Attempt: attempt,
            ContentType: evt.ContentType,
            SourceDeviceId: evt.SourceDeviceId,
            TargetDeviceIds: evt.TargetDeviceIds,
            Hash: hash));

        var previous = ReadSnapshot();
        if (attempt > 1 && previous.Ok && operation.HasWritten && WriteMatches(operation, previous.Snapshot))
        {
            return ConfirmWrite(operation, previous.Snapshot!, attempt);
        }

        if (previous.Ok && operation.AcceptPrevious != null && !operation.AcceptPrevious(previous.Snapshot))
        {
            ObserveNewLocalSnapshot(previous.Snapshot);
            return false;
        }

        if (previous.Ok && operation.AcceptPrevious != null)
        {
            RememberKnownSnapshot(previous.Snapshot);
        }

        bool knownWrite = previous.Ok && UnconfirmedWriteMatches(previous.Snapshot);
        if (previous.Ok && !IsKnownSnapshot(previous.Snapshot, operation))
        {
            _unconfirmedWrites.Clear();
        }

        if (attempt > 1
            && operation.AcceptPrevious == null
            && previous.Ok
            && !knownWrite
            && (!operation.HasObservation || previous.Snapshot?.Hash != operation.ObservedHash))
        {
            ObserveNewLocalSnapshot(previous.Snapshot);
            return false;
        }

        if (!previous.Ok)
        {
            ScheduleClipboardWriteRetry(evt, hash, attempt, "read-error", operation);
            return false;
        }

        if (knownWrite)
        {
            RememberKnownSnapshot(previous.Snapshot);
        }

        operation.ObservedHash = previous.Snapshot?.Hash;
        operation.HasObservation = true;

        // Backpressure: wait for prior physical writes to be observed rather than dropping provenance evidence.
        if (_unconfirmedWrites.Count >= MaxUnconfirmedWrites && !ContainsWriteToken(operation.WriteToken))
        {
            ScheduleClipboardWriteRetry(evt, hash, attempt, "write-readback-pending", operation);
            return false;
        }

        if (!WriteEvent(evt, operation))
        {
            ScheduleClipboardWriteRetry(evt, hash, attempt, "write-error", operation);
            return false;
        }

        operation.HasWritten = true;
        ResetClipboardReadCache();
        var actual = ReadSnapshot();
        bool matches = actual.Ok && WriteMatches(operation, actual.Snapshot);
        if (actual.Ok && !matches && !IsKnownSnapshot(actual.Snapshot, operation))
        {
            ObserveNewLocalSnapshot(actual.Snapshot);
            return false;
        }

        if (!matches)
        {
            ScheduleClipboardWriteRetry(
                evt,
                hash,
                attempt,
                actual.Ok ? "write-not-observed" : "read-error",
                operation);
            return false;
        }

        return ConfirmWrite(operation, actual.Snapshot!, attempt);
    }

    private bool ContainsWriteToken(object token)
    {
        for (int i = 0; i < _unconfirmedWrites.Count; i++)
        {
            if (ReferenceEquals(_unconfirmedWrites[i].Token, token))
            {
                return true;
            }
        }
        return false;
    }

    public void ApplyRemoteEvent(ClipboardEvent evt)
    {
        if (_stopped) return;
        var settings = SettingsProvider();
        string hash = Hashing.HashEventPayload(evt);

        if (evt.SourceDeviceId == settings.DeviceId)
        {
            if (!string.IsNullOrEmpty(evt.ClientEventId))
            {
                AcknowledgeLocalEvent(new ClipboardAck(ClientEventId: evt.ClientEventId, Id: evt.Id));
            }
            else
            {
                AcknowledgeLocalHash(hash);
            }

            if (!string.IsNullOrEmpty(evt.Id)
                && !string.IsNullOrEmpty(evt.ClientEventId)
                && evt.ClientEventId == _submittedLocalEventId)
            {
                _submittedLocalEventId = null;
                var current = ReadSnapshot();
                if (current.Ok && !IsKnownSnapshot(current.Snapshot, _currentWrite))
                {
                    ObserveNewLocalSnapshot(current.Snapshot);
                    return;
                }

                var previousWrite = _currentWrite?.Remote == true ? _currentWrite : null;
                Func<ClipboardSnapshot?, bool> acceptPrevious = snap => IsKnownWriteObservation(snap, _currentWrite);
                if ((!current.Ok || acceptPrevious(current.Snapshot))
                    && !settings.PauseReceive
                    && ClipboardPolicy.IsReceiveAllowed(evt, settings))
                {
                    if (current.Ok
                        && current.Snapshot?.Hash == hash
                        && previousWrite?.HasWritten != true
                        && _unconfirmedWrites.Count == 0)
                    {
                        CancelWrite();
                    }
                    else
                    {
                        BeginWrite(evt, remote: true, acceptPrevious: acceptPrevious, payloadHash: hash);
                    }
                }
            }
            return;
        }

        if (settings.PauseReceive || !ClipboardPolicy.IsReceiveAllowed(evt, settings))
        {
            Trace(new SyncTraceEvent(
                Stage: "remote-event-skipped",
                ContentType: evt.ContentType,
                SourceDeviceId: evt.SourceDeviceId,
                TargetDeviceIds: evt.TargetDeviceIds,
                Hash: hash,
                PauseReceive: settings.PauseReceive));
            return;
        }

        Trace(new SyncTraceEvent(
            Stage: "remote-event-accepted",
            ContentType: evt.ContentType,
            SourceDeviceId: evt.SourceDeviceId,
            TargetDeviceIds: evt.TargetDeviceIds,
            Hash: hash));
        BeginWrite(evt, remote: true, acceptPrevious: null, payloadHash: hash);
    }

    public bool ApplyHistoryEvent(ClipboardEvent evt) =>
        BeginHistoryWrite(evt).Status == ClipboardWriteStatus.Succeeded;

    public ClipboardWriteOperation BeginHistoryWrite(ClipboardEvent evt)
    {
        _submittedLocalEventId = null;
        return BeginWrite(evt, remote: false);
    }
}
