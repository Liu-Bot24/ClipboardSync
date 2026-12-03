using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using ClipboardSync.Core;

namespace ClipboardSync.Platform;

public static class PixelFingerprint
{
    public static void CanonicalizeBgraInPlace(byte[] bgra)
    {
        if (bgra == null) throw new ArgumentNullException(nameof(bgra));
        for (int i = 0; i + 3 < bgra.Length; i += 4)
        {
            // Fully transparent pixels have invisible RGB channels; zeroing RGB when A==0 ensures
            // PNG, WebP, CF_DIBV5, and CF_DIB yield identical fingerprints while preserving all A > 0 pixels.
            if (bgra[i + 3] == 0)
            {
                bgra[i] = 0;
                bgra[i + 1] = 0;
                bgra[i + 2] = 0;
            }
        }
    }

    public static byte[] ExtractCanonicalBgra(Bitmap bitmap)
    {
        if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
        int w = bitmap.Width;
        int h = bitmap.Height;
        ImageHeaderParser.AssertImageDimensions(w, h);

        if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
        {
            using var copy = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(copy))
            {
                graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                graphics.DrawImage(bitmap, new Rectangle(0, 0, w, h), 0, 0, w, h, GraphicsUnit.Pixel);
            }
            return ExtractCanonicalBgra(copy);
        }

        int rowBytes = checked(w * 4);
        byte[] bgra = new byte[checked(rowBytes * h)];
        var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < h; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bgra, y * rowBytes, rowBytes);
        }
        finally { bitmap.UnlockBits(data); }

        CanonicalizeBgraInPlace(bgra);
        return bgra;
    }

    public static string Compute(int width, int height, byte[] bgraPixels)
    {
        byte[] copy = (byte[])bgraPixels.Clone();
        CanonicalizeBgraInPlace(copy);
        return ClipboardSnapshotReader.ComputeImageFingerprint(width, height, copy);
    }

    public static string Compute(Bitmap bitmap)
    {
        byte[] bgra = ExtractCanonicalBgra(bitmap);
        return ClipboardSnapshotReader.ComputeImageFingerprint(bitmap.Width, bitmap.Height, bgra);
    }
}

/// <summary>
/// Builds and parses 32-bit alpha-preserving CF_DIBV5 (BITMAPV5HEADER) and CF_DIB (BITMAPINFOHEADER) buffers.
/// </summary>
public static class DibCodec
{
    private const uint BI_RGB = 0;
    private const uint BI_BITFIELDS = 3;
    private const uint LCS_sRGB = 0x73524742;
    private const uint LCS_GM_IMAGES = 4;

    public static byte[] BuildDibV5(int width, int height, byte[] topDownBgra) =>
        BuildDib(width, height, topDownBgra, extended: true);

    public static byte[] BuildDib(int width, int height, byte[] topDownBgra) =>
        BuildDib(width, height, topDownBgra, extended: false);

    private static byte[] BuildDib(int width, int height, byte[] pixels, bool extended)
    {
        ImageHeaderParser.AssertImageDimensions(width, height);
        int stride = checked(width * 4), imageBytes = checked(stride * height);
        if (pixels.Length < imageBytes) throw new ArgumentException("BGRA buffer is too small for dimensions.");

        int header = extended ? 124 : 40;
        var dib = new byte[checked(header + imageBytes)];
        WriteUInt32LE(dib, 0, (uint)header);
        WriteInt32LE(dib, 4, width);
        WriteInt32LE(dib, 8, height);
        WriteUInt16LE(dib, 12, 1);
        WriteUInt16LE(dib, 14, 32);
        WriteUInt32LE(dib, 16, extended ? BI_BITFIELDS : BI_RGB);
        WriteUInt32LE(dib, 20, (uint)imageBytes);
        WriteInt32LE(dib, 24, 3780);
        WriteInt32LE(dib, 28, 3780);
        if (extended)
        {
            WriteUInt32LE(dib, 40, 0x00FF0000u);
            WriteUInt32LE(dib, 44, 0x0000FF00u);
            WriteUInt32LE(dib, 48, 0x000000FFu);
            WriteUInt32LE(dib, 52, 0xFF000000u);
            WriteUInt32LE(dib, 56, LCS_sRGB);
            WriteUInt32LE(dib, 108, LCS_GM_IMAGES);
        }
        for (int y = 0; y < height; y++)
            Buffer.BlockCopy(pixels, y * stride, dib, header + (height - y - 1) * stride, stride);
        for (int i = header; i < dib.Length; i += 4)
            if (dib[i + 3] == 0) dib[i] = dib[i + 1] = dib[i + 2] = 0;
        return dib;
    }

