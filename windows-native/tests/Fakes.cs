using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ClipboardSync.Core;

namespace ClipboardSync.Tests;

public sealed class DelegatePreparedWrite : IPreparedClipboardWrite
{
    private readonly Action _write;
    private readonly Func<ClipboardSnapshot?, bool> _matches;

    public DelegatePreparedWrite(Action write, Func<ClipboardSnapshot?, bool> matches)
    {
        _write = write;
        _matches = matches;
    }

    public void Write() => _write();
    public bool Matches(ClipboardSnapshot? snapshot) => _matches(snapshot);
}

public sealed class FakeClipboardAdapter : IClipboardAdapter
{
    public Func<ClipboardSnapshot?> OnReadSnapshot { get; set; } = () => null;
    public Action<ClipboardEvent> OnWriteEvent { get; set; } = _ => { };
    public Func<ClipboardEvent, string, IPreparedClipboardWrite?>? OnPrepareWrite { get; set; }
    public Action? OnResetCache { get; set; }

    public ClipboardSnapshot? ReadSnapshot() => OnReadSnapshot();
    public void WriteEvent(ClipboardEvent evt) => OnWriteEvent(evt);
    public IPreparedClipboardWrite? PrepareWrite(ClipboardEvent evt, string payloadHash) =>
        OnPrepareWrite?.Invoke(evt, payloadHash);
    public void ResetCachedSnapshot() => OnResetCache?.Invoke();
}

public sealed record SentClipboardRecord(
    ClipboardSnapshot Snapshot,
    string? ClientEventId,
    IReadOnlyList<string>? TargetDeviceIds);

public sealed class FakeHubClient : IHubClient
{
    public event Action<ClipboardEvent>? OnClipboard;
    public event Action<ClipboardAck>? OnAck;

    public List<SentClipboardRecord> Sent { get; } = new();
    public List<ClientSettings?> SentPolicies { get; } = new();
    public Func<ClipboardSnapshot, string?, IReadOnlyList<string>?, bool>? OnSendClipboard { get; set; }
    public bool Online { get; set; } = true;
    public bool Running { get; private set; } = true;
    public bool ReceiverPolicyReady { get; set; } = true;

    public int ClipboardListenerCount => OnClipboard?.GetInvocationList().Length ?? 0;

    public void Start() => Running = true;
    public void Stop() => Running = false;
    public void ReconnectNow() => Running = true;

    public bool SendClipboard(
        ClipboardSnapshot snapshot,
        string? clientEventId = null,
        IReadOnlyList<string>? targetDeviceIds = null)
    {
        if (OnSendClipboard != null)
        {
            return OnSendClipboard(snapshot, clientEventId, targetDeviceIds);
        }
        if (!Online)
        {
            return false;
        }
        Sent.Add(new SentClipboardRecord(snapshot, clientEventId, targetDeviceIds));
        return true;
    }

    public bool SendReceiverPolicy(ClientSettings? settings = null)
    {
        SentPolicies.Add(settings);
        return Online;
    }

    public void EmitClipboard(ClipboardEvent evt) => OnClipboard?.Invoke(evt);
    public void EmitAck(ClipboardAck ack) => OnAck?.Invoke(ack);
}

public sealed class FakeHubSocket : IHubSocket
{
    public Uri? Url { get; init; }
    public string? BearerToken { get; init; }
    public int HandshakeTimeoutMs { get; init; }
    public required HubTransportCallbacks Callbacks { get; init; }

    public bool IsOpen { get; set; } = true;
    public int BufferedBytes { get; set; }
    public bool SupportsNativePing { get; set; } = true;
    public List<JsonObject> SentMessages { get; } = new();
    public List<string> SentRaw { get; } = new();
    public int SendCount { get; private set; }
    public int PingCount { get; private set; }
    public int CloseCount { get; private set; }
    public int TerminatedCount { get; private set; }

