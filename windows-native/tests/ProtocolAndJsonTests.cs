using System;
using System.Collections.Generic;
using ClipboardSync.Core;
using ClipboardSync.Platform;

namespace ClipboardSync.Tests;

public static class ProtocolAndJsonTests
{
    public static void Register(TestRegistry r)
    {
        // --- Ported image / reader tests from audit-round2.test.js, audit-state-and-transport.test.js, audit-regressions.test.js ---
        r.AddPorted("audit-round2.test.js", "Q7: a declared WebP cannot fall through to the SVG parser", () =>
        {
            var payload = Hashing.EncodeUtf8("RIFF0000WEBP<svg width=\"1\" height=\"1\"></svg>");
            AssertEx.Throws<ImageBudgetException>(() => ImageHeaderParser.AssertImageBudget(payload, "image/webp"));
        });

        r.AddPorted("audit-state-and-transport.test.js", "audit: image dimensions are checked before native decoding", () =>
        {
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP8z8AARQAFAAHeAitJAAAAAElFTkSuQmCC");
            AssertEx.Equal(1, ImageHeaderParser.AssertImageBudget(png, "image/png").Width);

            var oversized = (byte[])png.Clone();
            uint big = 100_000;
            oversized[16] = (byte)(big >> 24);
            oversized[17] = (byte)(big >> 16);
            oversized[18] = (byte)(big >> 8);
            oversized[19] = (byte)big;
            AssertEx.Throws<ImageBudgetException>(() => ImageHeaderParser.AssertImageBudget(oversized, "image/png"), "pixel budget");
            AssertEx.Throws<ImageBudgetException>(() => ImageHeaderParser.AssertImageBudget(png, "image/jpeg"), "format");
        });

        r.AddPorted("audit-state-and-transport.test.js", "audit: unchanged pixels reuse PNG encoding without hiding a subsequent image", () =>
        {
            byte pixel = 1;
            int encoded = 0;
            var reader = new ClipboardSnapshotReader();
            var cb = new StubRawBackend
            {
                Formats = () => new[] { "image/png" },
                Image = () => new StubImageData
                {
                    IsEmpty = false,
                    Size = new ImageDimensions(1, 1),
                    BitmapBgra = () => new byte[] { pixel, 0, 0, 255 },
                    Png = () =>
                    {
                        encoded++;
                        return new[] { pixel };
                    }
                }
            };

            var first = reader.Read(cb);
            AssertEx.NotNull(first);
            AssertEx.True(ReferenceEquals(first, reader.Read(cb)));
            AssertEx.Equal(1, encoded);

            pixel = 2;
            var second = reader.Read(cb);
            AssertEx.NotNull(second);
            AssertEx.NotEqual(first!.Hash, second!.Hash);
            AssertEx.Equal(2, encoded);
        });

        r.AddPorted("audit-regressions.test.js", "audit: image without a change token is refreshed at the next poll", () =>
        {
            byte n = 1;
            var reader = new ClipboardSnapshotReader(now: () => 0);
            var cb = new StubRawBackend
            {
                Formats = () => new[] { "image/png" },
                Image = () => new StubImageData
                {
                    IsEmpty = false,
                    Png = () => new[] { n }
                }
            };
            var a = reader.Read(cb);
            n++;
            var b = reader.Read(cb);
            AssertEx.NotNull(a);
            AssertEx.NotNull(b);
            AssertEx.NotEqual(a!.Hash, b!.Hash);
        });

        r.AddNative("ClipboardReader", "A settled image reuses its fingerprint without retaining PNG or hiding the next image", () =>
        {
            byte pixel = 1;
            byte encoding = 1;
            int sequence = 1;
            int encoded = 0;
            var reader = new ClipboardSnapshotReader(trustUnchangedTokenIndefinitely: true);
            var cb = new StubRawBackend
            {
                Formats = () => new[] { "image/png" },
                ChangeToken = () => sequence.ToString(),
                Image = () => new StubImageData
                {
                    Size = new ImageDimensions(1, 1),
                    BitmapBgra = () => new byte[] { pixel, 0, 0, 255 },
                    Png = () => { encoded++; return new[] { encoding }; }
                }
            };
            var original = reader.Read(cb)!;
            reader.ReplaceCachedImage(original with { Content = string.Empty });
            AssertEx.Equal(string.Empty, reader.Read(cb, original.Hash)!.Content);
            AssertEx.Equal(1, encoded);

            sequence++;
            encoding++;
            AssertEx.Equal(original.Hash, reader.Read(cb, original.Hash)!.Hash);
            AssertEx.Equal(1, encoded);
            var full = reader.Read(cb)!;
            AssertEx.Equal(Convert.ToBase64String(new[] { encoding }), full.Content);
            AssertEx.Equal(original.PixelHash, full.PixelHash);

            reader.ReplaceCachedImage(full with { Content = string.Empty });
            sequence++;
            pixel++;
            encoding++;
            var next = reader.Read(cb, full.Hash)!;
            AssertEx.NotEqual(full.PixelHash, next.PixelHash);
            AssertEx.Equal(Convert.ToBase64String(new[] { encoding }), next.Content);
            AssertEx.Equal(3, encoded);
        });

        // --- Native C# protocol, JSON, and header parser verification tests ---
        r.AddNative("JsonLite", "JsonLite round-trips escapes, emojis, null bytes, and lone surrogates", () =>
        {
            string tricky = "line1\r\nline2\t\"quote\"\\slash\u0000📋\uD800end";
            var obj = new JsonObject();
            obj.Set("text", JsonValue.FromString(tricky));
            obj.Set("count", JsonValue.FromNumber(42));
            obj.Set("flag", JsonValue.True);

            string serialized = JsonLite.SerializeObject(obj);
            var parsed = JsonLite.ParseObject(serialized);
            AssertEx.Equal(tricky, parsed.GetStringOrNull("text"));
            AssertEx.Equal(42, parsed.GetIntOrNull("count"));
            AssertEx.Equal(true, parsed.GetBoolOrNull("flag"));

            AssertEx.Throws<JsonFormatException>(() => JsonLite.Parse("{bad}"));
            AssertEx.Throws<JsonFormatException>(() => JsonLite.Parse("{} trailing"));
        });

        r.AddNative("HubProtocol", "SerializeClipboardUpdate strictly omits null targetDeviceIds and clientEventId", () =>
        {
            var snap = ClipboardSnapshot.FromText("hello");
            string broadcast = HubProtocol.SerializeClipboardUpdate(snap, clientEventId: null, targetDeviceIds: null);
            AssertEx.DoesNotContain("targetDeviceIds", broadcast);
            AssertEx.DoesNotContain("clientEventId", broadcast);
            AssertEx.DoesNotContain(":null", broadcast);

            string targeted = HubProtocol.SerializeClipboardUpdate(snap, clientEventId: "evt-1", targetDeviceIds: new[] { "peer-a", "peer-b" });
            AssertEx.Contains("\"clientEventId\":\"evt-1\"", targeted);
            AssertEx.Contains("\"targetDeviceIds\":[\"peer-a\",\"peer-b\"]", targeted);
        });

        r.AddNative("HubProtocol", "HubEndpoints normalizes URLs and encodes WebSocket query parameters", () =>
        {
            AssertEx.Equal("http://192.168.1.10:8787", HubEndpoints.NormalizeHubUrl("192.168.1.10:8787/"));
            AssertEx.Equal("https://hub.example.com", HubEndpoints.NormalizeHubUrl("https://hub.example.com:443///"));
            AssertEx.Throws<HubUrlValidationException>(() => HubEndpoints.NormalizeHubUrl(""));
            AssertEx.Throws<HubUrlValidationException>(() => HubEndpoints.NormalizeHubUrl("ftp://192.168.1.10"));
            AssertEx.Throws<HubUrlValidationException>(() => HubEndpoints.NormalizeHubUrl("http://["));

            var ws = HubEndpoints.WebSocketUrlFor("https://hub.example.com:8443/subpath", "pc-1", "我的电脑 01");
            AssertEx.Equal("wss", ws.Scheme);
            AssertEx.Equal("/v1/ws", ws.AbsolutePath);
            AssertEx.Contains("deviceId=pc-1", ws.Query);
            AssertEx.Contains("deviceName=%E6%88%91%E7%9A%84%E7%94%B5%E8%84%91%2001", ws.Query);
        });

        r.AddNative("ImageHeaderParser", "ImageHeaderParser parses JPEG SOF0 and WebP VP8/VP8L/VP8X headers", () =>
        {
            // Minimal JPEG with APP0 segment followed by SOF0 (width=320, height=240)
            byte[] jpeg =
            {
                0xFF, 0xD8,
                0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00,
                0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0xF0, 0x01, 0x40, 0x01, 0x01, 0x11, 0x00,
                0xFF, 0xD9
            };
            var jpegSize = ImageHeaderParser.AssertImageBudget(jpeg, "image/jpeg");
            AssertEx.Equal(320, jpegSize.Width);
            AssertEx.Equal(240, jpegSize.Height);

            // Valid 1x1 lossless WebP (VP8L)
            var webpLossless = Convert.FromBase64String("UklGRhoAAABXRUJQVlA4TA0AAAAvAAAAEAcQERGIiP4HAA==");
            var webpSize = ImageHeaderParser.AssertImageBudget(webpLossless, "image/webp");
            AssertEx.Equal(1, webpSize.Width);
            AssertEx.Equal(1, webpSize.Height);

            // VP8X extended header (width=800, height=600 -> stored as 799=0x031F, 599=0x0257)
            byte[] webpVp8x =
            {
                (byte)'R', (byte)'I', (byte)'F', (byte)'F', 22, 0, 0, 0,
                (byte)'W', (byte)'E', (byte)'B', (byte)'P',
                (byte)'V', (byte)'P', (byte)'8', (byte)'X', 10, 0, 0, 0,
                0x10, 0, 0, 0,
                0x1F, 0x03, 0x00,
                0x57, 0x02, 0x00
            };
            var vp8xSize = ImageHeaderParser.AssertImageBudget(webpVp8x, "image/webp");
            AssertEx.Equal(800, vp8xSize.Width);
            AssertEx.Equal(600, vp8xSize.Height);

            // Lossy VP8 header (width=640=0x0280, height=480=0x01E0)
            byte[] webpVp8 =
            {
                (byte)'R', (byte)'I', (byte)'F', (byte)'F', 22, 0, 0, 0,
                (byte)'W', (byte)'E', (byte)'B', (byte)'P',
                (byte)'V', (byte)'P', (byte)'8', (byte)' ', 10, 0, 0, 0,
                0x00, 0x00, 0x00,
                0x9D, 0x01, 0x2A,
                0x80, 0x02,
                0xE0, 0x01
            };
            var vp8Size = ImageHeaderParser.AssertImageBudget(webpVp8, "image/webp");
            AssertEx.Equal(640, vp8Size.Width);
            AssertEx.Equal(480, vp8Size.Height);
        });
    }

    private sealed class StubImageData : IClipboardImageData
    {
        public bool IsEmpty { get; set; }
        public ImageDimensions? Size { get; set; }
        public Func<byte[]?>? BitmapBgra { get; set; }
        public Func<byte[]> Png { get; set; } = Array.Empty<byte>;

        public ImageDimensions? GetSize() => Size;
        public byte[]? ToBitmapBgra() => BitmapBgra?.Invoke();
        public byte[] ToPng() => Png();
    }

    private sealed class StubRawBackend : IClipboardRawBackend
    {
        public Func<IReadOnlyList<string>> Formats { get; set; } = Array.Empty<string>;
        public Func<string?> ChangeToken { get; set; } = () => null;
        public Func<string> Text { get; set; } = () => string.Empty;
        public Func<IClipboardImageData?> Image { get; set; } = () => null;

        public IReadOnlyList<string> AvailableFormats() => Formats();
        public string? ReadChangeToken() => ChangeToken();
        public string ReadText() => Text();
        public IClipboardImageData? ReadImage() => Image();
    }
}
