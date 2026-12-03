using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipboardSync.Core;

public sealed class HubUrlValidationException : ArgumentException
{
    public HubUrlValidationException(string message) : base(message)
    {
    }
}

public static class HubEndpoints
{
    private static readonly Regex SchemePrefixRegex = new(
        @"^[A-Za-z][A-Za-z0-9+.-]*://",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string NormalizeHubUrl(string? value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            throw new HubUrlValidationException("Hub 地址无效");
        }

        string withScheme = SchemePrefixRegex.IsMatch(trimmed) ? trimmed : "http://" + trimmed;
        if (!Uri.TryCreate(withScheme, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            throw new HubUrlValidationException("Hub 地址无效");
        }

        string scheme = uri.Scheme.ToLowerInvariant();
        if (scheme != "http" && scheme != "https")
        {
            throw new HubUrlValidationException("Hub 地址必须是 http 或 https");
        }

        var builder = new UriBuilder(uri)
        {
            Scheme = scheme,
            Query = string.Empty,
            Fragment = string.Empty
        };

        string path = builder.Path ?? string.Empty;
        while (path.EndsWith("/", StringComparison.Ordinal))
        {
            path = path.Substring(0, path.Length - 1);
        }
        builder.Path = path;

        // Avoid redundant :80 / :443 when default port is used.
        if ((scheme == "http" && builder.Port == 80) || (scheme == "https" && builder.Port == 443))
        {
            builder.Port = -1;
        }

        string normalized = builder.Uri.AbsoluteUri;
        if (normalized.EndsWith("/", StringComparison.Ordinal))
        {
            normalized = normalized.Substring(0, normalized.Length - 1);
        }
        return normalized;
    }

    public static Uri BuildUrl(
        string hubUrl,
        string path,
        IReadOnlyList<(string Key, string Value)>? query = null,
        bool webSocket = false)
    {
        string normalized = NormalizeHubUrl(hubUrl);
        var baseUri = new Uri(normalized, UriKind.Absolute);
        string scheme = baseUri.Scheme.ToLowerInvariant();
        if (webSocket)
        {
            scheme = scheme == "https" ? "wss" : "ws";
        }

        var sb = new StringBuilder(normalized.Length + 64);
        sb.Append(scheme).Append("://").Append(baseUri.Authority);
        if (!path.StartsWith("/", StringComparison.Ordinal))
        {
            sb.Append('/');
        }
        sb.Append(path);

        if (query != null && query.Count > 0)
        {
            sb.Append('?');
            for (int i = 0; i < query.Count; i++)
            {
                if (i > 0) sb.Append('&');
                sb.Append(Uri.EscapeDataString(query[i].Key));
                sb.Append('=');
                sb.Append(Uri.EscapeDataString(query[i].Value ?? string.Empty));
            }
        }

        return new Uri(sb.ToString(), UriKind.Absolute);
    }

    public static Uri WebSocketUrlFor(string hubUrl, string deviceId, string? deviceName)
    {
        return BuildUrl(
            hubUrl,
            "/v1/ws",
            new[]
            {
                ("deviceId", deviceId ?? string.Empty),
                ("deviceName", deviceName ?? string.Empty)
            },
            webSocket: true);
    }
}

public enum HubInboundKind
{
    Invalid,
    Unknown,
    Devices,
    Config,
    ClipboardUpdate,
    Ack,
    HistoryCleared,
    ReceiverPolicyUpdated,
    Error
}

public sealed record HubInboundMessage(
    HubInboundKind Kind,
    IReadOnlyList<Device>? Devices = null,
    HubConfig? Config = null,
    ClipboardEvent? Clipboard = null,
    ClipboardAck? Ack = null,
    int? PolicyRevision = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public static class HubProtocol
{
    public static string SerializeReceiverPolicy(ReceiverPolicy policy, int revision)
    {
        var obj = new JsonObject();
        obj.Set("type", JsonValue.FromString("client.receiver-policy"));
        obj.Set("policy", JsonValue.FromObject(policy.ToJson()));
        obj.Set("policyRevision", JsonValue.FromNumber(revision));
        return JsonLite.SerializeObject(obj, indented: false);
    }

    /// <summary>
    /// Serializes clipboard.update. Strictly omits clientEventId and targetDeviceIds when absent (never writes null).
    /// </summary>
    public static string SerializeClipboardUpdate(
        ClipboardSnapshot snapshot,
        string? clientEventId = null,
        IReadOnlyList<string>? targetDeviceIds = null)
    {
        var obj = new JsonObject();
        obj.Set("type", JsonValue.FromString("clipboard.update"));
        obj.Set("contentType", JsonValue.FromString(snapshot.ContentType));
        obj.Set("encoding", JsonValue.FromString(snapshot.Encoding));
        obj.Set("content", JsonValue.FromString(snapshot.Content));

        if (!string.IsNullOrEmpty(clientEventId))
        {
            obj.Set("clientEventId", JsonValue.FromString(clientEventId));
        }

        if (targetDeviceIds != null)
        {
            var targets = new List<JsonValue>(targetDeviceIds.Count);
            for (int i = 0; i < targetDeviceIds.Count; i++)
            {
                targets.Add(JsonValue.FromString(targetDeviceIds[i]));
            }
            obj.Set("targetDeviceIds", JsonValue.FromArray(targets));
        }

        return JsonLite.SerializeObject(obj, indented: false);
    }

    public static HubInboundMessage ParseInbound(string rawText)
    {
        JsonValue parsed;
        try
        {
            parsed = JsonLite.Parse(rawText);
        }
        catch (JsonFormatException)
        {
            return new HubInboundMessage(HubInboundKind.Invalid);
        }

        if (parsed.Kind != JsonKind.Object)
        {
            return new HubInboundMessage(HubInboundKind.Invalid);
        }

        var obj = parsed.AsObject();
        var type = obj.GetStringOrNull("type");
        switch (type)
        {
            case "hub.devices":
            {
                var devices = new List<Device>();
                var arr = obj.GetArrayOrNull("devices");
                if (arr != null)
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        var d = Device.FromJson(arr[i]);
                        if (d != null) devices.Add(d);
                    }
                }
                return new HubInboundMessage(HubInboundKind.Devices, Devices: devices);
            }

            case "hub.config":
                return new HubInboundMessage(HubInboundKind.Config, Config: HubConfig.FromJson(obj));

            case "clipboard.update":
            {
                var id = obj.GetStringOrNull("id");
                var sourceDeviceId = obj.GetStringOrNull("sourceDeviceId");
                var clientEventId = obj.GetStringOrNull("clientEventId");
                var evt = ClipboardEvent.FromJson(obj);
                if (string.IsNullOrEmpty(id))
                {
                    // Old Hubs used an unpersisted clipboard.update as a duplicate acknowledgement.
                    return new HubInboundMessage(
                        HubInboundKind.Ack,
                        Ack: new ClipboardAck(
                            ClientEventId: clientEventId,
                            Id: null,
                            Status: "duplicate",
                            SourceDeviceId: sourceDeviceId,
                            LegacyEchoEvent: evt,
                            IsLegacyUnpersisted: true));
                }
                if (evt == null)
                {
                    // Test-only minimal event stub (e.g. { type: 'clipboard.update', id: 'stored' }).
                    evt = new ClipboardEvent(
                        Type: "clipboard.update",
                        Id: id,
                        SourceDeviceId: sourceDeviceId,
                        ClientEventId: clientEventId,
                        ContentType: obj.GetStringOrNull("contentType") ?? "text/plain",
                        Encoding: obj.GetStringOrNull("encoding") ?? "utf8",
                        Content: obj.GetStringOrNull("content") ?? string.Empty);
                }
                return new HubInboundMessage(HubInboundKind.ClipboardUpdate, Clipboard: evt);
            }

            case "clipboard.ack":
                return new HubInboundMessage(
                    HubInboundKind.Ack,
                    Ack: new ClipboardAck(
                        ClientEventId: obj.GetStringOrNull("clientEventId"),
                        Id: obj.GetStringOrNull("id"),
                        Status: obj.GetStringOrNull("status")));

            case "hub.history-cleared":
                return new HubInboundMessage(HubInboundKind.HistoryCleared);

            case "hub.receiver-policy-updated":
                return new HubInboundMessage(
                    HubInboundKind.ReceiverPolicyUpdated,
                    PolicyRevision: obj.GetIntOrNull("policyRevision"));

            case "error":
                return new HubInboundMessage(
                    HubInboundKind.Error,
                    ErrorCode: obj.GetStringOrNull("code"),
                    ErrorMessage: obj.GetStringOrNull("message"));

            default:
                return new HubInboundMessage(HubInboundKind.Unknown);
        }
    }
}
