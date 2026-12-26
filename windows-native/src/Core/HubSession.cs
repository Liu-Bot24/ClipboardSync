using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ClipboardSync.Core;

public sealed class HubTransportCallbacks
{
    public Action OnOpen { get; init; } = () => { };
    public Action<string> OnMessage { get; init; } = _ => { };
    public Action<int, string> OnClose { get; init; } = (_, _) => { };
    public Action<string> OnError { get; init; } = _ => { };
    public Action OnPong { get; init; } = () => { };
}

public interface IHubSocket : IDisposable
{
    bool IsOpen { get; }
    int BufferedBytes { get; }
    bool SupportsNativePing { get; }
    void Send(string text);
    void Ping();
    void Close();
    void Terminate();
}

public interface IHubTransportFactory
{
    IHubSocket Connect(Uri wsUrl, string? bearerToken, int handshakeTimeoutMs, HubTransportCallbacks callbacks);
}

public interface IHubRestClient
{
    Task<JsonObject> SendJsonAsync(
        Uri url,
        string method,
        string? bearerToken,
        CancellationToken cancellationToken);
}

public interface IHubClient
{
    event Action<ClipboardEvent>? OnClipboard;
    event Action<ClipboardAck>? OnAck;

    bool ReceiverPolicyReady { get; }
    void Start();
    void Stop();
    void ReconnectNow();
    bool SendClipboard(ClipboardSnapshot snapshot, string? clientEventId = null, IReadOnlyList<string>? targetDeviceIds = null);
    bool SendReceiverPolicy(ClientSettings? settings = null);
}

public sealed class HubClientOptions
{
    public int ReconnectMs { get; init; } = 2_000;
    public int DuplicateRetryMs { get; init; } = 30_000;
    public int HandshakeTimeoutMs { get; init; } = 10_000;
    public int MaxBufferedBytes { get; init; } = 64 * 1024 * 1024;
    public int RequestTimeoutMs { get; init; } = 10_000;
    public int HeartbeatMs { get; init; } = 30_000;
    public int PolicyAckMs { get; init; } = 2_000;
    public int PolicyMaxAttempts { get; init; } = 3;
    public IHubTransportFactory? TransportFactory { get; init; }
    public IHubRestClient? RestClient { get; init; }
    public ITimerScheduler? Scheduler { get; init; }
    public Func<double>? Random { get; init; }
}

/// <summary>
/// Port of src/client/hub-client.js.
/// </summary>
public sealed class HubClient : IHubClient
{
    private sealed class PendingPolicyState
    {
        public required ReceiverPolicy Policy { get; init; }
        public required string Signature { get; init; }
        public required int Revision { get; init; }
        public required long Generation { get; init; }
        public required IHubSocket Socket { get; init; }
        public required string Message { get; init; }
        public int Attempts { get; set; }
    }

    private readonly Func<ClientSettings> _settingsProvider;
    private readonly HubClientOptions _options;
    private readonly ITimerScheduler _scheduler;
    private readonly Func<double> _random;

    private IHubSocket? _ws;
    private ITimerHandle? _reconnectTimer;
    private ITimerHandle? _heartbeatTimer;
    private ITimerHandle? _policyTimer;
    private bool _stopped;
    private bool _receiverPolicyReady;
    private IReadOnlyList<Device>? _pendingDevices;
    private HubConfig? _pendingConfig;
    private long _generation;
    private int _reconnectAttempts;
    private readonly object _requestsGate = new();
    private readonly HashSet<CancellationTokenSource> _requests = new();

    private int _policyRevision;
    private int? _heartbeatProbeRevision;
    private PendingPolicyState? _pendingPolicy;
    private (ReceiverPolicy Policy, string Signature)? _desiredPolicy;
    private string? _acknowledgedPolicy;
    private bool? _policyRevisionSupported;

    public HubClient(Func<ClientSettings> settingsProvider, HubClientOptions? options = null)
    {
        _settingsProvider = settingsProvider ?? throw new ArgumentNullException(nameof(settingsProvider));
        _options = options ?? new HubClientOptions();
        _scheduler = _options.Scheduler ?? new ThreadPoolTimerScheduler();
        var rng = new Random();
        var rngLock = new object();
        _random = _options.Random ?? (() =>
        {
            lock (rngLock)
            {
                return rng.NextDouble();
            }
        });
    }