    internal static byte[] LegacyHeader(byte[] dibV5)
    {
        var header = new byte[40];
        Buffer.BlockCopy(dibV5, 0, header, 0, header.Length);
        WriteUInt32LE(header, 0, 40);
        WriteUInt32LE(header, 16, BI_RGB);
        return header;
    }

    public static bool TryParseDib(byte[] dib, out WicDecodedImage? decoded)
    {
        decoded = null;
        if (dib == null || dib.Length < 40)
        {
            return false;
        }

        uint headerSize = ReadUInt32LE(dib, 0);
        if (headerSize < 40 || headerSize > dib.Length)
        {
            return false;
        }

        int width = ReadInt32LE(dib, 4);
        int rawHeight = ReadInt32LE(dib, 8);
        if (width <= 0 || rawHeight == 0 || rawHeight == int.MinValue)
        {
            return false;
        }

        bool topDown = rawHeight < 0;
        int height = topDown ? -rawHeight : rawHeight;
        ImageHeaderParser.AssertImageDimensions(width, height);

        ushort planes = ReadUInt16LE(dib, 12);
        ushort bitCount = ReadUInt16LE(dib, 14);
        uint compression = ReadUInt32LE(dib, 16);
        uint clrUsed = ReadUInt32LE(dib, 32);

        if (planes != 1 || (bitCount != 32 && bitCount != 24))
        {
            return false;
        }
        if (compression != BI_RGB && compression != BI_BITFIELDS)
        {
            return false;
        }

        int srcStride = checked(((width * bitCount + 31) / 32) * 4);
        int neededPixelBytes = checked(srcStride * height);

        uint rMask = 0x00FF0000u;
        uint gMask = 0x0000FF00u;
        uint bMask = 0x000000FFu;
        uint aMask = 0u;

        int dataOffset = (int)headerSize;
        if (compression == BI_BITFIELDS)
        {
            if (headerSize >= 56)
            {
                rMask = ReadUInt32LE(dib, 40);
                gMask = ReadUInt32LE(dib, 44);
                bMask = ReadUInt32LE(dib, 48);
                aMask = ReadUInt32LE(dib, 52);
                // Some producers also emit 3 DWORD masks after a 40-byte BITMAPINFOHEADER; for >=56 they live in-header,
                // unless extra 12 bytes are explicitly present beyond headerSize + neededPixelBytes.
            }
            else if (headerSize == 40)
            {
                if (dataOffset + 12 > dib.Length) return false;
                rMask = ReadUInt32LE(dib, 40);
                gMask = ReadUInt32LE(dib, 44);
                bMask = ReadUInt32LE(dib, 48);
                dataOffset += 12;
                if (dib.Length >= dataOffset + 4 + neededPixelBytes && dib.Length == headerSize + 16 + neededPixelBytes)
                {
                    aMask = ReadUInt32LE(dib, 52);
                    dataOffset += 4;
                }
            }
        }
        else if (headerSize >= 56)
        {
            aMask = ReadUInt32LE(dib, 52);
        }

        if (clrUsed > 0)
        {
            dataOffset = checked(dataOffset + (int)clrUsed * 4);
        }

        if (dataOffset < 0 || dib.Length - dataOffset < neededPixelBytes)
        {
            return false;
        }

        int dstRowBytes = checked(width * 4);
        byte[] outBgra = new byte[checked(dstRowBytes * height)];

        if (bitCount == 24)
        {
            for (int y = 0; y < height; y++)
            {
                int srcY = topDown ? y : (height - 1 - y);
                int srcRow = dataOffset + srcY * srcStride;
                int dstRow = y * dstRowBytes;
                for (int x = 0; x < width; x++)
                {
                    int s = srcRow + x * 3;
                    int d = dstRow + x * 4;
                    outBgra[d] = dib[s];
                    outBgra[d + 1] = dib[s + 1];
                    outBgra[d + 2] = dib[s + 2];
                    outBgra[d + 3] = 255;
                }
            }
            decoded = new WicDecodedImage(width, height, outBgra);
            return true;
        }

        bool standardBgraMasks = rMask == 0x00FF0000u && gMask == 0x0000FF00u && bMask == 0x000000FFu
                              && (aMask == 0u || aMask == 0xFF000000u);
        bool anyNonZeroAlpha = false;
        bool anyNonZeroRgb = false;

        for (int y = 0; y < height; y++)
        {
            int srcY = topDown ? y : (height - 1 - y);
            int srcRow = dataOffset + srcY * srcStride;
            int dstRow = y * dstRowBytes;

            for (int x = 0; x < width; x++)
            {
                uint px = ReadUInt32LE(dib, srcRow + x * 4);
                byte b, g, r, a;
                if (standardBgraMasks)
                {
                    b = (byte)(px & 0xFF);
                    g = (byte)((px >> 8) & 0xFF);
                    r = (byte)((px >> 16) & 0xFF);
                    a = (byte)((px >> 24) & 0xFF);
                }
                else
                {
                    r = ExtractChannel(px, rMask, 0);
                    g = ExtractChannel(px, gMask, 0);
                    b = ExtractChannel(px, bMask, 0);
                    a = aMask != 0 ? ExtractChannel(px, aMask, 255) : (byte)((px >> 24) & 0xFF);
                }

                if (a != 0) anyNonZeroAlpha = true;
                if ((r | g | b) != 0) anyNonZeroRgb = true;

                int d = dstRow + x * 4;
                outBgra[d] = b;
                outBgra[d + 1] = g;
                outBgra[d + 2] = r;
                outBgra[d + 3] = a;
            }
        }

        // Legacy GDI 32bpp BI_RGB bitmaps without an alpha mask leave all alpha bytes as 0 while RGB is non-zero.
        if (aMask == 0 && !anyNonZeroAlpha && anyNonZeroRgb)
        {
            for (int i = 3; i < outBgra.Length; i += 4)
            {
                outBgra[i] = 255;
            }
        }
        else
        {
            PixelFingerprint.CanonicalizeBgraInPlace(outBgra);
        }

        decoded = new WicDecodedImage(width, height, outBgra);
        return true;
    }

