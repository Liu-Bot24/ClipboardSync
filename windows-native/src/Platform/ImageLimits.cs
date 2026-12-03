using System;

namespace ClipboardSync.Platform;

public readonly record struct ImageDimensions(int Width, int Height);

public sealed class ImageBudgetException : ArgumentException
{
    public ImageBudgetException(string message) : base(message)
    {
    }
}

/// <summary>
/// Port of src/client/image-limits.js.
/// Strictly dispatches by declared contentType and inspects headers before native decoding.
/// </summary>
public static class ImageHeaderParser
{
    public const int MaxImageBytes = 32 * 1024 * 1024;
    public const long MaxImagePixels = 64L * 1024 * 1024;
    public const int MaxImageEdge = 32768;

    public static void AssertImageDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0
            || width > MaxImageEdge || height > MaxImageEdge
            || (long)width * height > MaxImagePixels)
        {
            throw new ImageBudgetException("image exceeds the pixel budget");
        }
    }

    public static void AssertImageDimensions(ImageDimensions size) =>
        AssertImageDimensions(size.Width, size.Height);

    public static ImageDimensions AssertImageBudget(byte[] buffer, string? contentType)
    {
        if (buffer == null)
        {
            throw new ImageBudgetException("image buffer is null");
        }
        if (buffer.Length > MaxImageBytes)
        {
            throw new ImageBudgetException("image exceeds the encoded byte budget");
        }

        ImageDimensions size = contentType switch
        {
            "image/png" => ParsePng(buffer),
            "image/jpeg" => ParseJpeg(buffer),
            "image/webp" => ParseWebp(buffer),
            _ => throw new ImageBudgetException("image format does not match its content type")
        };

        AssertImageDimensions(size);
        return size;
    }

    private static ImageDimensions ParsePng(byte[] b)
    {
        if (b.Length < 8
            || b[0] != 0x89 || b[1] != 0x50 || b[2] != 0x4E || b[3] != 0x47
            || b[4] != 0x0D || b[5] != 0x0A || b[6] != 0x1A || b[7] != 0x0A)
        {
            throw new ImageBudgetException("image format does not match its content type");
        }
        if (b.Length < 24)
        {
            throw new ImageBudgetException("invalid image header");
        }

        // Standard PNG: IHDR chunk at offset 12..15; also handle Apple CgBI PNGs (IHDR at 28..31) like image-size.
        if (MatchAscii(b, 12, "IHDR"))
        {
            uint w = ReadUInt32BE(b, 16);
            uint h = ReadUInt32BE(b, 20);
            if (w > int.MaxValue || h > int.MaxValue) throw new ImageBudgetException("image exceeds the pixel budget");
            return new ImageDimensions((int)w, (int)h);
        }
        if (MatchAscii(b, 12, "CgBI") && b.Length >= 40 && MatchAscii(b, 28, "IHDR"))
        {
            uint w = ReadUInt32BE(b, 32);
            uint h = ReadUInt32BE(b, 36);
            if (w > int.MaxValue || h > int.MaxValue) throw new ImageBudgetException("image exceeds the pixel budget");
            return new ImageDimensions((int)w, (int)h);
        }

        throw new ImageBudgetException("invalid image header");
    }

    private static ImageDimensions ParseJpeg(byte[] b)
    {
        if (b.Length < 3 || b[0] != 0xFF || b[1] != 0xD8 || b[2] != 0xFF)
        {
            throw new ImageBudgetException("image format does not match its content type");
        }
        if (b.Length < 4)
        {
            throw new ImageBudgetException("invalid image header");
        }

        int pos = 2;
        while (pos < b.Length)
        {
            if (b[pos] != 0xFF)
            {
                throw new ImageBudgetException("invalid image header");
            }
            while (pos < b.Length && b[pos] == 0xFF)
            {
                pos++;
            }
            if (pos >= b.Length)
            {
                break;
            }

            byte marker = b[pos++];
            if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }
            if (marker == 0xD9 || marker == 0xDA)
            {
                break;
            }

            if (pos + 2 > b.Length)
            {
                throw new ImageBudgetException("invalid image header");
            }
            int segLen = ReadUInt16BE(b, pos);
            if (segLen < 2 || pos + segLen > b.Length)
            {
                throw new ImageBudgetException("invalid image header");
            }

            bool isSof = (marker >= 0xC0 && marker <= 0xC3)
                      || (marker >= 0xC5 && marker <= 0xC7)
                      || (marker >= 0xC9 && marker <= 0xCB)
                      || (marker >= 0xCD && marker <= 0xCF);

            if (isSof)
            {
                if (segLen < 7)
                {
                    throw new ImageBudgetException("invalid image header");
                }
                int height = ReadUInt16BE(b, pos + 3);
                int width = ReadUInt16BE(b, pos + 5);
                return new ImageDimensions(width, height);
            }

            pos += segLen;
        }

        throw new ImageBudgetException("invalid image header");
    }

    private static ImageDimensions ParseWebp(byte[] b)
    {
        if (b.Length < 12 || !MatchAscii(b, 0, "RIFF") || !MatchAscii(b, 8, "WEBP"))
        {
            throw new ImageBudgetException("image format does not match its content type");
        }
        if (b.Length < 20)
        {
            throw new ImageBudgetException("invalid image header");
        }

        if (MatchAscii(b, 12, "VP8 "))
        {
            // Lossy VP8 bitstream: keyframe start code 9D 01 2A at offset 23..25, avoiding keyframe flag bit 0 clear check.
            if (b.Length < 30 || (b[20] & 1) != 0 || b[23] != 0x9D || b[24] != 0x01 || b[25] != 0x2A)
            {
                throw new ImageBudgetException("invalid image header");
            }
            int width = ReadUInt16LE(b, 26) & 0x3FFF;
            int height = ReadUInt16LE(b, 28) & 0x3FFF;
            return new ImageDimensions(width, height);
        }

        if (MatchAscii(b, 12, "VP8L"))
        {
            // Lossless VP8L: signature byte 0x2F at offset 20, followed by 14-bit width-1 and 14-bit height-1.
            if (b.Length < 25 || b[20] != 0x2F)
            {
                throw new ImageBudgetException("invalid image header");
            }
            uint bits = ReadUInt32LE(b, 21);
            int width = (int)(bits & 0x3FFF) + 1;
            int height = (int)((bits >> 14) & 0x3FFF) + 1;
            return new ImageDimensions(width, height);
        }

        if (MatchAscii(b, 12, "VP8X"))
        {
            // Extended WebP: 24-bit width-1 at 24..26, 24-bit height-1 at 27..29; bit 6/7 reserved must be 0.
            if (b.Length < 30 || (b[20] & 0xC0) != 0 || (b[20] & 0x01) != 0)
            {
                throw new ImageBudgetException("invalid image header");
            }
            int width = ReadUInt24LE(b, 24) + 1;
            int height = ReadUInt24LE(b, 27) + 1;
            return new ImageDimensions(width, height);
        }

        throw new ImageBudgetException("invalid image header");
    }

    private static bool MatchAscii(byte[] b, int offset, string ascii)
    {
        if (offset + ascii.Length > b.Length) return false;
        for (int i = 0; i < ascii.Length; i++)
        {
            if (b[offset + i] != (byte)ascii[i]) return false;
        }
        return true;
    }

    private static int ReadUInt16BE(byte[] b, int offset) =>
        (b[offset] << 8) | b[offset + 1];

    private static int ReadUInt16LE(byte[] b, int offset) =>
        b[offset] | (b[offset + 1] << 8);

    private static int ReadUInt24LE(byte[] b, int offset) =>
        b[offset] | (b[offset + 1] << 8) | (b[offset + 2] << 16);

    private static uint ReadUInt32BE(byte[] b, int offset) =>
        ((uint)b[offset] << 24) | ((uint)b[offset + 1] << 16) | ((uint)b[offset + 2] << 8) | b[offset + 3];

    private static uint ReadUInt32LE(byte[] b, int offset) =>
        b[offset] | ((uint)b[offset + 1] << 8) | ((uint)b[offset + 2] << 16) | ((uint)b[offset + 3] << 24);
}
