using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ClipboardSync.Core;

/// <summary>Per-device list boundary. Never stores clipboard contents or modifies Hub history.</summary>
internal sealed class LocalHistory
{
    private readonly string _path;

    public LocalHistory(string directory, ClientSettings settings)
    {
        string scope = Hashing.Sha256Hex(Hashing.EncodeUtf8(settings.HubUrl + "\n" + settings.DeviceId));
        _path = Path.Combine(directory, "history-cleared-" + scope + ".json");
    }

    public void ClearThrough(ClipboardEvent last)
    {
        if (string.IsNullOrEmpty(last.Id) || string.IsNullOrEmpty(last.CreatedAt))
            throw new InvalidDataException("Missing history marker");
        var obj = new JsonObject();
        obj.Set("id", JsonValue.FromString(last.Id!));
        obj.Set("createdAt", JsonValue.FromString(last.CreatedAt!));
        string pending = _path + ".new";
        File.WriteAllBytes(pending, JsonLite.SerializeToUtf8Bytes(JsonValue.FromObject(obj)));
        if (File.Exists(_path)) File.Replace(pending, _path, null);
        else File.Move(pending, _path);
    }

    public IReadOnlyList<ClipboardEvent> Visible(IReadOnlyList<ClipboardEvent> events)
    {
        if (events.Count == 0 || !File.Exists(_path)) return events;
        var obj = JsonLite.ParseObject(File.ReadAllText(_path));
        string? id = obj.GetStringOrNull("id"), createdAt = obj.GetStringOrNull("createdAt");
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(createdAt))
            throw new InvalidDataException("Invalid history marker");

        // Oldest first. ID preserves order even when two events share a millisecond.
        for (int i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].Id == id) return events.Skip(i + 1).ToArray();
        }
        // The marker may be outside the current page or hidden by a receive rule.
        // Hub timestamps are UTC ISO strings, independent of this computer's clock.
        return events.Where(evt => string.CompareOrdinal(evt.CreatedAt, createdAt) > 0).ToArray();
    }
}