    private static byte ExtractChannel(uint pixel, uint mask, byte fallback)
    {
        if (mask == 0) return fallback;
        int shift = 0;
        uint m = mask;
        while ((m & 1u) == 0)
        {
            m >>= 1;
            shift++;
        }
        uint raw = (pixel & mask) >> shift;
        if (m == 0xFFu) return (byte)raw;
        return (byte)((raw * 255u + (m / 2u)) / m);
    }

    private static ushort ReadUInt16LE(byte[] b, int o) =>
        (ushort)(b[o] | (b[o + 1] << 8));

    private static uint ReadUInt32LE(byte[] b, int o) =>
        b[o] | ((uint)b[o + 1] << 8) | ((uint)b[o + 2] << 16) | ((uint)b[o + 3] << 24);

    private static int ReadInt32LE(byte[] b, int o) =>
        unchecked((int)ReadUInt32LE(b, o));

    private static void WriteUInt16LE(byte[] b, int o, ushort v)
    {
        b[o] = (byte)(v & 0xFF);
        b[o + 1] = (byte)((v >> 8) & 0xFF);
    }

    private static void WriteUInt32LE(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v & 0xFF);
        b[o + 1] = (byte)((v >> 8) & 0xFF);
        b[o + 2] = (byte)((v >> 16) & 0xFF);
        b[o + 3] = (byte)((v >> 24) & 0xFF);
    }

    private static void WriteInt32LE(byte[] b, int o, int v) =>
        WriteUInt32LE(b, o, unchecked((uint)v));
}

public static class Win32ClipboardInterop
{
    public const uint CF_TEXT = 1;
    public const uint CF_BITMAP = 2;
    public const uint CF_OEMTEXT = 7;
    public const uint CF_DIB = 8;
    public const uint CF_UNICODETEXT = 13;
    public const uint CF_HDROP = 15;
    public const uint CF_LOCALE = 16;
    public const uint CF_DIBV5 = 17;

