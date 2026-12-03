using System;
using System.Collections.Generic;
using System.Text;

namespace ClipboardSync.Core;

public sealed record ClipboardSourceInfo(
    string Platform = "win32",
    long OwnerHwnd = 0,
    int OwnerPid = 0,
    string? ProcessName = null,
    string? AppName = null,
    string? Name = null,
    string? BundleId = null,
    string? Title = null,
    string? ClassName = null)
{
    public string? GetField(string fieldName) => fieldName switch
    {
        "processName" => ProcessName,
        "appName" => AppName,
        "name" => Name,
        "bundleId" => BundleId,
        "title" => Title,
        "className" => ClassName,
        _ => null
    };
}

public sealed record SourceSuggestion(
    string Id,
    string Label,
    string? Pattern = null,
    string Detail = "",
    bool Unknown = false);

public sealed record ObservedClipboardSourceEvent(
    ClipboardSourceInfo Source,
    string ContentType,
    string Hash,
    string CapturedAt);

public static class SourceIgnorePolicy
{
    private static readonly string[] SourceFields =
    {
        "processName",
        "appName",
        "name",
        "bundleId",
        "title",
        "className"
    };

    public static List<string> NormalizeIgnoredSourcePatterns(IEnumerable<string?>? items)
    {
        var result = new List<string>();
        if (items == null)
        {
            return result;
        }
        foreach (var item in items)
        {
            var trimmed = (item ?? string.Empty).Trim().ToLowerInvariant();
            if (trimmed.Length > 0)
            {
                result.Add(trimmed);
            }
        }
        return result;
    }

    public static List<string> NormalizeIgnoredSourcePatterns(string? newlineText)
    {
        if (string.IsNullOrEmpty(newlineText))
        {
            return new List<string>();
        }
        var lines = newlineText!.Replace("\r\n", "\n").Split('\n');
        return NormalizeIgnoredSourcePatterns((IEnumerable<string?>)lines);
    }

    public static bool SourceMatchesIgnoredPatterns(ClipboardSourceInfo? source, IEnumerable<string?>? patterns)
    {
        var normalized = NormalizeIgnoredSourcePatterns(patterns);
        if (source == null || normalized.Count == 0)
        {
            return false;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < SourceFields.Length; i++)
        {
            var val = source.GetField(SourceFields[i]);
            if (!string.IsNullOrWhiteSpace(val))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(val!.ToLowerInvariant());
            }
        }

        if (sb.Length == 0)
        {
            return false;
        }

        string haystack = sb.ToString();
        for (int i = 0; i < normalized.Count; i++)
        {
            if (haystack.IndexOf(normalized[i], StringComparison.Ordinal) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    public static bool HasSourceIdentity(ClipboardSourceInfo? source)
    {
        if (source == null)
        {
            return false;
        }
        for (int i = 0; i < SourceFields.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(source.GetField(SourceFields[i])))
            {
                return true;
            }
        }
        return false;
    }

    public static bool ShouldIgnoreLocalClipboardSource(ClipboardSourceInfo? source, ClientSettings? settings)
    {
        if (!HasSourceIdentity(source))
        {
            return settings?.IgnoreUnknownSource == true;
        }
        return SourceMatchesIgnoredPatterns(source, settings?.IgnoredSourcePatterns);
    }
}

public static class SourceSuggestionBuilder
{
    private static readonly (string Field, string Label)[] Candidates =
    {
        ("appName", "应用"),
        ("processName", "进程"),
        ("name", "名称"),
        ("bundleId", "标识"),
        ("title", "窗口"),
        ("className", "窗口类")
    };

    public static SourceSuggestion BuildForUi(ClipboardSourceInfo? source)
    {
        if (!SourceIgnorePolicy.HasSourceIdentity(source))
        {
            return new SourceSuggestion(
                Id: "unknown-source",
                Label: "未知复制来源",
                Pattern: null,
                Detail: "系统没有提供写入剪贴板的进程",
                Unknown: true);
        }

        for (int i = 0; i < Candidates.Length; i++)
        {
            var (field, _) = Candidates[i];
            var value = (source!.GetField(field) ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                continue;
            }
            string id = $"{field.ToLowerInvariant()}:{value.ToLowerInvariant()}";
            string detail = BuildUniqueDetails(source, field, value);
            return new SourceSuggestion(
                Id: id,
                Label: value,
                Pattern: value,
                Detail: detail,
                Unknown: false);
        }

        return new SourceSuggestion(Id: string.Empty, Label: string.Empty);
    }

    public static List<SourceSuggestion> MergeRecent(
        IReadOnlyList<SourceSuggestion>? recent,
        ClipboardSourceInfo? source,
        int limit = 8)
    {
        var suggestion = BuildForUi(source);
        if (string.IsNullOrEmpty(suggestion.Pattern))
        {
            return recent == null ? new List<SourceSuggestion>() : new List<SourceSuggestion>(recent);
        }
        var next = new List<SourceSuggestion>(Math.Min(limit, (recent?.Count ?? 0) + 1))
        {
            suggestion
        };
        if (recent != null)
        {
            for (int i = 0; i < recent.Count && next.Count < limit; i++)
            {
                if (!string.Equals(recent[i].Id, suggestion.Id, StringComparison.Ordinal))
                {
                    next.Add(recent[i]);
                }
            }
        }
        return next;
    }

    private static string BuildUniqueDetails(ClipboardSourceInfo source, string primaryField, string primaryValue)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { primaryValue.ToLowerInvariant() };
        var parts = new List<string>(2);
        for (int i = 0; i < Candidates.Length; i++)
        {
            var (field, label) = Candidates[i];
            if (field == primaryField) continue;
            var val = (source.GetField(field) ?? string.Empty).Trim();
            if (val.Length == 0) continue;
            if (!seen.Add(val.ToLowerInvariant())) continue;
            parts.Add($"{label}：{val}");
            if (parts.Count >= 2) break;
        }
        return string.Join(" · ", parts);
    }
}
