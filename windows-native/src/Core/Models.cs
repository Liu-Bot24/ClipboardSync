using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipboardSync.Core;

public enum RuleColumn
{
    Send,
    Receive
}

public sealed record DeviceRule(bool? Send = null, bool? Receive = null)
{
    public bool? Get(RuleColumn column) => column == RuleColumn.Send ? Send : Receive;

    public DeviceRule With(RuleColumn column, bool? value) =>
        column == RuleColumn.Send ? this with { Send = value } : this with { Receive = value };

    public JsonObject ToJson()
    {
        var obj = new JsonObject();
        if (Send.HasValue) obj.Set("send", JsonValue.FromBool(Send.Value));
        if (Receive.HasValue) obj.Set("receive", JsonValue.FromBool(Receive.Value));
        return obj;
    }

    public static DeviceRule? FromJson(JsonValue? val)
    {
        if (val == null || val.Kind != JsonKind.Object)
        {
            return null;
        }
        var obj = val.AsObject();
        return new DeviceRule(obj.GetBoolOrNull("send"), obj.GetBoolOrNull("receive"));
    }
}

public sealed record Device(
    string DeviceId,
    string? DeviceName = null,
    string? Ip = null,
    string? ConnectedAt = null)
{
    public static Device? FromJson(JsonValue? val)
    {
        if (val == null || val.Kind != JsonKind.Object)
        {
            return null;
        }
        var obj = val.AsObject();
        var id = obj.GetStringOrNull("deviceId");
        if (id == null || id.Length == 0)
        {
            return null;
        }
        return new Device(
            id,
            obj.GetStringOrNull("deviceName"),
            obj.GetStringOrNull("ip"),
            obj.GetStringOrNull("connectedAt"));
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject();
        obj.Set("deviceId", JsonValue.FromString(DeviceId));
        if (DeviceName != null) obj.Set("deviceName", JsonValue.FromString(DeviceName));
        if (Ip != null) obj.Set("ip", JsonValue.FromString(Ip));
        if (ConnectedAt != null) obj.Set("connectedAt", JsonValue.FromString(ConnectedAt));
        return obj;
    }
}

public sealed record HubConfig(
    bool ReceiverPolicyRevision = false,
    int? HistoryDisplayLimit = null,
    int? MaxHistoryEntries = null)
{
    public static HubConfig FromJson(JsonObject obj)
    {
        return new HubConfig(
            ReceiverPolicyRevision: obj.GetBoolOrNull("receiverPolicyRevision") == true,
            HistoryDisplayLimit: obj.GetIntOrNull("historyDisplayLimit"),
            MaxHistoryEntries: obj.GetIntOrNull("maxHistoryEntries"));
    }
}

public sealed record ClipboardSnapshot(
    string ContentType,
    string Encoding,
    string Content,
    int ByteLength,
    string Hash,
    string? PixelHash = null)
{
    public static ClipboardSnapshot FromText(string? text)
    {
        var content = text ?? string.Empty;
        var bytes = Hashing.EncodeUtf8(content);
        return new ClipboardSnapshot(
            ContentType: "text/plain",
            Encoding: "utf8",
            Content: content,
            ByteLength: bytes.Length,
            Hash: Hashing.Sha256Hex(bytes));
    }

    public static ClipboardSnapshot FromPng(byte[] pngBytes, string? pixelHash = null)
    {
        if (pngBytes == null) throw new ArgumentNullException(nameof(pngBytes));
        var content = Convert.ToBase64String(pngBytes);
        return new ClipboardSnapshot(
            ContentType: "image/png",
            Encoding: "base64",
            Content: content,
            ByteLength: pngBytes.Length,
            Hash: Hashing.Sha256Hex(pngBytes),
            PixelHash: pixelHash);
    }

    public ClipboardEvent ToEvent(string? sourceDeviceId = null, string? sourceIp = null, string? id = null) =>
        new(
            Type: "clipboard.update",
            Id: id,
            Sequence: null,
            CreatedAt: null,
            SourceDeviceId: sourceDeviceId,
            SourceIp: sourceIp,
            ClientEventId: null,
            ContentType: ContentType,
            Encoding: Encoding,
            Content: Content,
            ByteLength: ByteLength,
            Sha256: Hash,
            TargetDeviceIds: null,
            PixelHash: PixelHash);
}

