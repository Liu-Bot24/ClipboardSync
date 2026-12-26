using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClipboardSync.Core;

namespace ClipboardSync.Platform;

public static class NetworkDefaults
{
    private static int _configured;

    public static void ConfigureProcessWide(int tcpKeepAliveTimeMs = 15_000, int tcpKeepAliveIntervalMs = 5_000)
    {
        // Bypass IE / WinINET system proxy for LAN Hub traffic.
        WebRequest.DefaultWebProxy = null;
        ServicePointManager.Expect100Continue = false;
        ServicePointManager.DefaultConnectionLimit = Math.Max(16, ServicePointManager.DefaultConnectionLimit);
        ServicePointManager.SetTcpKeepAlive(enabled: true, keepAliveTime: tcpKeepAliveTimeMs, keepAliveInterval: tcpKeepAliveIntervalMs);

        if (Interlocked.Exchange(ref _configured, 1) == 0)
        {
            try
            {
                // SecurityProtocolType.Tls12 (3072) | Tls13 (12288) on Windows 10/11.
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            }
            catch (NotSupportedException)
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
        }
    }
}

public sealed class HubHttpException : IOException
{
    public HubHttpException(HttpStatusCode statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}

public sealed class ClientWebSocketTransportOptions
{
    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxMessageBytes { get; init; } = 64 * 1024 * 1024;
    public int SendChunkBytes { get; init; } = 32 * 1024;
    public int ReceiveBufferBytes { get; init; } = 32 * 1024;
    public int TcpKeepAliveTimeMs { get; init; } = 15_000;
    public int TcpKeepAliveIntervalMs { get; init; } = 5_000;
    public SynchronizationContext? CallbackContext { get; init; }
}

public sealed class ClientWebSocketTransportFactory : IHubTransportFactory
{
    private readonly ClientWebSocketTransportOptions _options;

    public ClientWebSocketTransportFactory(ClientWebSocketTransportOptions? options = null)
    {
        _options = options ?? new ClientWebSocketTransportOptions();
        NetworkDefaults.ConfigureProcessWide(_options.TcpKeepAliveTimeMs, _options.TcpKeepAliveIntervalMs);
    }

    public IHubSocket Connect(Uri wsUrl, string? bearerToken, int handshakeTimeoutMs, HubTransportCallbacks callbacks)
    {
        if (wsUrl == null) throw new ArgumentNullException(nameof(wsUrl));
        if (callbacks == null) throw new ArgumentNullException(nameof(callbacks));
        return new ClientWebSocketSocket(wsUrl, bearerToken, handshakeTimeoutMs, callbacks, _options);
    }
}

public sealed class ClientWebSocketSocket : IHubSocket
{
    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly ClientWebSocket _ws;
    private readonly HubTransportCallbacks _callbacks;
    private readonly ClientWebSocketTransportOptions _options;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly ConcurrentQueue<byte[]> _sendQueue = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private volatile bool _isOpen;
    private int _closedByClient;
    private int _closeReported;
    private int _disposed;
    private int _bufferedBytes;

    internal ClientWebSocketSocket(
        Uri wsUrl,
        string? bearerToken,
        int handshakeTimeoutMs,
        HubTransportCallbacks callbacks,
        ClientWebSocketTransportOptions options)
    {
        _callbacks = callbacks;
        _options = options;
        _ws = new ClientWebSocket();
        _ws.Options.Proxy = null;
        _ws.Options.KeepAliveInterval = options.KeepAliveInterval;

        if (DeviceBinding.Active is { } device)
        {
            _ws.Options.SetRequestHeader("Authorization", device.Sign(wsUrl, "GET"));
        }
        else if (!string.IsNullOrEmpty(bearerToken))
        {
            ValidateHeaderToken(bearerToken!);
            _ws.Options.SetRequestHeader("Authorization", "Bearer " + bearerToken);
        }

        _ = ConnectAndRunAsync(wsUrl, handshakeTimeoutMs);
    }

