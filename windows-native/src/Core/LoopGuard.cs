using System;
using System.Collections.Generic;

namespace ClipboardSync.Core;

public sealed class ClipboardLoopGuard
{
    private readonly long _suppressMs;
    private readonly Func<long> _now;
    private readonly Dictionary<string, long> _applied = new(StringComparer.Ordinal);

    public ClipboardLoopGuard(long suppressMs = 2_000, Func<long>? now = null)
    {
        _suppressMs = suppressMs;
        _now = now ?? DefaultNow;
    }

    public int AppliedCount => _applied.Count;

    public void PruneExpired(long? nowOverride = null)
    {
        long now = nowOverride ?? _now();
        List<string>? expired = null;
        foreach (var kv in _applied)
        {
            if (now - kv.Value > _suppressMs)
            {
                expired ??= new List<string>();
                expired.Add(kv.Key);
            }
        }
        if (expired != null)
        {
            for (int i = 0; i < expired.Count; i++)
            {
                _applied.Remove(expired[i]);
            }
        }
    }

    public void Reset() => _applied.Clear();

    public void MarkApplied(string hash)
    {
        long now = _now();
        PruneExpired(now);
        _applied[hash] = now;
    }

    public bool ShouldSuppress(string hash)
    {
        PruneExpired();
        if (!_applied.TryGetValue(hash, out long appliedAt))
        {
            return false;
        }
        _applied.Remove(hash);
        return _now() - appliedAt <= _suppressMs;
    }

    private static long DefaultNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