    public Action<string>? OnSendHook { get; set; }
    public Action? OnCloseHook { get; set; }
    public Action? OnTerminateHook { get; set; }
    public Action? OnPingHook { get; set; }

    public void Send(string text)
    {
        SendCount++;
        SentRaw.Add(text);
        if (OnSendHook != null)
        {
            OnSendHook(text);
            return;
        }
        SentMessages.Add(JsonLite.ParseObject(text));
    }

    public void Ping()
    {
        PingCount++;
        OnPingHook?.Invoke();
    }

    public void Close()
    {
        CloseCount++;
        IsOpen = false;
        OnCloseHook?.Invoke();
    }

    public void Terminate()
    {
        TerminatedCount++;
        IsOpen = false;
        if (OnTerminateHook != null)
        {
            OnTerminateHook();
        }
    }

    public void ServerOpen() => Callbacks.OnOpen();
    public void ServerMessage(string rawJson) => Callbacks.OnMessage(rawJson);
    public void ServerMessage(JsonObject obj) => Callbacks.OnMessage(JsonLite.SerializeObject(obj));
    public void ServerClose(int code, string reason = "")
    {
        IsOpen = false;
        Callbacks.OnClose(code, reason);
    }
    public void ServerError(string message) => Callbacks.OnError(message);
    public void ServerPong() => Callbacks.OnPong();

    public void Dispose() => IsOpen = false;
}

public sealed class FakeTransportFactory : IHubTransportFactory
{
    public List<FakeHubSocket> Instances { get; } = new();
    public Action<FakeHubSocket>? OnSocketCreated { get; set; }

    public IHubSocket Connect(Uri wsUrl, string? bearerToken, int handshakeTimeoutMs, HubTransportCallbacks callbacks)
    {
        var socket = new FakeHubSocket
        {
            Url = wsUrl,
            BearerToken = bearerToken,
            HandshakeTimeoutMs = handshakeTimeoutMs,
            Callbacks = callbacks
        };
        Instances.Add(socket);
        OnSocketCreated?.Invoke(socket);
        return socket;
    }
}

public sealed record RestCallRecord(Uri Url, string Method, string? BearerToken);

public sealed class FakeRestClient : IHubRestClient
{
    public List<RestCallRecord> Calls { get; } = new();
    public Func<Uri, string, string?, CancellationToken, Task<JsonObject>> Handler { get; set; } =
        (_, _, _, _) => Task.FromResult(new JsonObject());

    public Task<JsonObject> SendJsonAsync(
        Uri url,
        string method,
        string? bearerToken,
        CancellationToken cancellationToken)
    {
        Calls.Add(new RestCallRecord(url, method, bearerToken));
        return Handler(url, method, bearerToken, cancellationToken);
    }
}

/// <summary>
/// Faithful in-memory simulation of src/server.js + src/event-store.js for end-to-end client session tests
/// (control-plane rate limit, store queue admission/blocking, clientEventId deduplication, receiver filtering).
/// </summary>
public sealed class InMemoryHubServer : IHubTransportFactory, IHubRestClient
{
    private sealed class ConnectedPeer
    {
        public required FakeHubSocket Socket { get; init; }
        public required string DeviceId { get; init; }
        public required string DeviceName { get; init; }
        public string Ip { get; init; } = "127.0.0.1";
        public string ConnectedAt { get; init; } = "2026-12-03T00:00:00.000Z";
        public Func<ClipboardEvent, string?, bool> ReceiverFilter { get; set; } = ReceiverPolicy.CreateFilter(null);
        public long ControlWindowStartedMs { get; set; }
        public int ControlMessagesInWindow { get; set; }
        public bool Closed { get; set; }
    }

    private readonly List<ConnectedPeer> _peers = new();
    private readonly Dictionary<string, ConnectedPeer> _peersByDeviceId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<ClipboardEvent, string?, bool>> _filtersByDeviceId = new(StringComparer.Ordinal);
    private readonly List<ClipboardEvent> _history = new();
    private readonly Dictionary<string, string> _receipts = new(StringComparer.Ordinal);