    public event Action<ClientStatus>? OnStatus;
    public event Action<IReadOnlyList<Device>>? OnDevices;
    public event Action<HubConfig>? OnConfig;
    public event Action<ClipboardEvent>? OnClipboard;
    public event Action<ClipboardAck>? OnAck;
    public event Action? OnHistoryCleared;
    public event Action? OnReceiverPolicyUpdated;

    public bool ReceiverPolicyReady => _receiverPolicyReady;
    public bool IsStopped => _stopped;
    public IHubSocket? CurrentSocket => _ws;
    public int ReconnectAttempts => _reconnectAttempts;

    public void AttachSocketForTest(IHubSocket socket) => _ws = socket;

    public void Start()
    {
        _stopped = false;
        Connect();
    }

    public void Stop()
    {
        _stopped = true;
        _reconnectTimer?.Cancel();
        _reconnectTimer = null;
        RetireConnection();
    }

    public void ReconnectNow()
    {
        _reconnectTimer?.Cancel();
        _reconnectTimer = null;
        RetireConnection();
        _reconnectAttempts = 0;
        Connect();
    }

    private void RetireConnection()
    {
        _policyTimer?.Cancel();
        _policyTimer = null;
        _heartbeatProbeRevision = null;
        _pendingPolicy = null;
        _desiredPolicy = null;
        _acknowledgedPolicy = null;
        _policyRevisionSupported = null;
        _heartbeatTimer?.Cancel();
        _heartbeatTimer = null;
        _generation += 1;

        CancellationTokenSource[] toCancel;
        lock (_requestsGate)
        {
            if (_requests.Count == 0)
            {
                toCancel = Array.Empty<CancellationTokenSource>();
            }
            else
            {
                toCancel = new CancellationTokenSource[_requests.Count];
                _requests.CopyTo(toCancel);
                _requests.Clear();
            }
        }
        for (int i = 0; i < toCancel.Length; i++)
        {
            try { toCancel[i].Cancel(); } catch { }
        }

        var previous = _ws;
        _ws = null;
        previous?.Close();
    }

    public void Connect()
    {
        if (_stopped)
        {
            return;
        }

        var settings = _settingsProvider();
        Uri wsUrl;
        try
        {
            wsUrl = HubEndpoints.WebSocketUrlFor(settings.HubUrl, settings.DeviceId, settings.DeviceName);
        }
        catch (Exception ex)
        {
            OnStatus?.Invoke(new ClientStatus("invalid-hub-url", ex.Message));
            return;
        }

        _reconnectTimer?.Cancel();
        _reconnectTimer = null;
        RetireConnection();

        if (_options.TransportFactory == null)
        {
            return;
        }

        long generation = _generation;
        _receiverPolicyReady = false;
        _pendingDevices = null;
        _pendingConfig = null;
        string connectedDeviceId = settings.DeviceId;

        IHubSocket? createdSocket = null;
        bool alive = true;

        bool IsCurrent() => !_stopped && ReferenceEquals(_ws, createdSocket) && _generation == generation;

        var callbacks = new HubTransportCallbacks
        {
            OnOpen = () =>
            {
                if (!IsCurrent()) return;
                alive = true;
                _heartbeatTimer = _scheduler.SchedulePeriodic(_options.HeartbeatMs, () =>
                {
                    if (!IsCurrent() || createdSocket == null) return;
                    if (!alive)
                    {
                        createdSocket.Terminate();
                        return;
                    }
                    alive = false;
                    try
                    {
                        if (createdSocket.SupportsNativePing)
                        {
                            createdSocket.Ping();
                        }
                        else if (_pendingPolicy == null)
                        {
                            // .NET Framework 4.8 ClientWebSocket lacks application-triggered Ping frames and hides inbound
                            // control frames from ReceiveAsync. Probe round-trip liveness over the WebSocket stream itself
                            // using an idempotent control-plane receiver-policy refresh so silent L4/L7 blackholes fail fast.
                            var currentPolicy = ReceiverPolicy.FromSettings(_settingsProvider());
                            int probeRev = ++_policyRevision;
                            _heartbeatProbeRevision = probeRev;
                            createdSocket.Send(HubProtocol.SerializeReceiverPolicy(currentPolicy, probeRev));
                        }
                    }
                    catch
                    {
                        createdSocket.Terminate();
                    }
                });
                SendReceiverPolicy();
            },
            OnPong = () =>
            {
                if (!IsCurrent()) return;
                alive = true;
            },
            OnMessage = raw =>
            {
                if (!IsCurrent()) return;
                alive = true;
                HandleInboundText(raw, connectedDeviceId);
            },
            OnClose = (code, reason) =>
            {
                if (!IsCurrent()) return;
                RetireConnection();
                int delay;
                if (code == 4000)
                {
                    string detail = string.IsNullOrEmpty(reason) ? "设备 ID 重复" : reason;
                    OnStatus?.Invoke(new ClientStatus("duplicate-device", detail));
                    delay = _options.DuplicateRetryMs;
                }
                else
                {
                    OnStatus?.Invoke(new ClientStatus("disconnected"));
                    int shift = Math.Min(_reconnectAttempts++, 5);
                    delay = Math.Min(30_000, _options.ReconnectMs * (1 << shift));
                }

                if (!_stopped)
                {
                    int jittered = (int)Math.Round(delay * (0.8 + _random() * 0.4));
                    _reconnectTimer = _scheduler.ScheduleOnce(Math.Max(1, jittered), Connect);
                }
            },
            OnError = message =>
            {
                if (!IsCurrent()) return;
                OnStatus?.Invoke(new ClientStatus("connection-error", message));
            }
        };

        string? token = string.IsNullOrEmpty(settings.Token) ? null : settings.Token;
        createdSocket = _options.TransportFactory.Connect(wsUrl, token, _options.HandshakeTimeoutMs, callbacks);
        _ws = createdSocket;
    }