    public bool IsOpen => _isOpen && Volatile.Read(ref _closedByClient) == 0 && _ws.State == WebSocketState.Open;
    public int BufferedBytes => Math.Max(0, Volatile.Read(ref _bufferedBytes));
    public bool SupportsNativePing => false;

    public IWebProxy? ConfiguredProxy => _ws.Options.Proxy;
    public TimeSpan ConfiguredKeepAliveInterval => _ws.Options.KeepAliveInterval;

    public void Send(string text)
    {
        if (text == null) throw new ArgumentNullException(nameof(text));
        if (!IsOpen)
        {
            throw new InvalidOperationException("WebSocket is not open.");
        }

        byte[] utf8 = Utf8Strict.GetBytes(text);
        Interlocked.Add(ref _bufferedBytes, utf8.Length);
        _sendQueue.Enqueue(utf8);
        _ = PumpSendQueueAsync();
    }

    public void Ping()
    {
        // .NET Framework 4.8 ClientWebSocket has no public API to emit RFC 6455 0x9 Ping frames;
        // HubClient checks SupportsNativePing == false and uses bidirectional WebSocket liveness probing
        // alongside Options.KeepAliveInterval and Winsock TCP Keep-Alive.
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closedByClient, 1) != 0)
        {
            return;
        }
        _isOpen = false;
        DrainSendQueue();
        _ = CloseGracefullyInBackgroundAsync();
    }

    public void Terminate()
    {
        _isOpen = false;
        DrainSendQueue();
        try { _lifetimeCts.Cancel(); } catch { }
        try { _ws.Abort(); } catch { }
        ReportCloseOnce(1006, string.Empty);
        DisposeCore();
    }

    public void Dispose()
    {
        Close();
        DisposeCore();
    }

    private async Task ConnectAndRunAsync(Uri wsUrl, int handshakeTimeoutMs)
    {
        try
        {
            using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token))
            {
                if (handshakeTimeoutMs > 0)
                {
                    handshakeCts.CancelAfter(handshakeTimeoutMs);
                }
                await _ws.ConnectAsync(wsUrl, handshakeCts.Token).ConfigureAwait(false);
            }

            if (Volatile.Read(ref _closedByClient) != 0 || _lifetimeCts.IsCancellationRequested)
            {
                DisposeCore();
                return;
            }

            _isOpen = true;
            InvokeCallback(_callbacks.OnOpen);
            _ = PumpSendQueueAsync();
            await ReceiveLoopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _isOpen = false;
            DrainSendQueue();
            if (Volatile.Read(ref _closedByClient) == 0)
            {
                ReportErrorSafe(ex.Message);
                ReportCloseOnce(1006, string.Empty);
            }
            DisposeCore();
        }
    }

    private async Task PumpSendQueueAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            DrainSendQueue();
            return;
        }

        bool acquired = false;
        try
        {
            await _sendLock.WaitAsync(_lifetimeCts.Token).ConfigureAwait(false);
            acquired = true;

            int chunkMax = Math.Max(1024, _options.SendChunkBytes);
            while (_sendQueue.TryDequeue(out byte[]? message))
            {
                if (!IsOpen)
                {
                    Interlocked.Add(ref _bufferedBytes, -message.Length);
                    continue;
                }

                int remaining = message.Length;
                int offset = 0;
                try
                {
                    if (message.Length == 0)
                    {
                        await _ws.SendAsync(
                            new ArraySegment<byte>(Array.Empty<byte>()),
                            WebSocketMessageType.Text,
                            endOfMessage: true,
                            _lifetimeCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        while (offset < message.Length)
                        {
                            int count = Math.Min(chunkMax, message.Length - offset);
                            bool isEnd = offset + count >= message.Length;
                            await _ws.SendAsync(
                                new ArraySegment<byte>(message, offset, count),
                                WebSocketMessageType.Text,
                                endOfMessage: isEnd,
                                _lifetimeCts.Token).ConfigureAwait(false);
                            offset += count;
                            remaining -= count;
                            Interlocked.Add(ref _bufferedBytes, -count);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (remaining > 0)
                    {
                        Interlocked.Add(ref _bufferedBytes, -remaining);
                    }
                    DrainSendQueue();
                    if (Volatile.Read(ref _closedByClient) == 0)
                    {
                        ReportErrorSafe(ex.Message);
                        Terminate();
                    }
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            DrainSendQueue();
        }
        catch (ObjectDisposedException)
        {
            DrainSendQueue();
        }
        finally
        {
            if (acquired)
            {
                try { _sendLock.Release(); } catch { }
            }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        byte[] buffer = new byte[Math.Max(4096, _options.ReceiveBufferBytes)];
        MemoryStream? accumulator = null;

        try
        {
            while (!_lifetimeCts.IsCancellationRequested && Volatile.Read(ref _closedByClient) == 0)
            {
                var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), _lifetimeCts.Token).ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _isOpen = false;
                    int closeCode = (int?)result.CloseStatus ?? (int?)_ws.CloseStatus ?? 1005;
                    string closeReason = result.CloseStatusDescription ?? _ws.CloseStatusDescription ?? string.Empty;

                    if (_ws.State == WebSocketState.CloseReceived)
                    {
                        try
                        {
                            using var ackCts = new CancellationTokenSource(500);
                            await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, ackCts.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Best-effort close reply.
                        }
                    }

                    ReportCloseOnce(closeCode, closeReason);
                    return;
                }

                if (result.EndOfMessage && accumulator == null)
                {
                    if (result.Count > _options.MaxMessageBytes)
                    {
                        AbortOversizedMessage();
                        return;
                    }
                    string singleFrameText = Utf8Strict.GetString(buffer, 0, result.Count);
                    InvokeCallback(() => _callbacks.OnMessage(singleFrameText));
                    continue;
                }

                accumulator ??= new MemoryStream(Math.Max(buffer.Length * 2, result.Count));
                if (accumulator.Length + result.Count > _options.MaxMessageBytes)
                {
                    accumulator.Dispose();
                    accumulator = null;
                    AbortOversizedMessage();
                    return;
                }

                if (result.Count > 0)
                {
                    accumulator.Write(buffer, 0, result.Count);
                }

                if (result.EndOfMessage)
                {
                    string completeText = Utf8Strict.GetString(accumulator.GetBuffer(), 0, (int)accumulator.Length);
                    accumulator.Dispose();
                    accumulator = null;
                    InvokeCallback(() => _callbacks.OnMessage(completeText));
                }
            }
        }
        catch (Exception ex)
        {
            _isOpen = false;
            if (Volatile.Read(ref _closedByClient) == 0)
            {
                if (ex is not OperationCanceledException)
                {
                    ReportErrorSafe(ex.Message);
                }
                ReportCloseOnce(1006, string.Empty);
            }
        }
        finally
        {
            accumulator?.Dispose();
            DrainSendQueue();
            DisposeCore();
        }
    }

    private void AbortOversizedMessage()
    {
        _isOpen = false;
        ReportErrorSafe("WebSocket inbound message exceeds maximum byte limit.");
        try { _ws.Abort(); } catch { }
        ReportCloseOnce(1009, "Message too big");
    }

    private async Task CloseGracefullyInBackgroundAsync()
    {
        try
        {
            if (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(250);
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, closeCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore close errors when retiring connection.
        }
        finally
        {
            try { _lifetimeCts.Cancel(); } catch { }
            DisposeCore();
        }
    }

    private void DrainSendQueue()
    {
        while (_sendQueue.TryDequeue(out byte[]? dropped))
        {
            Interlocked.Add(ref _bufferedBytes, -dropped.Length);
        }
    }

    private void InvokeCallback(Action action)
    {
        var ctx = _options.CallbackContext;
        if (ctx != null && SynchronizationContext.Current != ctx)
        {
            ctx.Post(static s =>
            {
                try { ((Action)s!)(); } catch { }
            }, action);
        }
        else
        {
            action();
        }
    }

    private void ReportErrorSafe(string message)
    {
        if (Volatile.Read(ref _closedByClient) != 0) return;
        try { InvokeCallback(() => _callbacks.OnError(message)); } catch { }
    }

    private void ReportCloseOnce(int code, string reason)
    {
        if (Volatile.Read(ref _closedByClient) != 0) return;
        if (Interlocked.Exchange(ref _closeReported, 1) == 0)
        {
            try { InvokeCallback(() => _callbacks.OnClose(code, reason)); } catch { }
        }
    }

    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _ws.Dispose(); } catch { }
            try { _lifetimeCts.Dispose(); } catch { }
            try { _sendLock.Dispose(); } catch { }
        }
    }

    internal static void ValidateHeaderToken(string token)
    {
        for (int i = 0; i < token.Length; i++)
        {
            if (token[i] == '\r' || token[i] == '\n')
            {
                throw new ArgumentException("Bearer token must not contain CR or LF characters.");
            }
        }
    }
}