    private int _nextSeq = 1;
    private int _queuedEntries;
    private Task _appendQueue = Task.CompletedTask;

    public Func<long> Now { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public int MaxControlMessagesPerSecond { get; set; } = 8;
    public int MaxQueuedEntries { get; set; } = 256;
    public int HistoryDisplayLimit { get; set; } = 30;
    public int MaxHistoryEntries { get; set; } = 150;
    public string ExpectedToken { get; set; } = string.Empty;
    public Func<ClipboardEvent, Task>? BeforeAppendHook { get; set; }

    public IHubSocket Connect(Uri wsUrl, string? bearerToken, int handshakeTimeoutMs, HubTransportCallbacks callbacks)
    {
        var query = ParseQuery(wsUrl.Query);
        query.TryGetValue("deviceId", out var deviceId);
        deviceId ??= "unknown";
        query.TryGetValue("deviceName", out var deviceName);
        if (string.IsNullOrEmpty(deviceName)) deviceName = deviceId;

        ConnectedPeer? peer = null;
        var socket = new FakeHubSocket
        {
            Url = wsUrl,
            BearerToken = bearerToken,
            HandshakeTimeoutMs = handshakeTimeoutMs,
            Callbacks = callbacks
        };

        peer = new ConnectedPeer
        {
            Socket = socket,
            DeviceId = deviceId,
            DeviceName = deviceName!,
            ControlWindowStartedMs = Now()
        };

        socket.OnSendHook = raw => _ = Task.Run(() => HandleClientMessage(peer, raw));
        socket.OnPingHook = () => _ = Task.Run(() => { if (!peer.Closed) socket.ServerPong(); });
        socket.OnCloseHook = () => RemovePeer(peer, notifySocket: false, 1000, "");
        socket.OnTerminateHook = () => RemovePeer(peer, notifySocket: true, 1006, "");

        if (!string.IsNullOrEmpty(ExpectedToken) && bearerToken != ExpectedToken)
        {
            Task.Run(() =>
            {
                socket.ServerError("Unauthorized");
                socket.ServerClose(1006, "Unauthorized");
            });
            return socket;
        }

        if (_peersByDeviceId.TryGetValue(deviceId, out var existing) && existing != peer)
        {
            _peers.Remove(existing);
            existing.Closed = true;
            existing.Socket.ServerClose(4000, "device replaced");
        }

        _peers.Add(peer);
        _peersByDeviceId[deviceId] = peer;

        // Deliver initial config + open + devices asynchronously like real socket ticks.
        Task.Run(() =>
        {
            if (peer.Closed) return;
            socket.ServerOpen();
            if (peer.Closed) return;
            var cfg = new JsonObject();
            cfg.Set("type", JsonValue.FromString("hub.config"));
            cfg.Set("receiverPolicyRevision", JsonValue.True);
            cfg.Set("historyDisplayLimit", JsonValue.FromNumber(HistoryDisplayLimit));
            cfg.Set("maxHistoryEntries", JsonValue.FromNumber(MaxHistoryEntries));
            socket.ServerMessage(cfg);
            BroadcastDevices();
        });

        return socket;
    }

    private void RemovePeer(ConnectedPeer peer, bool notifySocket, int code, string reason)
    {
        if (peer.Closed) return;
        peer.Closed = true;
        _peers.Remove(peer);
        if (_peersByDeviceId.TryGetValue(peer.DeviceId, out var cur) && ReferenceEquals(cur, peer))
        {
            _peersByDeviceId.Remove(peer.DeviceId);
        }
        if (notifySocket)
        {
            peer.Socket.Callbacks.OnClose(code, reason);
        }
        BroadcastDevices();
    }

    private void HandleClientMessage(ConnectedPeer sender, string raw)
    {
        if (sender.Closed) return;
        JsonObject input;
        try
        {
            input = JsonLite.ParseObject(raw);
        }
        catch (Exception ex)
        {
            SendError(sender.Socket, null, ex.Message);
            return;
        }

        if (input.GetStringOrNull("type") == "client.receiver-policy")
        {
            ApplyReceiverPolicy(sender, input);
            return;
        }

        lock (this)
        {
            if (_queuedEntries >= MaxQueuedEntries)
            {
                SendError(sender.Socket, null, "history queue is full; retry later");
                return;
            }

            _queuedEntries += 1;
            _appendQueue = _appendQueue.ContinueWith(_ => AppendAndBroadcastAsync(sender, input), TaskScheduler.Default).Unwrap();
        }
    }

    private void ApplyReceiverPolicy(ConnectedPeer sender, JsonObject input)
    {
        int? rev = input.GetIntOrNull("policyRevision");
        if (input.ContainsKey("policyRevision") && (!rev.HasValue || rev.Value < 1))
        {
            SendError(sender.Socket, null, "invalid receiver policy revision");
            return;
        }

        long now = Now();
        if (now - sender.ControlWindowStartedMs >= 1000)
        {
            sender.ControlWindowStartedMs = now;
            sender.ControlMessagesInWindow = 0;
        }
        if (sender.ControlMessagesInWindow++ >= MaxControlMessagesPerSecond)
        {
            SendError(sender.Socket, "control-rate-limited", "receiver policy rate limit; retry later");
            return;
        }

        var polObj = input.GetObjectOrNull("policy");
        var policy = new ReceiverPolicy(
            ReadStringList(polObj?.GetArrayOrNull("allowedSourceDeviceIds")),
            ReadStringList(polObj?.GetArrayOrNull("blockedSourceDeviceIds")),
            ReadStringList(polObj?.GetArrayOrNull("blockedSourceIps")));

        var filter = ReceiverPolicy.CreateFilter(policy);
        sender.ReceiverFilter = filter;
        _filtersByDeviceId[sender.DeviceId] = filter;

        var reply = new JsonObject();
        reply.Set("type", JsonValue.FromString("hub.receiver-policy-updated"));
        if (rev.HasValue) reply.Set("policyRevision", JsonValue.FromNumber(rev.Value));
        sender.Socket.ServerMessage(reply);
    }

    private async Task AppendAndBroadcastAsync(ConnectedPeer sender, JsonObject input)
    {
        try
        {
            var incoming = ClipboardEvent.FromJson(input);
            if (incoming == null || input.GetStringOrNull("type") != "clipboard.update")
            {
                SendError(sender.Socket, null, "invalid clipboard.update");
                return;
            }

            byte[] decoded = Hashing.DecodedBytesFor(incoming.ContentType, incoming.Content);
            string sha = Hashing.Sha256Hex(decoded);
            var normalized = incoming with
            {
                SourceDeviceId = sender.DeviceId,
                SourceIp = sender.Ip,
                ByteLength = decoded.Length,
                Sha256 = sha
            };

            if (BeforeAppendHook != null)
            {
                await BeforeAppendHook(normalized).ConfigureAwait(false);
            }

            string? identity = !string.IsNullOrEmpty(normalized.ClientEventId)
                ? $"{sender.DeviceId}:{normalized.ClientEventId}"
                : null;
            string signature = $"{normalized.ContentType}:{normalized.Encoding}:{sha}:{TargetSig(normalized.TargetDeviceIds)}";

            if (identity != null && _receipts.TryGetValue(identity, out var prevSig))
            {
                if (prevSig != signature)
                {
                    SendError(sender.Socket, null, "clientEventId was reused for a different event");
                    return;
                }
                var dupAck = new JsonObject();
                dupAck.Set("type", JsonValue.FromString("clipboard.ack"));
                dupAck.Set("clientEventId", JsonValue.FromString(normalized.ClientEventId));
                dupAck.Set("status", JsonValue.FromString("duplicate"));
                if (!sender.Closed) sender.Socket.ServerMessage(dupAck);
                return;
            }

            var stored = normalized with
            {
                Id = Guid.NewGuid().ToString("D"),
                Sequence = _nextSeq++,
                CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(Now()).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
            };

            if (identity != null)
            {
                _receipts[identity] = signature;
            }
            _history.Add(stored);
            while (_history.Count > MaxHistoryEntries)
            {
                _history.RemoveAt(0);
            }

            string serialized = JsonLite.SerializeObject(stored.ToJson());
            var snapshotPeers = _peers.ToArray();
            for (int i = 0; i < snapshotPeers.Length; i++)
            {
                var p = snapshotPeers[i];
                if (p.Closed || !p.Socket.IsOpen) continue;
                bool isSender = ReferenceEquals(p, sender);
                bool deliver = isSender || ShouldReceiveLive(p.DeviceId, stored, p.ReceiverFilter);
                if (deliver)
                {
                    p.Socket.ServerMessage(serialized);
                }
            }

            if (!string.IsNullOrEmpty(normalized.ClientEventId) && !sender.Closed)
            {
                var ack = new JsonObject();
                ack.Set("type", JsonValue.FromString("clipboard.ack"));
                ack.Set("clientEventId", JsonValue.FromString(normalized.ClientEventId));
                ack.Set("id", JsonValue.FromString(stored.Id));
                ack.Set("status", JsonValue.FromString("stored"));
                sender.Socket.ServerMessage(ack);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _queuedEntries);
        }
    }

    public Task<JsonObject> SendJsonAsync(
        Uri url,
        string method,
        string? bearerToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = url.AbsolutePath;

        if (method == "GET" && path == "/v1/devices")
        {
            var obj = new JsonObject();
            obj.Set("devices", BuildDevicesJson());
            return Task.FromResult(obj);
        }

        if (method == "GET" && path == "/v1/config")
        {
            var obj = new JsonObject();
            obj.Set("type", JsonValue.FromString("hub.config"));
            obj.Set("receiverPolicyRevision", JsonValue.True);
            obj.Set("historyDisplayLimit", JsonValue.FromNumber(HistoryDisplayLimit));
            obj.Set("maxHistoryEntries", JsonValue.FromNumber(MaxHistoryEntries));
            return Task.FromResult(obj);
        }

        if (method == "GET" && path == "/v1/history")
        {
            var q = ParseQuery(url.Query);
            q.TryGetValue("deviceId", out var deviceId);
            int limit = q.TryGetValue("limit", out var limStr) && int.TryParse(limStr, out int l) ? l : HistoryDisplayLimit;
            var allows = GetReceiverFilter(deviceId ?? string.Empty);

            var matching = new List<ClipboardEvent>();
            for (int i = 0; i < _history.Count; i++)
            {
                var e = _history[i];
                if (ShouldSeeHistory(deviceId ?? string.Empty, e, allows))
                {
                    matching.Add(e);
                }
            }
            int start = Math.Max(0, matching.Count - limit);
            var arr = new List<JsonValue>();
            for (int i = start; i < matching.Count; i++)
            {
                arr.Add(JsonValue.FromObject(matching[i].ToJson()));
            }
            var obj = new JsonObject();
            obj.Set("events", JsonValue.FromArray(arr));
            return Task.FromResult(obj);
        }

        if (method == "DELETE" && path == "/v1/history")
        {
            int cleared = _history.Count;
            _history.Clear();
            var snapshotPeers = _peers.ToArray();
            for (int i = 0; i < snapshotPeers.Length; i++)
            {
                if (!snapshotPeers[i].Closed)
                {
                    var msg = new JsonObject();
                    msg.Set("type", JsonValue.FromString("hub.history-cleared"));
                    snapshotPeers[i].Socket.ServerMessage(msg);
                }
            }
            var obj = new JsonObject();
            obj.Set("cleared", JsonValue.FromNumber(cleared));
            return Task.FromResult(obj);
        }

        throw new InvalidOperationException($"Unsupported endpoint {method} {path}");
    }

    private Func<ClipboardEvent, string?, bool> GetReceiverFilter(string deviceId)
    {
        if (_peersByDeviceId.TryGetValue(deviceId, out var live))
        {
            return live.ReceiverFilter;
        }
        if (_filtersByDeviceId.TryGetValue(deviceId, out var saved))
        {
            return saved;
        }
        return ReceiverPolicy.CreateFilter(null);
    }

    private static bool ShouldReceiveLive(string peerId, ClipboardEvent evt, Func<ClipboardEvent, string?, bool> allows)
    {
        if (evt.TargetDeviceIds == null)
        {
            return allows(evt, peerId);
        }
        for (int i = 0; i < evt.TargetDeviceIds.Count; i++)
        {
            if (evt.TargetDeviceIds[i] == peerId)
            {
                return allows(evt, peerId);
            }
        }
        return false;
    }

    private static bool ShouldSeeHistory(string deviceId, ClipboardEvent evt, Func<ClipboardEvent, string?, bool> allows)
    {
        if (evt.SourceDeviceId == deviceId) return true;
        if (evt.TargetDeviceIds != null)
        {
            bool found = false;
            for (int i = 0; i < evt.TargetDeviceIds.Count; i++)
            {
                if (evt.TargetDeviceIds[i] == deviceId) { found = true; break; }
            }
            if (!found) return false;
        }
        return allows(evt, deviceId);
    }

    private void BroadcastDevices()
    {
        var msg = new JsonObject();
        msg.Set("type", JsonValue.FromString("hub.devices"));
        msg.Set("devices", BuildDevicesJson());
        string serialized = JsonLite.SerializeObject(msg);
        var snapshot = _peers.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (!snapshot[i].Closed && snapshot[i].Socket.IsOpen)
            {
                snapshot[i].Socket.ServerMessage(serialized);
            }
        }
    }