    private const uint GMEM_MOVEABLE = 0x0002;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    [ThreadStatic]
    private static IntPtr t_ownerHwnd;

    public static uint FormatPng => RegisterClipboardFormat("PNG");
    public static uint FormatMimePng => RegisterClipboardFormat("image/png");

    public static void SetOwnerWindowForCurrentThread(IntPtr hwnd) => t_ownerHwnd = hwnd;

    public static IntPtr GetOrCreateThreadOwnerWindow()
    {
        if (t_ownerHwnd != IntPtr.Zero && IsWindow(t_ownerHwnd))
        {
            return t_ownerHwnd;
        }
        t_ownerHwnd = CreateWindowExW(
            0,
            "STATIC",
            "ClipboardSyncClipboardOwner",
            0,
            0,
            0,
            0,
            0,
            HWND_MESSAGE,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);
        return t_ownerHwnd;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsHungAppWindow(IntPtr hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int X,
        int Y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseClipboard();

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EmptyClipboard();

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetClipboardFormatName(uint format, StringBuilder lpszFormatName, int cchMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    public static void EnsureOwnerNotHung()
    {
        IntPtr owner = GetClipboardOwner();
        if (owner != IntPtr.Zero && IsHungAppWindow(owner))
        {
            throw new InvalidOperationException("Clipboard owner window is hung; skipping read to prevent deadlock.");
        }
    }

    public static void OpenClipboardForRead()
    {
        EnsureOwnerNotHung();
        OpenClipboardCore(IntPtr.Zero);
    }

    public static void OpenClipboardForWrite()
    {
        IntPtr owner = GetOrCreateThreadOwnerWindow();
        OpenClipboardCore(owner);
    }

    private static void OpenClipboardCore(IntPtr hwndOwner)
    {
        int lastErr = 0;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(hwndOwner))
            {
                return;
            }
            lastErr = Marshal.GetLastWin32Error();
            if (attempt < 4)
            {
                System.Threading.Thread.Sleep(5);
            }
        }
        throw new Win32Exception(lastErr, $"OpenClipboard failed with Win32 error {lastErr}.");
    }

    public static List<uint> ReadOrderedFormatIds()
    {
        OpenClipboardForRead();

        try
        {
            var list = new List<uint>(8);
            uint fmt = 0;
            while ((fmt = EnumClipboardFormats(fmt)) != 0)
            {
                list.Add(fmt);
            }
            return list;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static string MapFormatIdToReaderLabel(uint formatId)
    {
        return formatId switch
        {
            CF_UNICODETEXT => "UnicodeText",
            CF_TEXT => "Text",
            CF_OEMTEXT => "OemText",
            CF_LOCALE => "Locale",
            CF_BITMAP => "Bitmap",
            CF_DIB => "DeviceIndependentBitmap",
            CF_DIBV5 => "Format17",
            CF_HDROP => "FileDrop",
            _ => ReadCustomFormatName(formatId)
        };
    }

    private static string ReadCustomFormatName(uint formatId)
    {
        var sb = new StringBuilder(128);
        int len = GetClipboardFormatName(formatId, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : $"Format{formatId}";
    }

    public static byte[]? ReadFormatBytesInOpenClipboard(uint formatId)
    {
        IntPtr hMem = GetClipboardData(formatId);
        if (hMem == IntPtr.Zero)
        {
            return null;
        }

        ulong rawSize = GlobalSize(hMem).ToUInt64();
        if (rawSize == 0 || rawSize > (ulong)(ImageHeaderParser.MaxImageBytes * 4L + 4096))
        {
            return null;
        }

        IntPtr locked = GlobalLock(hMem);
        if (locked == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            byte[] copy = new byte[(int)rawSize];
            Marshal.Copy(locked, copy, 0, copy.Length);
            return copy;
        }
        finally
        {
            GlobalUnlock(hMem);
        }
    }

    public static string ReadUnicodeText()
    {
        OpenClipboardForRead();

        try
        {
            IntPtr hMem = GetClipboardData(CF_UNICODETEXT);
            if (hMem == IntPtr.Zero)
            {
                return string.Empty;
            }

            ulong byteSize = GlobalSize(hMem).ToUInt64();
            if (byteSize < 2)
            {
                return string.Empty;
            }

            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero)
            {
                return string.Empty;
            }

            try
            {
                int maxChars = (int)Math.Min(byteSize / 2UL, 32UL * 1024 * 1024);
                int charLen = 0;
                while (charLen < maxChars && Marshal.ReadInt16(ptr, charLen * 2) != 0)
                {
                    charLen++;
                }
                return charLen == 0 ? string.Empty : Marshal.PtrToStringUni(ptr, charLen);
            }
            finally
            {
                GlobalUnlock(hMem);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static void WriteUnicodeText(string text)
    {
        text ??= string.Empty;
        byte[] utf16WithNull = new byte[checked((text.Length + 1) * 2)];
        if (text.Length > 0)
        {
            Encoding.Unicode.GetBytes(text, 0, text.Length, utf16WithNull, 0);
        }

        WriteSingleFormatBytes(CF_UNICODETEXT, utf16WithNull);
    }

    public static void WriteMultiFormatImage(byte[] pngBytes, byte[] dibV5Bytes, byte[] dibBytes) =>
        WriteMultiFormatImage(pngBytes, dibV5Bytes, dibBytes, sharedPixels: false);

    internal static void WriteMultiFormatImage(byte[] pngBytes, byte[] dibV5Bytes, byte[] dibBytes, bool sharedPixels)
    {
        OpenClipboardForWrite();

        try
        {
            if (!EmptyClipboard())
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"EmptyClipboard failed with Win32 error {err}.");
            }

            // Place PNG streams first for lossless 8-bit alpha readers, followed by 32-bit CF_DIBV5 & CF_DIB
            // (from which Windows User32 also synthesizes CF_BITMAP on demand for legacy GDI consumers).
            SetGlobalBytesInOpenClipboard(FormatPng, pngBytes);
            SetGlobalBytesInOpenClipboard(FormatMimePng, pngBytes);
            SetGlobalBytesInOpenClipboard(CF_DIBV5, dibV5Bytes);
            if (sharedPixels) SetGlobalBytesInOpenClipboard(CF_DIB, dibV5Bytes, 124, dibBytes);
            else SetGlobalBytesInOpenClipboard(CF_DIB, dibBytes);
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static void WriteSingleFormatBytes(uint formatId, byte[] payload)
    {
        OpenClipboardForWrite();

        try
        {
            if (!EmptyClipboard())
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"EmptyClipboard failed with Win32 error {err}.");
            }
            SetGlobalBytesInOpenClipboard(formatId, payload);
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static void SetGlobalBytesInOpenClipboard(uint formatId, byte[] bytes) =>
        SetGlobalBytesInOpenClipboard(formatId, bytes, 0, null);

    private static void SetGlobalBytesInOpenClipboard(uint formatId, byte[] bytes, int offset, byte[]? header)
    {
        int prefix = header?.Length ?? 0, count = bytes.Length - offset;
        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)Math.Max(1, checked(prefix + count)));
        if (hGlobal == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"GlobalAlloc failed with Win32 error {err}.");
        }

        bool transferredToClipboard = false;
        try
        {
            IntPtr locked = GlobalLock(hGlobal);
            if (locked == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"GlobalLock failed with Win32 error {err}.");
            }
            try
            {
                if (header != null) Marshal.Copy(header, 0, locked, prefix);
                if (count != 0) Marshal.Copy(bytes, offset, IntPtr.Add(locked, prefix), count);
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }

            if (SetClipboardData(formatId, hGlobal) == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"SetClipboardData({formatId}) failed with Win32 error {err}.");
            }
            transferredToClipboard = true;
        }
        finally
        {
            if (!transferredToClipboard)
            {
                GlobalFree(hGlobal);
            }
        }
    }
}

public sealed class WindowsClipboardRawBackend : IClipboardRawBackend
{
    private sealed class DecodedClipboardImageData : IClipboardImageData
    {
        private readonly ImageDimensions _size;
        private readonly byte[] _canonicalBgra;
        private byte[]? _pngBytes;