public sealed record ClipboardEvent(
    string Type = "clipboard.update",
    string? Id = null,
    int? Sequence = null,
    string? CreatedAt = null,
    string? SourceDeviceId = null,
    string? SourceIp = null,
    string? ClientEventId = null,
    string ContentType = "text/plain",
    string Encoding = "utf8",
    string? Content = "",
    int? ByteLength = null,
    string? Sha256 = null,
    IReadOnlyList<string>? TargetDeviceIds = null,
    string? PixelHash = null,
    bool IsContentEvicted = false)
{
    public bool IsText => ContentType == "text/plain";
    public bool IsImage => ContentType != null && ContentType.StartsWith("image/", StringComparison.Ordinal);

    public ClipboardEvent EvictContent() =>
        this with { Content = null, IsContentEvicted = true };

    public static ClipboardEvent? FromJson(JsonObject obj)
    {
        var contentType = obj.GetStringOrNull("contentType");
        var encoding = obj.GetStringOrNull("encoding");
        var content = obj.GetStringOrNull("content");
        if (contentType == null || encoding == null || content == null)
        {
            return null;
        }

        IReadOnlyList<string>? targets = null;
        var rawTargets = obj.GetArrayOrNull("targetDeviceIds");
        if (rawTargets != null)
        {
            var list = new List<string>(rawTargets.Count);
            for (int i = 0; i < rawTargets.Count; i++)
            {
                if (rawTargets[i].Kind == JsonKind.String)
                {
                    list.Add(rawTargets[i].AsString());
                }
            }
            targets = list;
        }

        return new ClipboardEvent(
            Type: obj.GetStringOrNull("type") ?? "clipboard.update",
            Id: obj.GetStringOrNull("id"),
            Sequence: obj.GetIntOrNull("sequence"),
            CreatedAt: obj.GetStringOrNull("createdAt"),
            SourceDeviceId: obj.GetStringOrNull("sourceDeviceId"),
            SourceIp: obj.GetStringOrNull("sourceIp"),
            ClientEventId: obj.GetStringOrNull("clientEventId"),
            ContentType: contentType,
            Encoding: encoding,
            Content: content,
            ByteLength: obj.GetIntOrNull("byteLength"),
            Sha256: obj.GetStringOrNull("sha256"),
            TargetDeviceIds: targets);
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject();
        obj.Set("type", JsonValue.FromString(Type));
        if (Id != null) obj.Set("id", JsonValue.FromString(Id));
        if (Sequence.HasValue) obj.Set("sequence", JsonValue.FromNumber(Sequence.Value));
        if (CreatedAt != null) obj.Set("createdAt", JsonValue.FromString(CreatedAt));
        if (SourceDeviceId != null) obj.Set("sourceDeviceId", JsonValue.FromString(SourceDeviceId));
        if (SourceIp != null) obj.Set("sourceIp", JsonValue.FromString(SourceIp));
        if (!string.IsNullOrEmpty(ClientEventId)) obj.Set("clientEventId", JsonValue.FromString(ClientEventId));
        obj.Set("contentType", JsonValue.FromString(ContentType));
        obj.Set("encoding", JsonValue.FromString(Encoding));
        if (Content != null) obj.Set("content", JsonValue.FromString(Content));
        if (ByteLength.HasValue) obj.Set("byteLength", JsonValue.FromNumber(ByteLength.Value));
        if (Sha256 != null) obj.Set("sha256", JsonValue.FromString(Sha256));
        if (TargetDeviceIds != null)
        {
            var arr = new List<JsonValue>(TargetDeviceIds.Count);
            for (int i = 0; i < TargetDeviceIds.Count; i++)
            {
                arr.Add(JsonValue.FromString(TargetDeviceIds[i]));
            }
            obj.Set("targetDeviceIds", JsonValue.FromArray(arr));
        }
        return obj;
    }
}

public sealed record ClipboardAck(
    string? ClientEventId = null,
    string? Id = null,
    string? Status = null,
    string? SourceDeviceId = null,
    ClipboardEvent? LegacyEchoEvent = null,
    bool IsLegacyUnpersisted = false);

public static class Hashing
{
    // Matches Node's Buffer.from(text, 'utf8'), including replacement of lone surrogates.
    private static readonly UTF8Encoding Utf8Lax = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
    private static readonly char[] HexChars = "0123456789abcdef".ToCharArray();

    public static byte[] EncodeUtf8(string? text) =>
        string.IsNullOrEmpty(text) ? Array.Empty<byte>() : Utf8Lax.GetBytes(text);

    public static byte[] DecodedBytesFor(string contentType, string? content)
    {
        var raw = content ?? string.Empty;
        if (contentType == "text/plain")
        {
            return EncodeUtf8(raw);
        }
        if (raw.Length == 0)
        {
            return Array.Empty<byte>();
        }
        try
        {
            return Convert.FromBase64String(raw);
        }
        catch (FormatException)
        {
            // Permissive fallback matching Node's Buffer.from(str, 'base64') for non-padded or arbitrary test strings.
            return DecodeBase64Permissive(raw);
        }
    }

