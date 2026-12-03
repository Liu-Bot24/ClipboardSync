using System;
using System.Collections.Generic;
using System.Drawing;
using ClipboardSync.Core;

namespace ClipboardSync.Platform;

/// <summary>
/// Bounded LRU cache for history list thumbnails (160px max edge) and tray menu icons.
/// Explicitly disposes evicted GDI+ Bitmaps and safely returns null for undecodable or missing-codec payloads.
/// </summary>
public sealed class ThumbnailCache : IDisposable
{
    public const int DefaultHistoryThumbnailEdge = 160;
    public const int DefaultMenuIconEdge = 18;
    public const int DefaultMinCapacity = 120;

    private sealed class Entry
    {
        public required string Key { get; init; }
        public required Bitmap Image { get; init; }
    }

    private readonly object _sync = new();
    private readonly IWicDecodeBackend _decoder;
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private int _maxEntries;
    private bool _disposed;

    public ThumbnailCache(int initialCapacity = DefaultMinCapacity, IWicDecodeBackend? decoder = null)
    {
        _maxEntries = Math.Max(1, initialCapacity);
        _decoder = decoder ?? WicDecoder.Default;
    }

    public int Count
    {
        get { lock (_sync) return _map.Count; }
    }

    public int Capacity
    {
        get { lock (_sync) return _maxEntries; }
    }

    public void EnsureMinimumCapacity(int visibleEntryCount)
    {
        lock (_sync)
        {
            if (visibleEntryCount > _maxEntries)
            {
                _maxEntries = visibleEntryCount;
            }
        }
    }

    public static string? BuildCacheKey(ClipboardEvent? evt, int maxEdge)
    {
        if (evt == null) return null;
        string? identity = !string.IsNullOrEmpty(evt.Id) ? evt.Id : evt.Sha256;
        if (string.IsNullOrEmpty(identity)) return null;
        return $"{identity}\u001f{evt.ContentType}\u001f{maxEdge}";
    }

    public Bitmap? GetOrCreate(ClipboardEvent? evt, int maxEdge = DefaultHistoryThumbnailEdge)
    {
        if (evt == null || !evt.IsImage || evt.Encoding != "base64" || maxEdge <= 0)
        {
            return null;
        }

        string? key = BuildCacheKey(evt, maxEdge);
        if (key != null)
        {
            lock (_sync)
            {
                if (_disposed) return null;
                if (_map.TryGetValue(key, out var existingNode))
                {
                    _lru.Remove(existingNode);
                    _lru.AddLast(existingNode);
                    return existingNode.Value.Image;
                }
            }
        }

        if (string.IsNullOrEmpty(evt.Content))
        {
            return null;
        }

        int maxEncodedLength = ((ImageHeaderParser.MaxImageBytes + 2) / 3) * 4;
        if (evt.Content!.Length > maxEncodedLength)
        {
            return null;
        }

        byte[] decodedBytes;
        try
        {
            decodedBytes = Convert.FromBase64String(evt.Content);
        }
        catch (FormatException)
        {
            return null;
        }

        Bitmap thumbnail;
        try
        {
            thumbnail = _decoder.DecodeScaledThumbnail(decodedBytes, evt.ContentType, maxEdge);
        }
        catch
        {
            // Missing WebP codec, invalid image header, or corrupt payload -> caller renders "Image" placeholder.
            return null;
        }

        if (key == null)
        {
            return thumbnail;
        }

        List<Bitmap>? toDispose = null;
        lock (_sync)
        {
            if (_disposed)
            {
                thumbnail.Dispose();
                return null;
            }

            if (_map.TryGetValue(key, out var raceWinner))
            {
                thumbnail.Dispose();
                _lru.Remove(raceWinner);
                _lru.AddLast(raceWinner);
                return raceWinner.Value.Image;
            }

            var node = new LinkedListNode<Entry>(new Entry { Key = key, Image = thumbnail });
            _lru.AddLast(node);
            _map[key] = node;

            while (_map.Count > _maxEntries && _lru.First != null)
            {
                var victim = _lru.First;
                _lru.RemoveFirst();
                _map.Remove(victim.Value.Key);
                toDispose ??= new List<Bitmap>();
                toDispose.Add(victim.Value.Image);
            }
        }

        if (toDispose != null)
        {
            for (int i = 0; i < toDispose.Count; i++)
            {
                try { toDispose[i].Dispose(); } catch { }
            }
        }

        return thumbnail;
    }

    public void Clear()
    {
        List<Bitmap> snapshot;
        lock (_sync)
        {
            snapshot = new List<Bitmap>(_lru.Count);
            foreach (var entry in _lru)
            {
                snapshot.Add(entry.Image);
            }
            _lru.Clear();
            _map.Clear();
        }

        for (int i = 0; i < snapshot.Count; i++)
        {
            try { snapshot[i].Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Clear();
    }
}