        public DecodedClipboardImageData(int width, int height, byte[] canonicalBgra, byte[]? existingPngBytes)
        {
            _size = new ImageDimensions(width, height);
            _canonicalBgra = canonicalBgra;
            _pngBytes = existingPngBytes;
        }

        public bool IsEmpty => _size.Width <= 0 || _size.Height <= 0 || _canonicalBgra.Length == 0;
        public ImageDimensions? GetSize() => _size;
        public byte[]? ToBitmapBgra() => _canonicalBgra;

        public byte[] ToPng()
        {
            if (_pngBytes != null)
            {
                return _pngBytes;
            }
            using var bmp = WicDecoder.CreateBitmapFromBgra(_size.Width, _size.Height, _canonicalBgra);
            _pngBytes = WicDecoder.EncodePng(bmp);
            return _pngBytes;
        }
    }

    private readonly IWicDecodeBackend _decoder;

    public WindowsClipboardRawBackend(IWicDecodeBackend? decoder = null)
    {
        _decoder = decoder ?? WicDecoder.Default;
    }

    public IReadOnlyList<string> AvailableFormats()
    {
        var ids = Win32ClipboardInterop.ReadOrderedFormatIds();
        if (ids.Contains(Win32ClipboardInterop.CF_HDROP))
        {
            // Explorer file copy (CF_HDROP): return text-only sentinel with empty ReadText so neither file icon nor path is synced.
            return new[] { "text/plain" };
        }

        var names = new List<string>(ids.Count);
        for (int i = 0; i < ids.Count; i++)
        {
            string name = Win32ClipboardInterop.MapFormatIdToReaderLabel(ids[i]);
            // Filter OLE internal bookkeeping formats when checking text-only vs image formats.
            if (name is "DataObject" or "Ole Private Data" or "Preferred DropEffect")
            {
                continue;
            }
            names.Add(name);
        }
        return names;
    }

