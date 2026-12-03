using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace ClipboardSync.Platform;

public sealed class CodecUnavailableException : InvalidOperationException
{
    public CodecUnavailableException(string contentType, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ContentType = contentType;
    }

    public string ContentType { get; }
}

public sealed record WicDecodedImage(int Width, int Height, byte[] BgraPixels);

public interface IWicDecodeBackend
{
    WicDecodedImage DecodeToBgra(byte[] encodedBytes, string contentType);
    Bitmap DecodeToArgbBitmap(byte[] encodedBytes, string contentType);
    Bitmap DecodeScaledThumbnail(byte[] encodedBytes, string contentType, int maxEdge);
}

/// <summary>
/// Zero-WPF native WIC (WindowsCodecs.dll) decoder &amp; streaming thumbnail scaler for PNG, JPEG, and WebP.
/// </summary>
public sealed class WicDecoder : IWicDecodeBackend
{
    public static readonly WicDecoder Default = new();

    private const int WINCODEC_ERR_COMPONENTNOTFOUND = unchecked((int)0x88982F50);
    private const int WINCODEC_ERR_COMPONENTINITIALIZEFAILURE = unchecked((int)0x88982F8B);
    private const int WICDecodeMetadataCacheOnDemand = 0;
    private const int WICBitmapDitherTypeNone = 0;
    private const int WICBitmapPaletteTypeCustom = 0;
    private const int WICBitmapInterpolationModeFant = 3;

    private static readonly Guid CLSID_WICImagingFactory2 = new("317d06e8-5f24-433d-bdf7-79ce68d8abc2");
    private static readonly Guid CLSID_WICImagingFactory1 = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid GUID_WICPixelFormat32bppBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");

    public bool SimulateMissingWebpCodec { get; set; }

    public WicDecodedImage DecodeToBgra(byte[] encodedBytes, string contentType)
    {
        var headerDims = ImageHeaderParser.AssertImageBudget(encodedBytes, contentType);
        if (SimulateMissingWebpCodec && string.Equals(contentType, "image/webp", StringComparison.OrdinalIgnoreCase))
        {
            throw new CodecUnavailableException("image/webp", "WebP WIC codec is not installed on this system.");
        }

        try
        {
            return DecodeViaWicCore(encodedBytes, contentType, targetMaxEdge: null);
        }
        catch (CodecUnavailableException)
        {
            throw;
        }
        catch (Exception wicEx)
        {
            if (string.Equals(contentType, "image/webp", StringComparison.OrdinalIgnoreCase))
            {
                if (IsCodecMissingHResult(wicEx))
                {
                    throw new CodecUnavailableException("image/webp", "WebP WIC codec is not installed on this system.", wicEx);
                }
                throw;
            }

            // GDI+ fallback for PNG / JPEG if WIC rejects an uncommon color profile or stream quirk.
            return DecodeViaGdiPlusFallback(encodedBytes, headerDims);
        }
    }

    public Bitmap DecodeToArgbBitmap(byte[] encodedBytes, string contentType)
    {
        var decoded = DecodeToBgra(encodedBytes, contentType);
        return CreateBitmapFromBgra(decoded.Width, decoded.Height, decoded.BgraPixels);
    }

    public Bitmap DecodeScaledThumbnail(byte[] encodedBytes, string contentType, int maxEdge)
    {
        if (maxEdge <= 0) throw new ArgumentOutOfRangeException(nameof(maxEdge));
        ImageHeaderParser.AssertImageBudget(encodedBytes, contentType);

        if (SimulateMissingWebpCodec && string.Equals(contentType, "image/webp", StringComparison.OrdinalIgnoreCase))
        {
            throw new CodecUnavailableException("image/webp", "WebP WIC codec is not installed on this system.");
        }

        try
        {
            var scaled = DecodeViaWicCore(encodedBytes, contentType, targetMaxEdge: maxEdge);
            return CreateBitmapFromBgra(scaled.Width, scaled.Height, scaled.BgraPixels);
        }
        catch (Exception ex) when (string.Equals(contentType, "image/webp", StringComparison.OrdinalIgnoreCase) && IsCodecMissingHResult(ex))
        {
            throw new CodecUnavailableException("image/webp", "WebP WIC codec is not installed on this system.", ex);
        }
    }