    private void HandleInboundText(string raw, string connectedDeviceId)
    {
        var inbound = HubProtocol.ParseInbound(raw);
        switch (inbound.Kind)
        {
            case HubInboundKind.Invalid:
                OnStatus?.Invoke(new ClientStatus("hub-error", "Hub 消息无效"));
                return;

            case HubInboundKind.Devices:
            {
                var devices = inbound.Devices ?? Array.Empty<Device>();
                if (!_receiverPolicyReady)
                {
                    _pendingDevices = devices;
                    return;
                }
                OnDevices?.Invoke(devices);
                return;
            }

            case HubInboundKind.Config:
            {
                var cfg = inbound.Config!;
                _policyRevisionSupported = cfg.ReceiverPolicyRevision;
                if (!_receiverPolicyReady)
                {
                    _pendingConfig = cfg;
                    return;
                }
                OnConfig?.Invoke(cfg);
                return;
            }

            case HubInboundKind.ClipboardUpdate:
                OnClipboard?.Invoke(inbound.Clipboard!);
                return;

            case HubInboundKind.Ack:
            {
                var ack = inbound.Ack!;
                // Legacy unpersisted clipboard.update only counts as ACK if sourceDeviceId matches our device.
                if (ack.IsLegacyUnpersisted || ack.LegacyEchoEvent != null)
                {
                    if (ack.SourceDeviceId == connectedDeviceId)
                    {
                        OnAck?.Invoke(ack);
                    }
                    return;
                }
                OnAck?.Invoke(ack);
                return;
            }

            case HubInboundKind.HistoryCleared:
                OnHistoryCleared?.Invoke();
                return;

            case HubInboundKind.ReceiverPolicyUpdated:
                HandleReceiverPolicyUpdated(inbound.PolicyRevision);
                return;

            case HubInboundKind.Error:
                OnStatus?.Invoke(new ClientStatus("hub-error", inbound.ErrorMessage));
                return;

            case HubInboundKind.Unknown:
                return;
        }
    }

    public bool SendClipboard(
        ClipboardSnapshot snapshot,
        string? clientEventId = null,
        IReadOnlyList<string>? targetDeviceIds = null)
    {
        var ws = _ws;
        if (ws == null || !ws.IsOpen)
        {
            return false;
        }

        string serialized = HubProtocol.SerializeClipboardUpdate(snapshot, clientEventId, targetDeviceIds);
        int byteLen = Hashing.EncodeUtf8(serialized).Length;
        if (ws.BufferedBytes + byteLen > _options.MaxBufferedBytes)
        {
            return false;
        }

        try
        {
            ws.Send(serialized);
            return true;
        }
        catch (Exception ex)
        {
            OnStatus?.Invoke(new ClientStatus("connection-error", ex.Message));
            return false;
        }
    }