    public string? ReadChangeToken()
    {
        uint seq = Win32ClipboardInterop.GetClipboardSequenceNumber();
        return seq == 0 ? null : seq.ToString(CultureInfo.InvariantCulture);
    }

    public string ReadText()
    {
        var ids = Win32ClipboardInterop.ReadOrderedFormatIds();
        if (ids.Contains(Win32ClipboardInterop.CF_HDROP) || !ids.Contains(Win32ClipboardInterop.CF_UNICODETEXT))
        {
            return string.Empty;
        }
        return Win32ClipboardInterop.ReadUnicodeText();
    }

    public IClipboardImageData? ReadImage()
    {
        Win32ClipboardInterop.OpenClipboardForRead();

        byte[]? pngStreamBytes = null;
        byte[]? dibPrimaryBytes = null;
        byte[]? dibSecondaryBytes = null;

        try
        {
            var orderedFormats = new List<uint>(8);
            uint fmt = 0;
            while ((fmt = Win32ClipboardInterop.EnumClipboardFormats(fmt)) != 0)
            {
                if (fmt == Win32ClipboardInterop.CF_HDROP)
                {
                    return null;
                }
                orderedFormats.Add(fmt);
            }

            if (orderedFormats.Contains(Win32ClipboardInterop.FormatPng))
            {
                pngStreamBytes = Win32ClipboardInterop.ReadFormatBytesInOpenClipboard(Win32ClipboardInterop.FormatPng);
            }
            if (pngStreamBytes == null && orderedFormats.Contains(Win32ClipboardInterop.FormatMimePng))
            {
                pngStreamBytes = Win32ClipboardInterop.ReadFormatBytesInOpenClipboard(Win32ClipboardInterop.FormatMimePng);
            }

            if (pngStreamBytes == null)
            {
                // Respect EnumClipboardFormats order so authentic (explicitly placed) DIB/DIBV5 always precedes OS-synthesized ones.
                for (int i = 0; i < orderedFormats.Count; i++)
                {
                    uint f = orderedFormats[i];
                    if (f == Win32ClipboardInterop.CF_DIBV5 || f == Win32ClipboardInterop.CF_DIB)
                    {
                        var candidate = Win32ClipboardInterop.ReadFormatBytesInOpenClipboard(f);
                        if (candidate != null)
                        {
                            if (dibPrimaryBytes == null) dibPrimaryBytes = candidate;
                            else if (dibSecondaryBytes == null) dibSecondaryBytes = candidate;
                        }
                    }
                }
            }
        }
        finally
        {
            Win32ClipboardInterop.CloseClipboard();
        }

        if (pngStreamBytes != null && pngStreamBytes.Length > 0)
        {
            var decoded = _decoder.DecodeToBgra(pngStreamBytes, "image/png");
            PixelFingerprint.CanonicalizeBgraInPlace(decoded.BgraPixels);
            return new DecodedClipboardImageData(decoded.Width, decoded.Height, decoded.BgraPixels, pngStreamBytes);
        }

        if (dibPrimaryBytes != null && DibCodec.TryParseDib(dibPrimaryBytes, out var parsedPrimary) && parsedPrimary != null)
        {
            return new DecodedClipboardImageData(parsedPrimary.Width, parsedPrimary.Height, parsedPrimary.BgraPixels, existingPngBytes: null);
        }

        if (dibSecondaryBytes != null && DibCodec.TryParseDib(dibSecondaryBytes, out var parsedSecondary) && parsedSecondary != null)
        {
            return new DecodedClipboardImageData(parsedSecondary.Width, parsedSecondary.Height, parsedSecondary.BgraPixels, existingPngBytes: null);
        }

        return null;
    }
}

/// <summary>
/// Production Windows STA clipboard adapter implementing Core's IClipboardAdapter.
/// </summary>
public sealed class WindowsClipboardAdapter : IClipboardAdapter, ISettledClipboardCache
{
    private sealed class PreparedTextWrite : IPreparedClipboardWrite, IDetachedClipboardMatcher
    {
        private readonly string _text;
        private readonly Func<ClipboardSnapshot?, bool> _matcher;

