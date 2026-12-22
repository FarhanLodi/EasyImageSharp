using System.Buffers.Binary;
using EasyImageSharp.Formats;
using EasyImageSharp.Formats.Jpeg;
using EasyImageSharp.PixelFormats;
using Xunit;

namespace EasyImageSharp.Tests;

/// <summary>
/// Old-style JPEG-in-TIFF (compression 6). Each file is built by taking a JPEG stream apart and storing the pieces in
/// one of the arrangements real writers used, so the expected pixels are those of the JPEG itself.
/// </summary>
/// <remarks>
/// The decoder was also compared by hand with libtiff 4.7.0 on the ojpeg_* photographs of libtiff's test images, which
/// are not redistributed here because their licence is unclear.
/// </remarks>
public class TiffOldJpegTests
{
    private const int Width = 45;
    private const int Height = 41;

    [Theory]
    [InlineData(JpegEncodingColor.YCbCrRatio420, 0, false)]
    [InlineData(JpegEncodingColor.YCbCrRatio420, 16, false)]
    [InlineData(JpegEncodingColor.YCbCrRatio420, 16, true)]
    [InlineData(JpegEncodingColor.YCbCrRatio422, 8, false)]
    [InlineData(JpegEncodingColor.YCbCrRatio444, 24, true)]
    [InlineData(JpegEncodingColor.Luminance, 0, true)]
    [InlineData(JpegEncodingColor.Luminance, 8, false)]
    public void TablesInTags(JpegEncodingColor color, int rowsPerStrip, bool bigEndian)
    {
        JpegParts jpeg = CreateJpeg(color, rowsPerStrip);
        var file = new TiffFile(bigEndian);
        file.AddPage(jpeg, rowsPerStrip);
        file.AddStrips(jpeg.Strips);
        file.AddTables(jpeg);
        AssertDecodesTo(jpeg, file.Build());
    }