public sealed class HttpHubRestClient : IHubRestClient, IDisposable
{
    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly HttpClientHandler _handler;
    private readonly HttpClient _client;
    private readonly int _maxResponseBytes;

    public HttpHubRestClient(int maxResponseBytes = 64 * 1024 * 1024)
    {
        NetworkDefaults.ConfigureProcessWide();
        _maxResponseBytes = maxResponseBytes;
        _handler = new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            Proxy = null,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _client = new HttpClient(_handler, disposeHandler: true)
        {
            // Per-request timeout and generation cancellation are managed by HubClient.RequestJsonAsync.
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public bool HandlerUsesProxy => _handler.UseProxy;

    public async Task<JsonObject> SendJsonAsync(
        Uri url,
        string method,
        string? bearerToken,
        CancellationToken cancellationToken)
    {
        if (url == null) throw new ArgumentNullException(nameof(url));
        if (string.IsNullOrWhiteSpace(method)) throw new ArgumentNullException(nameof(method));

        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (DeviceBinding.Active is { } device)
        {
            request.Headers.Add("Authorization", device.Sign(url, method));
        }
        else if (!string.IsNullOrEmpty(bearerToken))
        {
            ClientWebSocketSocket.ValidateHeaderToken(bearerToken!);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        using var response = await _client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        var body = await ReadBoundedBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            string rawBody = Utf8Strict.GetString(body.Array!, body.Offset, body.Count);
            string? detail = null;
            try
            {
                var errObj = JsonLite.ParseObject(rawBody);
                detail = errObj.GetStringOrNull("error") ?? errObj.GetStringOrNull("message");
            }
            catch
            {
                // Non-JSON error body.
            }
            throw new HubHttpException(
                response.StatusCode,
                !string.IsNullOrEmpty(detail) ? detail! : $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        return JsonLite.ParseObjectUtf8(body);
    }

    private async Task<ArraySegment<byte>> ReadBoundedBodyAsync(HttpContent? content, CancellationToken cancellationToken)
    {
        if (content == null)
        {
            return new ArraySegment<byte>(new byte[] { (byte)'{', (byte)'}' });
        }
        long? contentLength = content.Headers.ContentLength;
        if (contentLength.HasValue && contentLength.Value > _maxResponseBytes)
        {
            throw new IOException("HTTP response exceeds maximum byte limit.");
        }

        using var stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
        // Hub JSON has a byte length. Avoid retaining each intermediate
        // large array while the history response grows through LOH size classes.
        using var ms = new MemoryStream(contentLength.HasValue ? (int)contentLength.Value : 0);
        byte[] buffer = new byte[16 * 1024];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            if (ms.Length + read > _maxResponseBytes)
            {
                throw new IOException("HTTP response exceeds maximum byte limit.");
            }
            ms.Write(buffer, 0, read);
        }

        return new ArraySegment<byte>(ms.GetBuffer(), 0, (int)ms.Length);
    }

    public void Dispose()
    {
        _client.Dispose();
    }
}