        public PreparedTextWrite(string text, string expectedHash)
        {
            _text = text;
            _matcher = CreateTextMatcher(expectedHash);
        }

        public Func<ClipboardSnapshot?, bool> Matcher => _matcher;
        public void Write() => Win32ClipboardInterop.WriteUnicodeText(_text);
        public bool Matches(ClipboardSnapshot? snapshot) => _matcher(snapshot);

        private static Func<ClipboardSnapshot?, bool> CreateTextMatcher(string hash) =>
            snapshot => snapshot != null && snapshot.ContentType == "text/plain" && snapshot.Hash == hash;
    }

    private sealed class PreparedImageWrite : IPreparedClipboardWrite, IDetachedClipboardMatcher
    {
        private readonly byte[] _pngBytes;
        private readonly byte[] _dibV5Bytes;
        private readonly byte[] _dibBytes;
        private readonly Func<ClipboardSnapshot?, bool> _matcher;

        public PreparedImageWrite(byte[] pngBytes, byte[] dibV5Bytes, byte[] dibBytes, string pixelHash)
        {
            _pngBytes = pngBytes;
            _dibV5Bytes = dibV5Bytes;
            _dibBytes = dibBytes;
            _matcher = CreatePixelMatcher(pixelHash);
            PixelHash = pixelHash;
        }

        public string PixelHash { get; }
        public void Write() => Win32ClipboardInterop.WriteMultiFormatImage(_pngBytes, _dibV5Bytes, _dibBytes, sharedPixels: true);
        public bool Matches(ClipboardSnapshot? snapshot) => _matcher(snapshot);

        // Captures ONLY the 64-char pixelHash string — never retains byte[] or Bitmap in unconfirmedWrites!
        private static Func<ClipboardSnapshot?, bool> CreatePixelMatcher(string expectedPixelHash) =>
            snapshot => snapshot != null && snapshot.PixelHash == expectedPixelHash;

        public Func<ClipboardSnapshot?, bool> Matcher => _matcher;
    }

    private readonly IWicDecodeBackend _decoder;
    private readonly WindowsClipboardRawBackend _rawBackend;
    private readonly ClipboardSnapshotReader _reader;
    private uint _lastObservedSequence;
    private ClipboardSnapshot? _lastSequenceSnapshot;
    private bool _hasSequenceCache;

