using System.IO.Compression;
using EasyImageSharp.Formats;
using EasyImageSharp.Formats.Jpeg;
using EasyImageSharp.Formats.Png;
using EasyImageSharp.Formats.Webp;
using EasyImageSharp.PixelFormats;
using EasyImageSharp.Processing;
using Xunit;

namespace EasyImageSharp.Tests;

/// <summary>
/// The encoders' and decoders' fast paths against their references: vector kernels against scalar code, many threads
/// against one, and resizing against an independent evaluation in double precision.
/// </summary>
public class FastPathEquivalenceTests
{
    [Theory]
    [InlineData(JpegEncodingColor.YCbCrRatio420, true, 0)]
    [InlineData(JpegEncodingColor.YCbCrRatio420, false, 0)]
    [InlineData(JpegEncodingColor.YCbCrRatio420, true, 7)]
    [InlineData(JpegEncodingColor.YCbCrRatio422, true, 0)]
    [InlineData(JpegEncodingColor.YCbCrRatio444, true, 1000)]
    [InlineData(JpegEncodingColor.YCbCrRatio444, false, 5)]
    [InlineData(JpegEncodingColor.Luminance, true, 3)]
    [InlineData(JpegEncodingColor.Rgb, true, 0)]
    public void JpegEncoding_IsTheSameOnEveryPath(JpegEncodingColor color, bool optimise, int restartInterval)
    {
        foreach ((int width, int height) in new[] { (1, 1), (17, 33), (203, 157), (256, 128) })
        {
            using Image<Rgb24> source = TestPhotographs.Create(width, height, seed: width);
            AssertSameOnEveryPath(
                source,
                () => new JpegEncoder { ColorType = color, OptimizeHuffmanTables = optimise, RestartInterval = restartInterval > 0 ? restartInterval : null },
                $"{color} {width}x{height}");
        }
    }

