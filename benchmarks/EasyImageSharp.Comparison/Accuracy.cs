using System.Globalization;
using System.Text;
using EasyImageSharp.Benchmarks;

namespace ImageLibraryComparison;

/// <summary>The photograph's true pixels, read from the uncompressed PPM without using any imaging library.</summary>
internal sealed record Truth(byte[] Rgba, int Width, int Height)
{
    public static Truth Load()
    {
        byte[] file = Corpus.Bytes("photo.ppm");
        int position = 0;
        string[] header = new string[4];
        for (int i = 0; i < header.Length; i++)
        {
            int start = position;
            while (!char.IsWhiteSpace((char)file[position]))
            {
                position++;
            }

            header[i] = Encoding.ASCII.GetString(file, start, position - start);
            position++;
        }

        if (header[0] != "P6" || header[3] != "255")
        {
            throw new InvalidDataException("photo.ppm is not an 8-bit binary PPM.");
        }

        int width = int.Parse(header[1], CultureInfo.InvariantCulture);
        int height = int.Parse(header[2], CultureInfo.InvariantCulture);
        byte[] rgba = new byte[width * height * 4];
        for (int source = position, target = 0; target < rgba.Length; source += 3, target += 4)
        {
            rgba[target] = file[source];
            rgba[target + 1] = file[source + 1];
            rgba[target + 2] = file[source + 2];
            rgba[target + 3] = 255;
        }

        return new Truth(rgba, width, height);
    }
}

/// <summary>
/// Measures how close each library's output is to the right answer. Lossless files are compared with the original
/// pixels, resizes with a double-precision Catmull-Rom convolution computed here, and lossy files are decoded by one
/// decoder (Skia: libjpeg-turbo and libwebp) whichever library wrote them.
/// </summary>
internal static class Accuracy
{
    public static string Report()
    {
        Truth truth = Truth.Load();
        var sb = new StringBuilder();
        Engine neutral = Engine.Create("SkiaSharp");
        double[] half = ReferenceResize(truth, truth.Width / 2, truth.Height / 2);
        double[] odd = ReferenceResize(truth, 1000, 663);

        sb.AppendLine("PSNR in dB, higher is better; `exact` means every pixel matches. In brackets, the largest single-channel error.");
        sb.AppendLine();
        sb.AppendLine("| Check | " + string.Join(" | ", Engine.Names) + " |");
        sb.AppendLine("|---|" + string.Concat(Enumerable.Repeat("---:|", Engine.Names.Length)));

        Row("PNG decode vs original", e => Decode(e, "photo.png"));
        Row("WebP lossless decode vs original", e => Decode(e, "photo.webp"));
        Row("JPEG decode vs original", e => Decode(e, "photo.jpeg"));
        Row("Resize ×0.5 vs reference", e => Resize(e, half, truth.Width / 2, truth.Height / 2));
        Row("Resize to 1000×663 vs reference", e => Resize(e, odd, 1000, 663));
        foreach (int quality in new[] { 50, 80, 90 })
        {
            Row($"JPEG encode, quality {quality}", e => Lossy(e.EncodeJpeg, e, quality));
        }

        foreach (int quality in new[] { 50, 80 })
        {
            Row($"WebP encode, quality {quality}", e => Lossy(e.EncodeWebp, e, quality));
        }

        Row("PNG encode, size", e =>
        {
            using IDisposable image = e.FromRgba(truth.Rgba, truth.Width, truth.Height);
            byte[] encoded = e.EncodePng(image);
            using IDisposable decoded = neutral.Decode(encoded);
            return neutral.ToRgba(decoded).AsSpan().SequenceEqual(truth.Rgba) ? Kilobytes(encoded) : "WRONG PIXELS";
        });
        return sb.ToString();

        void Row(string name, Func<Engine, string> measure) =>
            sb.AppendLine($"| {name} | " + string.Join(" | ", Engine.Names.Select(n => measure(Engine.Create(n)))) + " |");

        string Decode(Engine engine, string file)
        {
            using IDisposable image = engine.Decode(Corpus.Bytes(file));
            return Compare(engine.ToRgba(image), i => truth.Rgba[i], truth.Width, truth.Height, 0);
        }

        string Resize(Engine engine, double[] expected, int width, int height)
        {
            using IDisposable image = engine.FromRgba(truth.Rgba, truth.Width, truth.Height);
            using IDisposable small = engine.Resize(image, width, height);

            // Libraries treat pixels beyond the edge differently and none is wrong, so the border is left out.
            return Compare(engine.ToRgba(small), i => expected[i], width, height, 4);
        }

        string Lossy(Func<IDisposable, int, byte[]> encode, Engine engine, int quality)
        {
            using IDisposable image = engine.FromRgba(truth.Rgba, truth.Width, truth.Height);
            byte[] encoded = encode(image, quality);
            using IDisposable decoded = neutral.Decode(encoded);
            string psnr = Compare(neutral.ToRgba(decoded), i => truth.Rgba[i], truth.Width, truth.Height, 0, showWorst: false);
            return $"{psnr}, {Kilobytes(encoded)}";
        }
    }

