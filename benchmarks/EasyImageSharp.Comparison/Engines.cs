using System.Reflection;
using ImageMagick;
using SkiaSharp;
using Easy = EasyImageSharp;
using EasyFormats = EasyImageSharp.Formats;
using EasyPixels = EasyImageSharp.PixelFormats;
using EasyProcessing = EasyImageSharp.Processing;
using Six = SixLabors.ImageSharp;
using SixFormats = SixLabors.ImageSharp.Formats;
using SixPixels = SixLabors.ImageSharp.PixelFormats;
using SixProcessing = SixLabors.ImageSharp.Processing;

namespace ImageLibraryComparison;

/// <summary>
/// One library behind the operations being compared. Every engine uses the same settings: a Catmull-Rom resize that
/// widens its kernel when shrinking, JPEG 4:2:0, PNG as 24-bit RGB at zlib level 6, and lossy WebP at method 4. Where a
/// library cannot match a setting, its engine says so. The bitmap is opaque to the caller.
/// </summary>
internal abstract class Engine
{
    public static readonly string[] Names = ["EasyImageSharp", "ImageSharp", "SkiaSharp", "Magick.NET"];

    public static Engine Create(string name) => name switch
    {
        "EasyImageSharp" => new EasyEngine(),
        "ImageSharp" => new SixEngine(),
        "SkiaSharp" => new SkiaEngine(),
        "Magick.NET" => new MagickEngine(),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown library."),
    };

    public abstract string Version { get; }

    public abstract IDisposable Decode(byte[] encoded);

    public abstract IDisposable FromRgba(byte[] pixels, int width, int height);

    public abstract IDisposable Resize(IDisposable image, int width, int height);

    public abstract byte[] ToRgba(IDisposable image);

    public abstract byte[] EncodeJpeg(IDisposable image, int quality);

    public abstract byte[] EncodePng(IDisposable image);

    public abstract byte[] EncodeWebp(IDisposable image, int quality);

    /// <summary>The package version. Assembly versions will not do: ImageSharp 3.1.12 calls itself 3.0.0 there.</summary>
    protected static string VersionOf(Type type)
        => type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
}

internal sealed class EasyEngine : Engine
{
    public override string Version => VersionOf(typeof(Easy.Image));

    public override IDisposable Decode(byte[] encoded) => Easy.Image.Load<EasyPixels.Rgba32>(encoded);

    public override IDisposable FromRgba(byte[] pixels, int width, int height) =>
        Easy.Image.LoadPixelData<EasyPixels.Rgba32>(pixels, width, height, width * 4);

    public override IDisposable Resize(IDisposable image, int width, int height) =>
        EasyProcessing.ProcessingExtensions.Clone(
            (Easy.Image<EasyPixels.Rgba32>)image,
            c => EasyProcessing.ProcessingExtensions.Resize(c, width, height, EasyProcessing.KnownResamplers.CatmullRom));

    public override byte[] ToRgba(IDisposable image)
    {
        var source = (Easy.Image<EasyPixels.Rgba32>)image;
        byte[] pixels = new byte[source.Width * source.Height * 4];
        source.CopyPixelDataTo(pixels);
        return pixels;
    }

    public override byte[] EncodeJpeg(IDisposable image, int quality) => Save(
        image, new EasyFormats.Jpeg.JpegEncoder { Quality = quality, ColorType = EasyFormats.Jpeg.JpegEncodingColor.YCbCrRatio420 });

    public override byte[] EncodePng(IDisposable image) => Save(
        image,
        new EasyFormats.Png.PngEncoder
        {
            ColorType = EasyFormats.Png.PngColorType.Rgb,
            CompressionLevel = System.IO.Compression.CompressionLevel.Optimal,
        });

    public override byte[] EncodeWebp(IDisposable image, int quality) => Save(
        image,
        new EasyFormats.Webp.WebpEncoder { FileFormat = EasyFormats.Webp.WebpFileFormat.Lossy, Quality = quality, Method = 4 });

    private static byte[] Save(IDisposable image, EasyFormats.IImageEncoder encoder)
    {
        using var stream = new MemoryStream();
        Easy.ImageExtensions.Save((Easy.Image<EasyPixels.Rgba32>)image, stream, encoder);
        return stream.ToArray();
    }
}

internal sealed class SixEngine : Engine
{
    public override string Version => VersionOf(typeof(Six.Image));

    public override IDisposable Decode(byte[] encoded) => Six.Image.Load<SixPixels.Rgba32>(encoded);

    public override IDisposable FromRgba(byte[] pixels, int width, int height) =>
        Six.Image.LoadPixelData<SixPixels.Rgba32>(pixels, width, height);

    public override IDisposable Resize(IDisposable image, int width, int height) =>
        SixProcessing.ProcessingExtensions.Clone(
            (Six.Image<SixPixels.Rgba32>)image,
            c => SixProcessing.ResizeExtensions.Resize(c, width, height, SixProcessing.KnownResamplers.CatmullRom));

    public override byte[] ToRgba(IDisposable image)
    {
        var source = (Six.Image<SixPixels.Rgba32>)image;
        byte[] pixels = new byte[source.Width * source.Height * 4];
        source.CopyPixelDataTo(pixels);
        return pixels;
    }