    [Fact]
    public void JpegOptimisedTables_ChangeTheSizeButNotThePixels()
    {
        using Image<Rgb24> source = TestPhotographs.Create(203, 157, seed: 5);
        byte[] standard = Encode(source, new JpegEncoder { OptimizeHuffmanTables = false });
        byte[] optimised = Encode(source, new JpegEncoder());
        Assert.True(optimised.Length < standard.Length, $"{optimised.Length} against {standard.Length} bytes.");
        using Image<Rgb24> a = Image.Load<Rgb24>(standard);
        using Image<Rgb24> b = Image.Load<Rgb24>(optimised);
        Assert.True(a.Frames.RootFrame.PixelSpan.SequenceEqual(b.Frames.RootFrame.PixelSpan));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public void WebpLossyEncoding_IsTheSameOnEveryPath(int method)
    {
        foreach ((int width, int height) in new[] { (1, 1), (17, 200), (203, 157), (400, 40) })
        {
            using Image<Rgb24> source = TestPhotographs.Create(width, height, seed: width);
            AssertSameOnEveryPath(
                source, () => new WebpEncoder { FileFormat = WebpFileFormat.Lossy, Quality = 70, Method = method }, $"method {method} {width}x{height}");
        }
    }

    [Fact]
    public void WebpLosslessDecoding_OfAnyPrefixNeverFailsUnexpectedly()
    {
        // Cuts land in every state of the fast loop, which must hand the tail over to the checked one.
        using Image<Rgba32> source = Noise(61, 23);
        byte[] complete = Encode(source, new WebpEncoder { FileFormat = WebpFileFormat.Lossless });
        using (Image<Rgba32> decoded = Image.Load<Rgba32>(complete))
        {
            Assert.True(source.Frames.RootFrame.PixelSpan.SequenceEqual(decoded.Frames.RootFrame.PixelSpan));
        }

        for (int removed = 1; removed < complete.Length - 30; removed += removed < 40 ? 1 : 37)
        {
            byte[] cut = complete[..^removed];
            BitConverter.TryWriteBytes(cut.AsSpan(4), cut.Length - 8);
            BitConverter.TryWriteBytes(cut.AsSpan(16), cut.Length - 20);
            try
            {
                Image.Load<Rgba32>(cut).Dispose();
                Assert.True(removed < 4, $"A stream missing {removed} bytes decoded.");
            }
            catch (ImageFormatException)
            {
            }
        }
    }

    public static TheoryData<PngColorType, PngBitDepth> PngLayouts() => new()
    {
        { PngColorType.Rgb, PngBitDepth.Bit8 },
        { PngColorType.RgbWithAlpha, PngBitDepth.Bit8 },
        { PngColorType.Rgb, PngBitDepth.Bit16 },
        { PngColorType.RgbWithAlpha, PngBitDepth.Bit16 },
        { PngColorType.Grayscale, PngBitDepth.Bit8 },
        { PngColorType.GrayscaleWithAlpha, PngBitDepth.Bit8 },
    };

    [Theory]
    [MemberData(nameof(PngLayouts))]
    public void PngFilters_AreUndoneTheSameWithAndWithoutVectors(PngColorType color, PngBitDepth depth)
    {
        foreach (int width in new[] { 1, 2, 3, 5, 16, 67 })
        {
            using Image<Rgba32> source = Noise(width, 19);
            byte[]? unfiltered = null;
            foreach (PngFilterMethod filter in Enum.GetValues<PngFilterMethod>())
            {
                byte[] png = Encode(source, new PngEncoder { ColorType = color, BitDepth = depth, FilterMethod = filter, CompressionLevel = CompressionLevel.Fastest });
                byte[] vector = WithScalar(false, () => Pixels(png));
                byte[] scalar = WithScalar(true, () => Pixels(png));
                Assert.True(vector.AsSpan().SequenceEqual(scalar), $"{filter} at width {width}: vector and scalar differ.");
                unfiltered ??= vector;
                Assert.True(vector.AsSpan().SequenceEqual(unfiltered), $"{filter} at width {width}: pixels depend on the filter.");
            }
        }
    }

    [Theory]
    [InlineData("CatmullRom", 97, 61)]
    [InlineData("CatmullRom", 400, 211)]
    [InlineData("Triangle", 50, 33)]
    [InlineData("Lanczos3", 131, 77)]
    [InlineData("Lanczos3", 301, 190)]
    public void Resize_StaysWithinOneLevelOfADoublePrecisionReference(string name, int width, int height)
    {
        IResampler sampler = name switch
        {
            "CatmullRom" => KnownResamplers.CatmullRom,
            "Triangle" => KnownResamplers.Triangle,
            _ => KnownResamplers.Lanczos3,
        };
        using Image<Rgb24> source = TestPhotographs.Create(203, 157, seed: 31);
        using Image<Rgb24> actual = source.Clone(c => c.Resize(width, height, sampler));

        double[,] horizontal = Weights(source.Width, width, sampler);
        double[,] vertical = Weights(source.Height, height, sampler);
        var input = new double[source.Height, source.Width, 3];
        for (int y = 0; y < source.Height; y++)
        {
            Span<Rgb24> row = source.Frames.RootFrame.GetRowSpan(y);
            for (int x = 0; x < source.Width; x++)
            {
                (input[y, x, 0], input[y, x, 1], input[y, x, 2]) = (row[x].R, row[x].G, row[x].B);
            }
        }

        var middle = new double[source.Height, width, 3];
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                for (int k = 0; k < source.Width; k++)
                {
                    double weight = horizontal[x, k];
                    if (weight != 0)
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            middle[y, x, c] += weight * input[y, k, c];
                        }
                    }
                }
            }
        }

        int wrong = 0;
        for (int y = 0; y < height; y++)
        {
            Span<Rgb24> row = actual.Frames.RootFrame.GetRowSpan(y);
            for (int x = 0; x < width; x++)
            {
                Span<byte> channels = [row[x].R, row[x].G, row[x].B];
                for (int c = 0; c < 3; c++)
                {
                    double sum = 0;
                    for (int k = 0; k < source.Height; k++)
                    {
                        sum += vertical[y, k] * middle[k, x, c];
                    }

                    // Half a level of rounding plus single-precision noise; only near-ties may round the other way.
                    double error = Math.Abs(Math.Clamp(sum, 0, 255) - channels[c]);
                    Assert.True(error < 0.51, $"({x}, {y}) channel {c}: {channels[c]} for {sum}.");
                    wrong += error > 0.5 ? 1 : 0;
                }
            }
        }

        Assert.True(wrong <= width * height * 3 / 500, $"{wrong} samples round differently.");
    }

    // ----- Support -----

    /// <summary>Normalised weights of a centre-aligned resampling whose kernel widens when shrinking; the edge samples repeat outwards.</summary>
    private static double[,] Weights(int sourceSize, int targetSize, IResampler sampler)
    {
        double scale = sourceSize / (double)targetSize;
        double stretch = Math.Max(scale, 1);
        var weights = new double[targetSize, sourceSize];
        for (int i = 0; i < targetSize; i++)
        {
            double centre = ((i + 0.5) * scale) - 0.5;
            double total = 0;
            int reach = (int)Math.Ceiling(sampler.Radius * stretch) + 1;
            for (int k = (int)centre - reach; k <= (int)centre + reach; k++)
            {
                double distance = (k - centre) / stretch;
                double weight = Math.Abs(distance) < sampler.Radius ? sampler.GetValue((float)distance) : 0;
                weights[i, Math.Clamp(k, 0, sourceSize - 1)] += weight;
                total += weight;
            }

            for (int k = 0; k < sourceSize; k++)
            {
                weights[i, k] /= total;
            }
        }

        return weights;
    }

    private static void AssertSameOnEveryPath(Image<Rgb24> source, Func<IImageEncoder> encoder, string what)
    {
        byte[] reference = WithThreads(1, () => WithScalar(true, () => Encode(source, encoder())));
        Assert.True(reference.AsSpan().SequenceEqual(WithThreads(1, () => Encode(source, encoder()))), $"{what}: vector output differs.");
        Assert.True(reference.AsSpan().SequenceEqual(WithThreads(6, () => Encode(source, encoder()))), $"{what}: parallel output differs.");
    }

    private static T WithThreads<T>(int degree, Func<T> body)
    {
        // Small work items, so that these small images really are split up.
        (int previousDegree, int previousPixels) = (Configuration.Default.MaxDegreeOfParallelism, Configuration.Default.MinimumPixelsPerTask);
        Configuration.Default.MaxDegreeOfParallelism = degree;
        Configuration.Default.MinimumPixelsPerTask = 256;
        try
        {
            return body();
        }
        finally
        {
            Configuration.Default.MaxDegreeOfParallelism = previousDegree;
            Configuration.Default.MinimumPixelsPerTask = previousPixels;
        }
    }

    private static T WithScalar<T>(bool scalar, Func<T> body)
    {
        bool previous = SimdConfig.ForceScalarFallback;
        SimdConfig.ForceScalarFallback = scalar;
        try
        {
            return body();
        }
        finally
        {
            SimdConfig.ForceScalarFallback = previous;
        }
    }

    private static byte[] Encode<TPixel>(Image<TPixel> image, IImageEncoder encoder)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        using var stream = new MemoryStream();
        image.Save(stream, encoder);
        return stream.ToArray();
    }

    private static byte[] Pixels(byte[] encoded)
    {
        using Image<Rgba64> image = Image.Load<Rgba64>(encoded);
        var bytes = new byte[image.Width * image.Height * 8];
        image.CopyPixelDataTo(bytes);
        return bytes;
    }

    private static Image<Rgba32> Noise(int width, int height)
    {
        var random = new Random((width * 397) + height);
        var image = new Image<Rgba32>(width, height);
        for (int y = 0; y < height; y++)
        {
            foreach (ref Rgba32 pixel in image.Frames.RootFrame.GetRowSpan(y))
            {
                pixel = new Rgba32((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
            }
        }

        return image;
    }
}