    private static string Kilobytes(byte[] encoded) =>
        string.Create(CultureInfo.InvariantCulture, $"{encoded.Length / 1024.0:N0} KB");

    private static string Compare(
        byte[] actual, Func<int, double> expected, int width, int height, int border, bool showWorst = true)
    {
        double squares = 0;
        double worst = 0;
        long count = 0;
        for (int y = border; y < height - border; y++)
        {
            for (int x = border; x < width - border; x++)
            {
                int pixel = ((y * width) + x) * 4;
                for (int channel = 0; channel < 3; channel++)
                {
                    double error = Math.Abs(actual[pixel + channel] - expected(pixel + channel));
                    squares += error * error;
                    worst = Math.Max(worst, error);
                    count++;
                }
            }
        }

        if (worst == 0)
        {
            return "exact";
        }

        double psnr = 10 * Math.Log10(255.0 * 255.0 * count / squares);
        return showWorst
            ? string.Create(CultureInfo.InvariantCulture, $"{psnr:F2} ({worst:F1})")
            : string.Create(CultureInfo.InvariantCulture, $"{psnr:F2}");
    }

    private static double[] ReferenceResize(Truth source, int width, int height)
    {
        (int Start, double[] Weights)[] columns = Kernel(source.Width, width);
        (int Start, double[] Weights)[] rows = Kernel(source.Height, height);
        double[] across = new double[width * source.Height * 4];
        Parallel.For(0, source.Height, y =>
        {
            for (int x = 0; x < width; x++)
            {
                (int start, double[] weights) = columns[x];
                for (int channel = 0; channel < 3; channel++)
                {
                    double sum = 0;
                    for (int i = 0; i < weights.Length; i++)
                    {
                        sum += weights[i] * source.Rgba[((((y * source.Width) + start + i) * 4) + channel)];
                    }

                    across[(((y * width) + x) * 4) + channel] = sum;
                }
            }
        });

        double[] result = new double[width * height * 4];
        Parallel.For(0, height, y =>
        {
            (int start, double[] weights) = rows[y];
            for (int x = 0; x < width; x++)
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    double sum = 0;
                    for (int i = 0; i < weights.Length; i++)
                    {
                        sum += weights[i] * across[((((start + i) * width) + x) * 4) + channel];
                    }

                    // An ideal 8-bit result: rounded once, at the end.
                    result[(((y * width) + x) * 4) + channel] =
                        Math.Clamp(Math.Round(sum, MidpointRounding.AwayFromZero), 0, 255);
                }
            }
        });
        return result;
    }

    private static (int Start, double[] Weights)[] Kernel(int source, int target)
    {
        double scale = (double)source / target;
        double stretch = Math.Max(1, scale);
        var kernel = new (int, double[])[target];
        for (int i = 0; i < target; i++)
        {
            double centre = ((i + 0.5) * scale) - 0.5;
            int first = Math.Max(0, (int)Math.Ceiling(centre - (2 * stretch)));
            int last = Math.Min(source - 1, (int)Math.Floor(centre + (2 * stretch)));
            double[] weights = new double[last - first + 1];
            for (int j = 0; j < weights.Length; j++)
            {
                weights[j] = CatmullRom((first + j - centre) / stretch);
            }

            double sum = weights.Sum();
            kernel[i] = (first, Array.ConvertAll(weights, w => w / sum));
        }

        return kernel;
    }

    private static double CatmullRom(double x)
    {
        x = Math.Abs(x);
        return x < 1 ? (((1.5 * x) - 2.5) * x * x) + 1
            : x < 2 ? ((((-0.5 * x) + 2.5) * x) - 4) * x + 2
            : 0;
    }
}