    public bool SendReceiverPolicy(ClientSettings? settings = null)
    {
        var ws = _ws;
        if (ws == null || !ws.IsOpen)
        {
            return false;
        }
        var current = settings ?? _settingsProvider();
        var policy = ReceiverPolicy.FromSettings(current);
        _desiredPolicy = (policy, policy.Signature);
        return FlushReceiverPolicy();
    }

    private bool FlushReceiverPolicy()
    {
        if (_desiredPolicy == null || _ws == null)
        {
            return false;
        }
        var desired = _desiredPolicy.Value;
        if (_pendingPolicy != null || desired.Signature == _acknowledgedPolicy)
        {
            return true;
        }

        int revision = ++_policyRevision;
        var pending = new PendingPolicyState
        {
            Policy = desired.Policy,
            Signature = desired.Signature,
            Revision = revision,
            Generation = _generation,
            Socket = _ws,
            Message = HubProtocol.SerializeReceiverPolicy(desired.Policy, revision),
            Attempts = 0
        };
        _pendingPolicy = pending;
        return SendPolicyAttempt(pending);
    }

    private bool SendPolicyAttempt(PendingPolicyState pending)
    {
        bool IsCurrent() =>
            !_stopped
            && ReferenceEquals(_pendingPolicy, pending)
            && ReferenceEquals(_ws, pending.Socket)
            && _generation == pending.Generation;

        if (!IsCurrent())
        {
            return false;
        }

        pending.Attempts += 1;
        bool sent = false;
        try
        {
            pending.Socket.Send(pending.Message);
            sent = true;
        }
        catch (Exception ex)
        {
            OnStatus?.Invoke(new ClientStatus("connection-error", ex.Message));
        }

        if (!IsCurrent())
        {
            return sent;
        }

        _policyTimer?.Cancel();
        int delay = _options.PolicyAckMs * (1 << (pending.Attempts - 1));
        _policyTimer = _scheduler.ScheduleOnce(delay, () =>
        {
            if (!IsCurrent()) return;
            if (_policyRevisionSupported != true || pending.Attempts >= _options.PolicyMaxAttempts)
            {
                OnStatus?.Invoke(new ClientStatus("connection-error", "Hub 接收策略确认超时"));
                pending.Socket.Terminate();
                return;
            }
            SendPolicyAttempt(pending);
        });

        return sent;
    }

    private void HandleReceiverPolicyUpdated(int? policyRevision)
    {
        if (policyRevision.HasValue && _heartbeatProbeRevision.HasValue && policyRevision.Value == _heartbeatProbeRevision.Value)
        {
            _heartbeatProbeRevision = null;
            return;
        }
        if (!policyRevision.HasValue && _pendingPolicy == null && _heartbeatProbeRevision.HasValue)
        {
            _heartbeatProbeRevision = null;
            return;
        }

        var pending = _pendingPolicy;
        if (pending == null)
        {
            return;
        }
        if (policyRevision.HasValue && policyRevision.Value != pending.Revision)
        {
            return;
        }
        if (!policyRevision.HasValue && _policyRevisionSupported == true)
        {
            return;
        }
        if (policyRevision.HasValue)
        {
            _policyRevisionSupported = true;
        }

        _policyTimer?.Cancel();
        _policyTimer = null;
        _acknowledgedPolicy = pending.Signature;
        _pendingPolicy = null;

        if (_desiredPolicy.HasValue && _desiredPolicy.Value.Signature != _acknowledgedPolicy)
        {
            FlushReceiverPolicy();
            return;
        }

        _reconnectAttempts = 0;
        bool wasReady = _receiverPolicyReady;
        _receiverPolicyReady = true;
        OnReceiverPolicyUpdated?.Invoke();
        if (wasReady)
        {
            return;
        }

        OnStatus?.Invoke(new ClientStatus("connected"));
        if (_pendingDevices != null)
        {
            var devices = _pendingDevices;
            _pendingDevices = null;
            OnDevices?.Invoke(devices);
        }
        if (_pendingConfig != null)
        {
            var cfg = _pendingConfig;
            _pendingConfig = null;
            OnConfig?.Invoke(cfg);
        }

        if (_options.RestClient != null)
        {
            long capturedGen = _generation;
            void ReportIfCurrent(Exception ex)
            {
                if (!_stopped && _generation == capturedGen && ex is not OperationCanceledException)
                {
                    OnStatus?.Invoke(new ClientStatus("hub-error", ex.Message));
                }
            }

            _ = RefreshDevicesCoreAsync(ReportIfCurrent);
            _ = RefreshConfigCoreAsync(ReportIfCurrent);
        }
    }