    [Theory]
    [InlineData(JpegEncodingColor.YCbCrRatio420, 0)]
    [InlineData(JpegEncodingColor.YCbCrRatio420, 16)]
    [InlineData(JpegEncodingColor.Luminance, 16)]
    public void InterchangeHeadersWithSeparateStrips(JpegEncodingColor color, int rowsPerStrip)
    {
        JpegParts jpeg = CreateJpeg(color, rowsPerStrip);
        var file = new TiffFile(bigEndian: false);
        file.AddPage(jpeg, rowsPerStrip);
        long headers = file.Append(jpeg.Headers);
        file.Long(513, headers).Long(514, jpeg.Headers.Length);
        file.AddStrips(jpeg.Strips);
        AssertDecodesTo(jpeg, file.Build());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StripInsideACompleteInterchangeStream(bool stripStartsAtTheScan)
    {
        JpegParts jpeg = CreateJpeg(JpegEncodingColor.YCbCrRatio420, 0);
        var file = new TiffFile(bigEndian: false);
        file.AddPage(jpeg, 0);
        long stream = file.Append(jpeg.Complete);
        file.Long(513, stream).Long(514, jpeg.Complete.Length);

        // The second form points somewhere into the headers, which is of no use on its own.
        long strip = stripStartsAtTheScan ? stream + jpeg.Headers.Length : stream + 20;
        file.Long(273, strip).Long(279, stream + jpeg.Complete.Length - strip);
        AssertDecodesTo(jpeg, file.Build());
    }

    [Fact]
    public void InterchangeStreamWithoutStrips()
    {
        JpegParts jpeg = CreateJpeg(JpegEncodingColor.YCbCrRatio420, 0);
        var file = new TiffFile(bigEndian: false);
        file.AddPage(jpeg, 0);
        file.Long(513, file.Append(jpeg.Complete)).Long(514, jpeg.Complete.Length);
        AssertDecodesTo(jpeg, file.Build());
    }

    [Fact]
    public void StripIsACompleteStream_AndTheByteCountMayBeMissing()
    {
        JpegParts jpeg = CreateJpeg(JpegEncodingColor.YCbCrRatio420, 0);
        var file = new TiffFile(bigEndian: false);
        file.AddPage(jpeg, 0);
        file.Long(273, file.Append(jpeg.Complete));
        AssertDecodesTo(jpeg, file.Build());
    }

    [Fact]
    public void TilesAreCompleteStreams()
    {
        // Two tiles of 32 x 48, the second one sticking out of the 45-pixel page.
        using Image<Rgb24> left = TestPhotographs.Create(32, 48, seed: 3);
        using Image<Rgb24> right = TestPhotographs.Create(32, 48, seed: 4);
        byte[] leftJpeg = Encode(left, new JpegEncoder { ColorType = JpegEncodingColor.YCbCrRatio444 });
        byte[] rightJpeg = Encode(right, new JpegEncoder { ColorType = JpegEncodingColor.YCbCrRatio444 });
        var file = new TiffFile(bigEndian: false);
        file.Long(256, Width).Long(257, Height).Short(258, 8, 8, 8).Short(259, 6).Short(262, 6).Short(277, 3).Long(322, 32).Long(323, 48);
        long a = file.Append(leftJpeg);
        long b = file.Append(rightJpeg);
        file.Long(324, a, b).Long(325, leftJpeg.Length, rightJpeg.Length);

        using Image<Rgb24> actual = Image.Load<Rgb24>(file.Build());
        using Image<Rgb24> expectedLeft = Image.Load<Rgb24>(leftJpeg);
        using Image<Rgb24> expectedRight = Image.Load<Rgb24>(rightJpeg);
        Assert.Equal((Width, Height), (actual.Width, actual.Height));
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<Rgb24> row = actual.Frames.RootFrame.GetRowSpan(y);
            Assert.True(row[..32].SequenceEqual(expectedLeft.Frames.RootFrame.GetRowSpan(y)));
            Assert.True(row[32..].SequenceEqual(expectedRight.Frames.RootFrame.GetRowSpan(y)[..(Width - 32)]));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReferenceBlackWhite_ScalesVideoRange(bool rationals)
    {
        // A flat image with luma 126 or so and neutral chroma: (y - 16) * 255 / 219 after scaling.
        using var flat = new Image<Rgb24>(16, 16, new Rgb24(126, 126, 126));
        JpegParts jpeg = JpegParts.Split(Encode(flat, new JpegEncoder { ColorType = JpegEncodingColor.YCbCrRatio444, Quality = 100, OptimizeHuffmanTables = false }));
        var file = new TiffFile(bigEndian: true);
        file.AddPage(jpeg, 0);
        file.AddStrips(jpeg.Strips);
        file.AddTables(jpeg);
        long[] range = { 16, 235, 128, 240, 128, 240 };
        _ = rationals ? file.Rational(532, range) : file.Long(532, range);

        using Image<Rgb24> actual = Image.Load<Rgb24>(file.Build());
        Rgb24 pixel = actual[8, 8];
        Assert.InRange(pixel.R, 127, 129);
        Assert.Equal(pixel.R, pixel.G);
        Assert.Equal(pixel.R, pixel.B);
    }

    [Fact]
    public void MissingTablesAreReportedAsInvalid()
    {
        JpegParts jpeg = CreateJpeg(JpegEncodingColor.YCbCrRatio420, 0);
        var file = new TiffFile(bigEndian: false);
        file.AddPage(jpeg, 0);
        file.AddStrips(jpeg.Strips);
        Assert.Throws<InvalidImageContentException>(() => Image.Load<Rgb24>(file.Build()));
    }

    [Fact]
    public void OverlappingStripsAreRejectedBeforeTheyAreCopied()
    {
        JpegParts jpeg = CreateJpeg(JpegEncodingColor.YCbCrRatio420, 0);
        var file = new TiffFile(bigEndian: false);
        file.AddPage(jpeg, 0);
        file.AddTables(jpeg);
        long strip = file.Append(new byte[2_000_000]);
        file.Long(257, 16 * 1000).Long(278, 16);
        file.Long(273, Enumerable.Repeat(strip, 1000).ToArray()).Long(279, Enumerable.Repeat(2_000_000L, 1000).ToArray());
        byte[] tiff = file.Build();

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidImageContentException>(() => Image.Load<Rgb24>(tiff));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 20_000_000);
    }

    [Fact]
    public void DamagedFilesFailCleanly()
    {
        JpegParts jpeg = CreateJpeg(JpegEncodingColor.YCbCrRatio420, 16);
        var file = new TiffFile(bigEndian: false);
        file.AddPage(jpeg, 16);
        long headers = file.Append(jpeg.Headers);
        file.Long(513, headers).Long(514, jpeg.Headers.Length);
        file.AddStrips(jpeg.Strips);
        file.AddTables(jpeg);
        byte[] valid = file.Build();
        var random = new Random(17);
        for (int i = 0; i < 1500; i++)
        {
            byte[] damaged = (byte[])valid.Clone();
            for (int n = random.Next(1, 5); n > 0; n--)
            {
                damaged[random.Next(8, damaged.Length)] = (byte)random.Next(256);
            }

            if (i % 5 == 0)
            {
                Array.Resize(ref damaged, random.Next(8, damaged.Length));
            }

            try
            {
                Image.Load<Rgb24>(damaged, new DecoderOptions { MaxPixels = 1_000_000 }).Dispose();
            }
            catch (Exception e) when (e is ImageFormatException or NotSupportedException)
            {
            }
        }
    }

    // ----- Support -----

    private static void AssertDecodesTo(JpegParts jpeg, byte[] tiff)
    {
        using Image<Rgb24> expected = Image.Load<Rgb24>(jpeg.Complete);
        using Image<Rgb24> actual = Image.Load<Rgb24>(tiff);
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        Assert.True(expected.Frames.RootFrame.PixelSpan.SequenceEqual(actual.Frames.RootFrame.PixelSpan), "The pages differ.");
    }

    private static JpegParts CreateJpeg(JpegEncodingColor color, int rowsPerStrip)
    {
        using Image<Rgb24> source = TestPhotographs.Create(Width, Height, seed: 9);
        (int h, int v) = color switch
        {
            JpegEncodingColor.YCbCrRatio420 => (2, 2),
            JpegEncodingColor.YCbCrRatio422 => (2, 1),
            _ => (1, 1),
        };
        int mcusPerRow = (Width + (8 * h) - 1) / (8 * h);
        return JpegParts.Split(Encode(
            source,
            new JpegEncoder { ColorType = color, OptimizeHuffmanTables = false, RestartInterval = rowsPerStrip > 0 ? rowsPerStrip / (8 * v) * mcusPerRow : null }));
    }

    private static byte[] Encode(Image<Rgb24> image, JpegEncoder encoder)
    {
        using var stream = new MemoryStream();
        image.Save(stream, encoder);
        return stream.ToArray();
    }

    /// <summary>A JPEG stream cut into its headers, its bare tables and its restart intervals.</summary>
    private sealed class JpegParts
    {
        public required byte[] Complete { get; init; }

        public byte[] Headers { get; private set; } = Array.Empty<byte>();

        public List<byte[]> Strips { get; } = new();

        public Dictionary<int, byte[]> Quantization { get; } = new();

        public Dictionary<int, byte[]> Huffman { get; } = new();

        public int Components { get; private set; }

        public int Sampling { get; private set; }

        public int Width { get; private set; }

        public int Height { get; private set; }

        public static JpegParts Split(byte[] jpeg)
        {
            var parts = new JpegParts { Complete = jpeg };
            int position = 2;
            while (true)
            {
                byte marker = jpeg[position + 1];
                int length = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(position + 2));
                byte[] payload = jpeg.AsSpan(position + 4, length - 2).ToArray();
                position += 2 + length;
                switch (marker)
                {
                    case 0xDB:
                        for (int i = 0; i < payload.Length; i += 65)
                        {
                            parts.Quantization[payload[i]] = payload.AsSpan(i + 1, 64).ToArray();
                        }

                        break;
                    case 0xC4:
                        for (int i = 0; i < payload.Length;)
                        {
                            int size = 16 + payload.AsSpan(i + 1, 16).ToArray().Sum(b => b);
                            parts.Huffman[payload[i]] = payload.AsSpan(i + 1, size).ToArray();
                            i += 1 + size;
                        }

                        break;
                    case 0xC0:
                        parts.Height = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(1));
                        parts.Width = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(3));
                        parts.Components = payload[5];
                        parts.Sampling = payload[7];
                        break;
                }

                if (marker == 0xDA)
                {
                    break;
                }
            }

