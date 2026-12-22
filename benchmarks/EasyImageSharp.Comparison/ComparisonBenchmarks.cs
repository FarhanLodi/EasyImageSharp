using BenchmarkDotNet.Attributes;
using EasyImageSharp.Benchmarks;

namespace ImageLibraryComparison;

/// <summary>
/// The same work through each library, on the shared corpus. Every file is in memory before measuring starts, and every
/// decode ends with all pixels materialised. MemoryDiagnoser sees managed memory only, so its column says nothing about
/// SkiaSharp and Magick.NET, whose pixels live in native memory.
/// </summary>
[MemoryDiagnoser]
public class ComparisonBenchmarks
{
    public static IEnumerable<string> Libraries => Engine.Names;

    [ParamsSource(nameof(Libraries))]
    public string Library { get; set; } = "EasyImageSharp";

    private Engine engine = null!;
    private IDisposable photo = null!;
    private byte[] jpeg = [];
    private byte[] png = [];
    private byte[] webp = [];
    private byte[] thumbnailSource = [];
    private int width;
    private int height;

    [GlobalSetup]
    public void Setup()
    {
        this.engine = Engine.Create(this.Library);
        this.jpeg = Corpus.Bytes("photo.jpeg");
        this.png = Corpus.Bytes("photo.png");
        this.webp = Corpus.Bytes("photo.webp");
        this.thumbnailSource = Corpus.Bytes("batch/00.jpg");
        Truth truth = Truth.Load();
        this.width = truth.Width;
        this.height = truth.Height;
        this.photo = this.engine.FromRgba(truth.Rgba, truth.Width, truth.Height);
    }

    [GlobalCleanup]
    public void Cleanup() => this.photo.Dispose();

    [Benchmark]
    public void DecodeJpeg() => this.engine.Decode(this.jpeg).Dispose();

    [Benchmark]
    public void DecodePng() => this.engine.Decode(this.png).Dispose();

    [Benchmark]
    public void DecodeWebpLossless() => this.engine.Decode(this.webp).Dispose();

    [Benchmark]
    public void ResizeHalf() => this.engine.Resize(this.photo, this.width / 2, this.height / 2).Dispose();

    [Benchmark]
    public int EncodeJpeg() => this.engine.EncodeJpeg(this.photo, 80).Length;

    [Benchmark]
    public int EncodePng() => this.engine.EncodePng(this.photo).Length;

    [Benchmark]
    public int EncodeWebpLossy() => this.engine.EncodeWebp(this.photo, 80).Length;

    /// <summary>A 1920x1280 JPEG to a 400-pixel-wide JPEG: what a web server does all day.</summary>
    [Benchmark]
    public int Thumbnail()
    {
        using IDisposable source = this.engine.Decode(this.thumbnailSource);
        using IDisposable small = this.engine.Resize(source, 400, 267);
        return this.engine.EncodeJpeg(small, 80).Length;
    }
}