    public WindowsClipboardAdapter(IWicDecodeBackend? decoder = null)
    {
        _decoder = decoder ?? WicDecoder.Default;
        _rawBackend = new WindowsClipboardRawBackend(_decoder);
        _reader = new ClipboardSnapshotReader(trustUnchangedTokenIndefinitely: true);
    }

    public ClipboardSnapshot? ReadSnapshot() => ReadSnapshot(null);

    ClipboardSnapshot? ISettledClipboardCache.ReadSnapshot(string? settledHash) => ReadSnapshot(settledHash);

    private ClipboardSnapshot? ReadSnapshot(string? settledHash)
    {
        uint currentSeq = Win32ClipboardInterop.GetClipboardSequenceNumber();
        if (_hasSequenceCache && currentSeq != 0 && currentSeq == _lastObservedSequence &&
            (_lastSequenceSnapshot == null || ClipboardSnapshotReader.CanReuseImage(_lastSequenceSnapshot, settledHash)))
        {
            return _lastSequenceSnapshot;
        }

        var snapshot = _reader.Read(_rawBackend, settledHash);
        if (currentSeq != 0)
        {
            _lastObservedSequence = currentSeq;
            _lastSequenceSnapshot = snapshot;
            _hasSequenceCache = true;
        }
        return snapshot;
    }

    void ISettledClipboardCache.ReleaseImagePayload(string hash)
    {
        var cached = _lastSequenceSnapshot;
        if (cached == null || cached.Hash != hash || cached.ContentType != "image/png" ||
            cached.ByteLength < MemoryTrimmer.DefaultLargePayloadThresholdBytes || cached.Content.Length == 0) return;
        _lastSequenceSnapshot = cached with { Content = string.Empty };
        _reader.ReplaceCachedImage(_lastSequenceSnapshot);
    }

    public void ResetCachedSnapshot()
    {
        _hasSequenceCache = false;
        _lastObservedSequence = 0;
        _lastSequenceSnapshot = null;
        _reader.ResetCache();
    }

    public void WriteEvent(ClipboardEvent evt)
    {
        var prepared = PrepareWrite(evt, Hashing.HashEventPayload(evt));
        prepared?.Write();
    }

    public IPreparedClipboardWrite? PrepareWrite(ClipboardEvent evt, string payloadHash)
    {
        if (evt == null) throw new ArgumentNullException(nameof(evt));

        if (evt.ContentType == "text/plain")
        {
            string hash = !string.IsNullOrEmpty(payloadHash) ? payloadHash : Hashing.HashEventPayload(evt);
            return new PreparedTextWrite(evt.Content ?? string.Empty, hash);
        }

        string rawBase64 = evt.Content ?? string.Empty;
        int maxEncodedChars = ((ImageHeaderParser.MaxImageBytes + 2) / 3) * 4;
        if (rawBase64.Length > maxEncodedChars)
        {
            throw new ImageBudgetException("image exceeds the encoded byte budget");
        }

        byte[] rawBytes;
        try
        {
            rawBytes = Convert.FromBase64String(rawBase64);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException("remote image payload is not valid base64", ex);
        }

        var decoded = _decoder.DecodeToBgra(rawBytes, evt.ContentType);
        PixelFingerprint.CanonicalizeBgraInPlace(decoded.BgraPixels);
        string pixelHash = ClipboardSnapshotReader.ComputeImageFingerprint(decoded.Width, decoded.Height, decoded.BgraPixels);

        byte[] pngBytes;
        if (string.Equals(evt.ContentType, "image/png", StringComparison.Ordinal))
        {
            pngBytes = rawBytes;
        }
        else
        {
            using var bmp = WicDecoder.CreateBitmapFromBgra(decoded.Width, decoded.Height, decoded.BgraPixels);
            pngBytes = WicDecoder.EncodePng(bmp);
        }

        byte[] dibV5Bytes = DibCodec.BuildDibV5(decoded.Width, decoded.Height, decoded.BgraPixels);
        byte[] dibBytes = DibCodec.LegacyHeader(dibV5Bytes);

        return new PreparedImageWrite(pngBytes, dibV5Bytes, dibBytes, pixelHash);
    }
}