            parts.Headers = jpeg[..position];
            int start = position;
            for (; position + 1 < jpeg.Length; position++)
            {
                if (jpeg[position] == 0xFF && jpeg[position + 1] is >= 0xD0 and <= 0xD9)
                {
                    parts.Strips.Add(jpeg[start..position]);
                    start = position + 2;
                }
            }

            return parts;
        }
    }

    /// <summary>Writes a single-page classic TIFF: data first, then the directory.</summary>
    private sealed class TiffFile
    {
        private readonly bool bigEndian;
        private readonly MemoryStream data = new();
        private readonly SortedDictionary<int, (int Type, int Count, byte[] Value)> tags = new();

        public TiffFile(bool bigEndian)
        {
            this.bigEndian = bigEndian;
            this.data.Write(new byte[8]);
        }

        public long Append(byte[] bytes)
        {
            long offset = this.data.Length;
            this.data.Write(bytes);
            return offset;
        }

        public TiffFile Short(int tag, params long[] values)
        {
            this.tags[tag] = (3, values.Length, values.SelectMany(v => this.Bytes((ushort)v)).ToArray());
            return this;
        }

        public TiffFile Long(int tag, params long[] values)
        {
            this.tags[tag] = (4, values.Length, values.SelectMany(v => this.Bytes((uint)v)).ToArray());
            return this;
        }

        public TiffFile Rational(int tag, params long[] values)
        {
            this.tags[tag] = (5, values.Length, values.SelectMany(v => this.Bytes((uint)(v * 10)).Concat(this.Bytes(10u))).ToArray());
            return this;
        }

        public void AddPage(JpegParts jpeg, int rowsPerStrip)
        {
            this.Long(256, jpeg.Width).Long(257, jpeg.Height).Short(259, 6).Short(512, 1);
            this.Short(258, Enumerable.Repeat(8L, jpeg.Components).ToArray()).Short(277, jpeg.Components);
            this.Short(262, jpeg.Components == 1 ? 1 : 6);
            if (rowsPerStrip > 0)
            {
                this.Long(278, rowsPerStrip);
            }

            if (jpeg.Components == 3)
            {
                this.Short(530, jpeg.Sampling >> 4, jpeg.Sampling & 15);
            }
        }

        public void AddStrips(List<byte[]> strips)
        {
            this.Long(273, strips.Select(this.Append).ToArray());
            this.Long(279, strips.Select(s => (long)s.Length).ToArray());
        }

        public void AddTables(JpegParts jpeg)
        {
            long[] Offsets(Func<int, byte[]> table) => Enumerable.Range(0, jpeg.Components).Select(c => this.Append(table(Math.Min(c, 1)))).ToArray();
            this.Long(519, Offsets(c => jpeg.Quantization[c]));
            this.Long(520, Offsets(c => jpeg.Huffman[c]));
            this.Long(521, Offsets(c => jpeg.Huffman[0x10 | c]));
        }

        public byte[] Build()
        {
            var values = new List<(int Tag, int Type, int Count, byte[] Field)>();
            foreach ((int tag, (int type, int count, byte[] value)) in this.tags)
            {
                byte[] field = value.Length <= 4 ? value.Concat(new byte[4 - value.Length]).ToArray() : this.Bytes((uint)this.Append(value));
                values.Add((tag, type, count, field));
            }

            uint directory = (uint)this.data.Length;
            this.data.Write(this.Bytes((ushort)values.Count));
            foreach ((int tag, int type, int count, byte[] field) in values)
            {
                this.data.Write(this.Bytes((ushort)tag));
                this.data.Write(this.Bytes((ushort)type));
                this.data.Write(this.Bytes((uint)count));
                this.data.Write(field);
            }

            this.data.Write(new byte[4]);
            byte[] file = this.data.ToArray();
            (this.bigEndian ? "MM"u8 : "II"u8).CopyTo(file);
            this.Bytes((ushort)42).CopyTo(file, 2);
            this.Bytes(directory).CopyTo(file, 4);
            return file;
        }

        private byte[] Bytes(ushort value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            return this.bigEndian == BitConverter.IsLittleEndian ? bytes.Reverse().ToArray() : bytes;
        }

        private byte[] Bytes(uint value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            return this.bigEndian == BitConverter.IsLittleEndian ? bytes.Reverse().ToArray() : bytes;
        }
    }
}