    private async Task RefreshDevicesCoreAsync(Action<Exception> report)
    {
        try
        {
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            report(ex);
        }
    }

    private async Task RefreshConfigCoreAsync(Action<Exception> report)
    {
        try
        {
            await RefreshConfigAsync();
        }
        catch (Exception ex)
        {
            report(ex);
        }
    }

    public async Task<JsonObject> RequestJsonAsync(Uri url, string method, string? token)
    {
        if (_options.RestClient == null)
        {
            throw new InvalidOperationException("No REST client configured on HubClient.");
        }

        long generation = _generation;
        var cts = new CancellationTokenSource();
        lock (_requestsGate)
        {
            _requests.Add(cts);
        }
        var timeoutHandle = _scheduler.ScheduleOnce(_options.RequestTimeoutMs, () =>
        {
            try { cts.Cancel(); } catch { }
        });

        try
        {
            var body = await _options.RestClient.SendJsonAsync(
                url,
                method,
                string.IsNullOrEmpty(token) ? null : token,
                cts.Token).ConfigureAwait(false);

            if (cts.IsCancellationRequested || _stopped || generation != _generation)
            {
                throw new OperationCanceledException("Stale Hub request");
            }
            return body;
        }
        finally
        {
            timeoutHandle.Cancel();
            lock (_requestsGate)
            {
                _requests.Remove(cts);
            }
            cts.Dispose();
        }
    }

    public async Task<HubConfig> RefreshConfigAsync()
    {
        var settings = _settingsProvider();
        long generation = _generation;
        var url = HubEndpoints.BuildUrl(settings.HubUrl, "/v1/config");
        var body = await RequestJsonAsync(url, "GET", settings.Token);
        var config = HubConfig.FromJson(body);
        if (generation == _generation) OnConfig?.Invoke(config);
        return config;
    }

    public async Task<IReadOnlyList<Device>> RefreshDevicesAsync()
    {
        var settings = _settingsProvider();
        long generation = _generation;
        var url = HubEndpoints.BuildUrl(settings.HubUrl, "/v1/devices");
        var body = await RequestJsonAsync(url, "GET", settings.Token);
        var devices = new List<Device>();
        var arr = body.GetArrayOrNull("devices");
        if (arr != null)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                var d = Device.FromJson(arr[i]);
                if (d != null) devices.Add(d);
            }
        }
        if (generation == _generation) OnDevices?.Invoke(devices);
        return devices;
    }

    public Task<IReadOnlyList<ClipboardEvent>> FetchHistoryAsync(int limit = 30) =>
        FetchHistoryWindowAsync(limit, null);

    private async Task<IReadOnlyList<ClipboardEvent>> FetchHistoryWindowAsync(int limit, string? eventId)
    {
        var settings = _settingsProvider();
        var query = new List<(string, string)>
        {
            ("limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("deviceId", settings.DeviceId)
        };
        if (eventId != null) query.Add(("eventId", eventId));
        var url = HubEndpoints.BuildUrl(settings.HubUrl, "/v1/history", query);
        var body = await RequestJsonAsync(url, "GET", settings.Token).ConfigureAwait(false);
        var events = new List<ClipboardEvent>();
        var arr = body.GetArrayOrNull("events");
        if (arr != null)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i].Kind == JsonKind.Object)
                {
                    var evt = ClipboardEvent.FromJson(arr[i].AsObject());
                    if (evt != null) events.Add(evt);
                }
            }
        }
        return events;
    }

    public async Task<ClipboardEvent?> FetchHistoryEventByIdAsync(string eventId, int searchLimit = 150)
    {
        if (string.IsNullOrEmpty(eventId))
        {
            return null;
        }
        // Earlier Hubs ignore eventId and return the complete visible window.
        var events = await FetchHistoryWindowAsync(searchLimit, eventId).ConfigureAwait(false);
        for (int i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].Id == eventId)
            {
                return events[i];
            }
        }
        return null;
    }

    public async Task<int> ClearHistoryAsync()
    {
        var settings = _settingsProvider();
        var url = HubEndpoints.BuildUrl(settings.HubUrl, "/v1/history");
        var body = await RequestJsonAsync(url, "DELETE", settings.Token).ConfigureAwait(false);
        return body.GetIntOrNull("cleared") ?? 0;
    }
}