    public static int SnapshotByteLength(ClipboardSnapshot snapshot) =>
        snapshot.ByteLength >= 0 ? snapshot.ByteLength : DecodedBytesFor(snapshot.ContentType, snapshot.Content).Length;

    // Always hashes the received content bytes, matching src/client/clipboard-content.js:hashEventPayload.
    public static string HashEventPayload(ClipboardEvent evt) =>
        Sha256Hex(DecodedBytesFor(evt.ContentType, evt.Content));

    public static string Sha256Hex(byte[] bytes) => Sha256Hex(bytes, null);

    internal static string Sha256Hex(byte[] bytes, byte[]? prefix)
    {
        using var sha = new SHA256Cng();
        if (prefix != null) sha.TransformBlock(prefix, 0, prefix.Length, null, 0);
        var digest = sha.ComputeHash(bytes);
        var chars = new char[digest.Length * 2];
        for (int i = 0; i < digest.Length; i++)
        {
            byte b = digest[i];
            chars[i * 2] = HexChars[b >> 4];
            chars[i * 2 + 1] = HexChars[b & 0xF];
        }
        return new string(chars);
    }

    private static byte[] DecodeBase64Permissive(string input)
    {
        var sb = new StringBuilder(input.Length + 4);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '+' || c == '/')
            {
                sb.Append(c);
            }
            else if (c == '-' || c == '_')
            {
                sb.Append(c == '-' ? '+' : '/');
            }
        }
        int rem = sb.Length % 4;
        if (rem == 1)
        {
            sb.Length -= 1;
        }
        else if (rem > 1)
        {
            sb.Append('=', 4 - rem);
        }
        if (sb.Length == 0)
        {
            return Array.Empty<byte>();
        }
        try
        {
            return Convert.FromBase64String(sb.ToString());
        }
        catch (FormatException)
        {
            return Array.Empty<byte>();
        }
    }
}

public static class DeviceIdentity
{
    private static readonly Regex ValidIdRegex = new(@"\A[A-Za-z0-9_.-]{1,64}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsValidId(string? value) =>
        !string.IsNullOrEmpty(value) && ValidIdRegex.IsMatch(value);

    public static string SanitizeId(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "device";
        }
        var sb = new StringBuilder(Math.Min(64, value!.Length));
        for (int i = 0; i < value.Length && sb.Length < 64; i++)
        {
            char c = value[i];
            bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '.' || c == '-';
            sb.Append(ok ? c : '-');
        }
        var result = sb.ToString();
        return result.Length == 0 ? "device" : result;
    }

    public static string RandomIdFor(string? deviceName, Guid? uuid = null)
    {
        string suffix = (uuid ?? Guid.NewGuid()).ToString("D").ToLowerInvariant();
        string sanitized = SanitizeId(deviceName);
        int maxPrefix = Math.Max(0, 64 - suffix.Length - 1);
        string prefix = sanitized.Length > maxPrefix ? sanitized.Substring(0, maxPrefix) : sanitized;
        if (prefix.Length == 0)
        {
            prefix = "device";
        }
        return $"{prefix}-{suffix}";
    }

    public static string SanitizeName(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }
        var sb = new StringBuilder(Math.Min(80, value!.Length));
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\r' || c == '\n' || c == '\t')
            {
                continue;
            }
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                if (sb.Length + 2 > 80)
                {
                    break;
                }
                sb.Append(c);
                sb.Append(value[++i]);
                continue;
            }
            if (sb.Length + 1 > 80)
            {
                break;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }
}

public static class ClipboardPreview
{
    public static string Format(ClipboardEvent evt, int maxLength = 42, string language = I18n.DefaultLanguage)
    {
        if (evt.ContentType == "text/plain")
        {
            var text = evt.Content ?? string.Empty;
            int prefixLength = maxLength > 0 ? Math.Max(128, 2 * maxLength) : text.Length;
            string slice = prefixLength < text.Length ? text.Substring(0, prefixLength) : text;
            string compact = I18n.CollapseWhitespace(slice);
            if (compact.Length <= maxLength && prefixLength < text.Length)
            {
                compact = I18n.CollapseWhitespace(text);
            }
            if (compact.Length == 0)
            {
                return I18n.T(language, "history.emptyText");
            }
            return maxLength > 0 && compact.Length > maxLength
                ? compact.Substring(0, maxLength - 1) + "..."
                : compact;
        }
        return I18n.T(language, "history.image");
    }
}