    private JsonValue BuildDevicesJson()
    {
        var arr = new List<JsonValue>(_peers.Count);
        for (int i = 0; i < _peers.Count; i++)
        {
            var p = _peers[i];
            if (!p.Closed)
            {
                arr.Add(JsonValue.FromObject(new Device(p.DeviceId, p.DeviceName, p.Ip, p.ConnectedAt).ToJson()));
            }
        }
        return JsonValue.FromArray(arr);
    }

    private static void SendError(FakeHubSocket socket, string? code, string message)
    {
        var err = new JsonObject();
        err.Set("type", JsonValue.FromString("error"));
        if (code != null) err.Set("code", JsonValue.FromString(code));
        err.Set("message", JsonValue.FromString(message));
        socket.ServerMessage(err);
    }

    private static string TargetSig(IReadOnlyList<string>? targets)
    {
        if (targets == null) return "null";
        var copy = new string[targets.Count];
        for (int i = 0; i < targets.Count; i++) copy[i] = targets[i];
        Array.Sort(copy, StringComparer.Ordinal);
        return string.Join(",", copy);
    }

    private static List<string> ReadStringList(IReadOnlyList<JsonValue>? arr)
    {
        var list = new List<string>();
        if (arr == null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i].Kind == JsonKind.String) list.Add(arr[i].AsString());
        }
        return list;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query)) return result;
        string trimmed = query.StartsWith("?", StringComparison.Ordinal) ? query.Substring(1) : query;
        var pairs = trimmed.Split('&');
        for (int i = 0; i < pairs.Length; i++)
        {
            if (pairs[i].Length == 0) continue;
            int eq = pairs[i].IndexOf('=');
            if (eq < 0)
            {
                result[Uri.UnescapeDataString(pairs[i])] = string.Empty;
            }
            else
            {
                string k = Uri.UnescapeDataString(pairs[i].Substring(0, eq));
                string v = Uri.UnescapeDataString(pairs[i].Substring(eq + 1));
                result[k] = v;
            }
        }
        return result;
    }
}