    public override byte[] EncodeJpeg(IDisposable image, int quality) => Save(
        image,
        new SixFormats.Jpeg.JpegEncoder { Quality = quality, ColorType = SixFormats.Jpeg.JpegEncodingColor.YCbCrRatio420 });

    public override byte[] EncodePng(IDisposable image) => Save(
        image,
        new SixFormats.Png.PngEncoder
        {
            ColorType = SixFormats.Png.PngColorType.Rgb,
            CompressionLevel = SixFormats.Png.PngCompressionLevel.Level6,
            FilterMethod = SixFormats.Png.PngFilterMethod.Adaptive,
        });

    public override byte[] EncodeWebp(IDisposable image, int quality) => Save(
        image,
        new SixFormats.Webp.WebpEncoder
        {
            FileFormat = SixFormats.Webp.WebpFileFormatType.Lossy,
            Quality = quality,
            Method = SixFormats.Webp.WebpEncodingMethod.Level4,
        });

    private static byte[] Save(IDisposable image, SixFormats.IImageEncoder encoder)
    {
        using var stream = new MemoryStream();
        ((Six.Image<SixPixels.Rgba32>)image).Save(stream, encoder);
        return stream.ToArray();
    }
}

/// <summary>
/// Skia's cubic samplers do not widen when shrinking, so they alias. This engine uses the filter Skia offers for
/// downscaling, trilinear mipmapping: faster and softer than the Catmull-Rom the others run. Skia's WebP encoder fixes
/// its own method.
/// </summary>
internal sealed class SkiaEngine : Engine
{
    public override string Version => VersionOf(typeof(SKBitmap));

    public override IDisposable Decode(byte[] encoded)
    {
        using SKData data = SKData.CreateCopy(encoded);
        using SKCodec codec = SKCodec.Create(data);
        var bitmap = new SKBitmap(Info(codec.Info.Width, codec.Info.Height));
        SKCodecResult result = codec.GetPixels(bitmap.Info, bitmap.GetPixels());
        return result == SKCodecResult.Success ? bitmap : throw new InvalidOperationException($"Skia: {result}");
    }

    public override IDisposable FromRgba(byte[] pixels, int width, int height)
    {
        var bitmap = new SKBitmap(Info(width, height));
        pixels.CopyTo(bitmap.GetPixelSpan());
        return bitmap;
    }

    public override IDisposable Resize(IDisposable image, int width, int height) =>
        ((SKBitmap)image).Resize(Info(width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));

    public override byte[] ToRgba(IDisposable image) => ((SKBitmap)image).GetPixelSpan().ToArray();

    public override byte[] EncodeJpeg(IDisposable image, int quality)
    {
        using SKPixmap pixmap = ((SKBitmap)image).PeekPixels();
        using SKData? data = pixmap.Encode(
            new SKJpegEncoderOptions(quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore));
        return data!.ToArray();
    }

    public override byte[] EncodePng(IDisposable image)
    {
        using SKPixmap pixmap = ((SKBitmap)image).PeekPixels();
        using SKData? data = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, 6));
        return data!.ToArray();
    }

    public override byte[] EncodeWebp(IDisposable image, int quality)
    {
        using SKPixmap pixmap = ((SKBitmap)image).PeekPixels();
        using SKData? data = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, quality));
        return data!.ToArray();
    }

    private static SKImageInfo Info(int width, int height) =>
        new(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
}

/// <summary>ImageMagick at 8 bits per channel, the closest of its builds to what the others compute.</summary>
internal sealed class MagickEngine : Engine
{
    public override string Version => VersionOf(typeof(MagickImage));

    public override IDisposable Decode(byte[] encoded) => new MagickImage(encoded);

    public override IDisposable FromRgba(byte[] pixels, int width, int height)
    {
        var image = new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGBA));
        image.HasAlpha = false;
        return image;
    }

    public override IDisposable Resize(IDisposable image, int width, int height)
    {
        var clone = (MagickImage)((MagickImage)image).Clone();
        clone.FilterType = FilterType.Catrom;
        clone.Resize(new MagickGeometry((uint)width, (uint)height) { IgnoreAspectRatio = true });
        return clone;
    }

    public override byte[] ToRgba(IDisposable image)
    {
        using IPixelCollection<byte> pixels = ((MagickImage)image).GetPixels();
        return pixels.ToByteArray(PixelMapping.RGBA)!;
    }

    public override byte[] EncodeJpeg(IDisposable image, int quality)
    {
        var source = (MagickImage)image;
        source.Quality = (uint)quality;
        source.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", "4:2:0");
        return source.ToByteArray(MagickFormat.Jpeg);
    }

    public override byte[] EncodePng(IDisposable image)
    {
        var source = (MagickImage)image;
        source.Settings.SetDefine(MagickFormat.Png, "compression-level", "6");
        source.Settings.SetDefine(MagickFormat.Png, "compression-filter", "5");
        return source.ToByteArray(MagickFormat.Png24);
    }

    public override byte[] EncodeWebp(IDisposable image, int quality)
    {
        var source = (MagickImage)image;
        source.Quality = (uint)quality;
        source.Settings.SetDefine(MagickFormat.WebP, "method", "4");
        return source.ToByteArray(MagickFormat.WebP);
    }
}