    public static Bitmap CreateBitmapFromBgra(int width, int height, byte[] bgraPixels)
    {
        int rowBytes = checked(width * 4);
        if (bgraPixels.Length < checked(rowBytes * height))
        {
            throw new ArgumentException("BGRA pixel buffer is smaller than width * height * 4.");
        }

        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        try
        {
            var bounds = new Rectangle(0, 0, width, height);
            var data = bitmap.LockBits(bounds, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(bgraPixels, y * rowBytes, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    public static byte[] EncodePng(Bitmap bitmap)
    {
        if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static WicDecodedImage DecodeViaWicCore(byte[] encodedBytes, string contentType, int? targetMaxEdge)
    {
        IStream? stream = null;
        IWICImagingFactory? factory = null;
        IWICBitmapDecoder? decoder = null;
        IWICBitmapFrameDecode? frame = null;
        IWICBitmapScaler? scaler = null;
        IWICFormatConverter? converter = null;

        try
        {
            stream = SHCreateMemStream(encodedBytes, (uint)encodedBytes.Length);
            if (stream == null)
            {
                throw new InvalidOperationException("SHCreateMemStream returned null.");
            }

            factory = CreateFactory();
            try
            {
                factory.CreateDecoderFromStream(stream, IntPtr.Zero, WICDecodeMetadataCacheOnDemand, out decoder);
            }
            catch (COMException comEx) when (string.Equals(contentType, "image/webp", StringComparison.OrdinalIgnoreCase) && IsCodecMissingHResult(comEx))
            {
                throw new CodecUnavailableException("image/webp", "WebP WIC codec is not installed on this system.", comEx);
            }

            decoder.GetFrame(0, out frame);
            frame.GetSize(out uint rawW, out uint rawH);
            if (rawW > int.MaxValue || rawH > int.MaxValue)
            {
                throw new ImageBudgetException("image exceeds the pixel budget");
            }
            ImageHeaderParser.AssertImageDimensions((int)rawW, (int)rawH);

            int outW = (int)rawW;
            int outH = (int)rawH;
            IWICBitmapSource source = frame;

            if (targetMaxEdge.HasValue)
            {
                double scale = Math.Min(
                    (double)targetMaxEdge.Value / Math.Max(1, outW),
                    Math.Min((double)targetMaxEdge.Value / Math.Max(1, outH), 1.0));
                if (scale < 1.0)
                {
                    outW = Math.Max(1, (int)Math.Round(outW * scale));
                    outH = Math.Max(1, (int)Math.Round(outH * scale));
                    factory.CreateBitmapScaler(out scaler);
                    scaler.Initialize(source, (uint)outW, (uint)outH, WICBitmapInterpolationModeFant);
                    source = scaler;
                }
            }

            factory.CreateFormatConverter(out converter);
            Guid dstFormat = GUID_WICPixelFormat32bppBGRA;
            converter.Initialize(
                source,
                ref dstFormat,
                WICBitmapDitherTypeNone,
                IntPtr.Zero,
                0.0,
                WICBitmapPaletteTypeCustom);

            int stride = checked(outW * 4);
            int totalBytes = checked(stride * outH);
            byte[] pixels = new byte[totalBytes];
            GCHandle pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                converter.CopyPixels(IntPtr.Zero, (uint)stride, (uint)totalBytes, pinned.AddrOfPinnedObject());
            }
            finally
            {
                pinned.Free();
            }

            return new WicDecodedImage(outW, outH, pixels);
        }
        finally
        {
            ReleaseCom(converter);
            ReleaseCom(scaler);
            ReleaseCom(frame);
            ReleaseCom(decoder);
            ReleaseCom(factory);
            ReleaseCom(stream);
        }
    }

    private static WicDecodedImage DecodeViaGdiPlusFallback(byte[] encodedBytes, ImageDimensions expectedDims)
    {
        ImageHeaderParser.AssertImageDimensions(expectedDims);
        using var ms = new MemoryStream(encodedBytes, writable: false);
        using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
        ImageHeaderParser.AssertImageDimensions(img.Width, img.Height);

        using var argb = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(argb))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(img, new Rectangle(0, 0, argb.Width, argb.Height), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel);
        }

        int stride = checked(argb.Width * 4);
        byte[] bgra = new byte[checked(stride * argb.Height)];
        var data = argb.LockBits(new Rectangle(0, 0, argb.Width, argb.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < argb.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bgra, y * stride, stride);
            }
        }
        finally
        {
            argb.UnlockBits(data);
        }

        return new WicDecodedImage(argb.Width, argb.Height, bgra);
    }

    private static bool IsCodecMissingHResult(Exception ex)
    {
        if (ex is COMException comEx)
        {
            return comEx.HResult == WINCODEC_ERR_COMPONENTNOTFOUND
                || comEx.HResult == WINCODEC_ERR_COMPONENTINITIALIZEFAILURE;
        }
        return false;
    }

    private static IWICImagingFactory CreateFactory()
    {
        var type = Type.GetTypeFromCLSID(CLSID_WICImagingFactory2, throwOnError: false)
                ?? Type.GetTypeFromCLSID(CLSID_WICImagingFactory1, throwOnError: true)!;
        try
        {
            return (IWICImagingFactory)Activator.CreateInstance(type)!;
        }
        catch
        {
            var fallback = Type.GetTypeFromCLSID(CLSID_WICImagingFactory1, throwOnError: true)!;
            return (IWICImagingFactory)Activator.CreateInstance(fallback)!;
        }
    }

    private static void ReleaseCom(object? comObj)
    {
        if (comObj != null && Marshal.IsComObject(comObj))
        {
            try { Marshal.FinalReleaseComObject(comObj); } catch { }
        }
    }

    [DllImport("shlwapi.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Interface)]
    private static extern IStream? SHCreateMemStream([In] byte[] pInit, uint cbInit);

    [ComImport]
    [Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapSource
    {
        void GetSize(out uint puiWidth, out uint puiHeight);
        void GetPixelFormat(out Guid pPixelFormat);
        void GetResolution(out double pDpiX, out double pDpiY);
        void CopyPalette(IntPtr pIPalette);
        void CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
    }

    [ComImport]
    [Guid("3B16811B-6A43-4ec9-A813-3D930C13B940")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapFrameDecode : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(IntPtr pIPalette);
        new void CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        void GetMetadataQueryReader(out IntPtr ppIMetadataQueryReader);
        void GetColorContexts(uint cCount, IntPtr ppIColorContexts, out uint pcActualCount);
        void GetThumbnail(out IntPtr ppIThumbnail);
    }

    [ComImport]
    [Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICFormatConverter : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(IntPtr pIPalette);
        new void CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);

        void Initialize(
            [MarshalAs(UnmanagedType.Interface)] IWICBitmapSource pISource,
            [In] ref Guid dstFormat,
            int dither,
            IntPtr pIPalette,
            double alphaThresholdPercent,
            int paletteTranslate);

        void CanConvert(
            [In] ref Guid srcPixelFormat,
            [In] ref Guid dstPixelFormat,
            [MarshalAs(UnmanagedType.Bool)] out bool pfCanConvert);
    }

    [ComImport]
    [Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapScaler : IWICBitmapSource
    {
        new void GetSize(out uint puiWidth, out uint puiHeight);
        new void GetPixelFormat(out Guid pPixelFormat);
        new void GetResolution(out double pDpiX, out double pDpiY);
        new void CopyPalette(IntPtr pIPalette);
        new void CopyPixels(IntPtr prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);

        void Initialize(
            [MarshalAs(UnmanagedType.Interface)] IWICBitmapSource pISource,
            uint uiWidth,
            uint uiHeight,
            int mode);
    }

    [ComImport]
    [Guid("9EDDE9E7-8DEE-47ea-99DF-E6FAF2ED44BF")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICBitmapDecoder
    {
        void QueryCapability([MarshalAs(UnmanagedType.Interface)] IStream pIStream, out uint pdwCapability);
        void Initialize([MarshalAs(UnmanagedType.Interface)] IStream pIStream, int cacheOptions);
        void GetContainerFormat(out Guid pguidContainerFormat);
        void GetDecoderInfo(out IntPtr ppIDecoderInfo);
        void CopyPalette(IntPtr pIPalette);
        void GetMetadataQueryReader(out IntPtr ppIMetadataQueryReader);
        void GetPreview(out IntPtr ppIBitmapSource);
        void GetColorContexts(uint cCount, IntPtr ppIColorContexts, out uint pcActualCount);
        void GetThumbnail(out IntPtr ppIThumbnail);
        void GetFrameCount(out uint pCount);
        void GetFrame(uint index, [MarshalAs(UnmanagedType.Interface)] out IWICBitmapFrameDecode ppIBitmapFrame);
    }

    [ComImport]
    [Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWICImagingFactory
    {
        void CreateDecoderFromFilename(
            [MarshalAs(UnmanagedType.LPWStr)] string wzFilename,
            IntPtr pguidVendor,
            uint dwDesiredAccess,
            int metadataOptions,
            [MarshalAs(UnmanagedType.Interface)] out IWICBitmapDecoder ppIDecoder);

        void CreateDecoderFromStream(
            [MarshalAs(UnmanagedType.Interface)] IStream pIStream,
            IntPtr pguidVendor,
            int metadataOptions,
            [MarshalAs(UnmanagedType.Interface)] out IWICBitmapDecoder ppIDecoder);

        void CreateDecoderFromFileHandle(
            IntPtr hFile,
            IntPtr pguidVendor,
            int metadataOptions,
            [MarshalAs(UnmanagedType.Interface)] out IWICBitmapDecoder ppIDecoder);

        void CreateComponentInfo([In] ref Guid clsidComponent, out IntPtr ppIInfo);

        void CreateDecoder(
            [In] ref Guid guidContainerFormat,
            IntPtr pguidVendor,
            [MarshalAs(UnmanagedType.Interface)] out IWICBitmapDecoder ppIDecoder);

        void CreateEncoder([In] ref Guid guidContainerFormat, IntPtr pguidVendor, out IntPtr ppIEncoder);
        void CreatePalette(out IntPtr ppIPalette);
        void CreateFormatConverter([MarshalAs(UnmanagedType.Interface)] out IWICFormatConverter ppIFormatConverter);
        void CreateBitmapScaler([MarshalAs(UnmanagedType.Interface)] out IWICBitmapScaler ppIBitmapScaler);
    }
}
