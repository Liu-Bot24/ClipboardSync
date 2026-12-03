using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using ClipboardSync.Platform;

namespace ClipboardSync.Core;

public interface IClipboardImageData
{
    bool IsEmpty { get; }
    ImageDimensions? GetSize();
    byte[]? ToBitmapBgra();
    byte[] ToPng();
}

public interface IClipboardRawBackend
{
    IReadOnlyList<string> AvailableFormats();
    string? ReadChangeToken();
    string ReadText();
    IClipboardImageData? ReadImage();
}

/// <summary>
/// Port of src/client/clipboard-reader.js and src/client/image-fingerprint.js.
/// </summary>
public sealed class ClipboardSnapshotReader
{
    private static readonly Regex[] ImageFormatPatterns =
    {
        new(@"^image/", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"png", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"jpeg", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"jpg", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"tiff?", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"bitmap", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"dib", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"public\.(png|jpeg|tiff?)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"NSPasteboardType(TIFF|PNG)", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant)
    };

    private static readonly Regex[] TextOnlyFormatPatterns =
    {
        new(@"^text/plain$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"^text/html$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"^text/rtf$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"^(UnicodeText|Text|OemText|HTML Format|Rich Text Format|Csv|Locale)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"^public\.(utf8-plain-text|utf16-plain-text|plain-text|html|rtf)$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"^NSStringPboardType$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"^NSPasteboardTypeString$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant)
    };

    private sealed record CachedImageEntry(string Key, string? ChangeToken, long ReadAt, ClipboardSnapshot Snapshot);

    private readonly Func<long> _now;
    private readonly long _imageStablePollMs;
    private readonly bool _trustUnchangedTokenIndefinitely;
    private CachedImageEntry? _lastImage;
    private ClipboardSnapshot? _lastText;

    public ClipboardSnapshotReader(
        long imageStablePollMs = 1_500,
        Func<long>? now = null,
        bool trustUnchangedTokenIndefinitely = false)
    {
        _imageStablePollMs = imageStablePollMs;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _trustUnchangedTokenIndefinitely = trustUnchangedTokenIndefinitely;
    }

    public ClipboardSnapshot? LastText => _lastText;

    public void ResetCache()
    {
        _lastImage = null;
        _lastText = null;
    }

    internal void ReplaceCachedImage(ClipboardSnapshot snapshot)
    {
        if (_lastImage is { } cached && cached.Snapshot.Hash == snapshot.Hash)
            _lastImage = cached with { Snapshot = snapshot };
    }

    public static string ComputeImageFingerprint(int width, int height, byte[] bgraBitmapBytes)
    {
        var prefix = Encoding.ASCII.GetBytes($"{width}x{height}:");
        return Hashing.Sha256Hex(bgraBitmapBytes, prefix);
    }

    public ClipboardSnapshot? Read(IClipboardRawBackend clipboard) => Read(clipboard, null);

    internal ClipboardSnapshot? Read(IClipboardRawBackend clipboard, string? settledHash)
    {
        IReadOnlyList<string> formats;
        try
        {
            formats = clipboard.AvailableFormats() ?? Array.Empty<string>();
        }
        catch
        {
            formats = Array.Empty<string>();
        }

        bool hasFormats = formats.Count > 0;
        bool shouldTryImage = !hasFormats || FormatsContainImage(formats) || !FormatsAreOnlyText(formats);

        if (!shouldTryImage)
        {
            _lastImage = null;
            return ReadTextSnapshot(clipboard);
        }

        string key = FormatsKey(formats);
        string? changeToken = null;
        try
        {
            changeToken = clipboard.ReadChangeToken();
        }
        catch
        {
            changeToken = null;
        }

        long now = _now();
        if (_lastImage != null
            && _lastImage.Key == key
            && changeToken != null
            && _lastImage.ChangeToken == changeToken
            && CanReuseImage(_lastImage.Snapshot, settledHash)
            && (_trustUnchangedTokenIndefinitely || now - _lastImage.ReadAt < _imageStablePollMs))
        {
            return _lastImage.Snapshot;
        }

        var snapshot = ReadImageSnapshot(clipboard, _lastImage?.Snapshot, settledHash) ?? ReadTextSnapshot(clipboard);
        if (snapshot?.ContentType == "image/png")
        {
            _lastText = null;
            _lastImage = new CachedImageEntry(key, changeToken, now, snapshot);
        }
        else
        {
            _lastImage = null;
        }
        return snapshot;
    }

    private ClipboardSnapshot? ReadTextSnapshot(IClipboardRawBackend clipboard)
    {
        string text = clipboard.ReadText() ?? string.Empty;
        if (text.Length == 0)
        {
            _lastText = null;
            return null;
        }
        if (_lastText == null || !string.Equals(_lastText.Content, text, StringComparison.Ordinal))
        {
            _lastText = ClipboardSnapshot.FromText(text);
        }
        return _lastText;
    }

    internal static bool CanReuseImage(ClipboardSnapshot snapshot, string? settledHash) =>
        snapshot.Content.Length != 0 || snapshot.Hash == settledHash;

    private static ClipboardSnapshot? ReadImageSnapshot(IClipboardRawBackend clipboard, ClipboardSnapshot? previous, string? settledHash)
    {
        var image = clipboard.ReadImage();
        if (image == null || image.IsEmpty)
        {
            return null;
        }
        var size = image.GetSize();
        if (size.HasValue)
        {
            ImageHeaderParser.AssertImageDimensions(size.Value.Width, size.Value.Height);
        }

        string? pixelHash = null;
        var bitmap = image.ToBitmapBgra();
        if (size.HasValue && bitmap != null)
        {
            pixelHash = ComputeImageFingerprint(size.Value.Width, size.Value.Height, bitmap);
            if (previous != null && previous.PixelHash == pixelHash && CanReuseImage(previous, settledHash))
            {
                return previous;
            }
        }

        var png = image.ToPng();
        return ClipboardSnapshot.FromPng(png, pixelHash);
    }

    private static bool FormatsContainImage(IReadOnlyList<string> formats)
    {
        for (int i = 0; i < formats.Count; i++)
        {
            string f = formats[i];
            for (int j = 0; j < ImageFormatPatterns.Length; j++)
            {
                if (ImageFormatPatterns[j].IsMatch(f)) return true;
            }
        }
        return false;
    }

    private static bool FormatsAreOnlyText(IReadOnlyList<string> formats)
    {
        if (formats.Count == 0) return false;
        for (int i = 0; i < formats.Count; i++)
        {
            string f = formats[i];
            bool match = false;
            for (int j = 0; j < TextOnlyFormatPatterns.Length; j++)
            {
                if (TextOnlyFormatPatterns[j].IsMatch(f))
                {
                    match = true;
                    break;
                }
            }
            if (!match) return false;
        }
        return true;
    }

    private static string FormatsKey(IReadOnlyList<string> formats)
    {
        if (formats.Count == 0) return string.Empty;
        var copy = new string[formats.Count];
        for (int i = 0; i < formats.Count; i++) copy[i] = formats[i];
        Array.Sort(copy, StringComparer.Ordinal);
        return string.Join("\n", copy);
    }
}
