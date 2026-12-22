using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using EasyImageSharp.Metadata;
using EasyImageSharp.PixelFormats;

namespace EasyImageSharp.Formats.Jpeg;

/// <summary>
/// The JPEG encoding pipeline behind <see cref="JpegEncoder"/>: component layout, colour conversion and chroma
/// subsampling, forward DCT + quantisation into coefficient blocks (parallel over MCU rows), header/segment
/// writing, and Huffman coding of sequential scans. Progressive scan coding lives in
/// <see cref="JpegProgressiveEncoder"/>.
/// </summary>
/// <remarks>
/// Interleaved baseline output is processed in horizontal strips of MCU rows whose coefficients are computed in
/// parallel, so coefficient memory stays bounded (a few MB) regardless of image size. With the standard Huffman tables
/// each strip is entropy coded at once; with optimised tables its symbols are recorded compactly (see
/// <see cref="JpegSymbolBuffer"/>) and written once the whole image has been counted. Every other configuration
/// (progressive, non-interleaved scans, trellis quantisation with optimised tables) needs all coefficients before the
/// first scan can be written and therefore keeps one <c>short</c> per coefficient for the whole image, like libjpeg's
/// full-image coefficient buffer. Trellis quantisation with optimised tables runs the front end over that buffer
/// twice, the second time with the trellis's rate model fitted to the first pass's coefficients.
/// <para>
/// The front end works one MCU row at a time on caller-supplied <see cref="BandBuffers"/>, fed one pixel row at a
/// time; the whole-image paths drive it from an <see cref="ImageFrame{TPixel}"/> and <see cref="JpegScanlineSink"/>
/// drives it from rows pushed by its caller, so both produce exactly the same coefficients.
/// </para>
/// </remarks>
internal sealed class JpegEncoderCore
{
    /// <summary>Approximate size of the coefficient buffer per strip in streaming mode.</summary>
    private const int TargetStripBytes = 4 << 20;

    /// <summary>Undoes the fixed-point scale <see cref="JpegColorConverter"/> applies to its samples.</summary>
    private const float Unscale = 1f / JpegColorConverter.SampleScale;

    private readonly int quality;
    private readonly int chromaQuality;
    private readonly JpegQuantizationPreset preset;
    private readonly bool trellis;
    private readonly JpegEncodingColor colorType;
    private readonly bool interleaved;
    private readonly int restartInterval;
    private readonly bool progressive;
    private readonly int progressiveScans;
    private readonly bool optimizeHuffman;

    private int width;
    private int height;
    private int maxH;
    private int maxV;
    private int mcusX;
    private int mcusY;
    private Component[] components = Array.Empty<Component>();

    // Index 0: luminance table, index 1: chrominance table (both in natural order).
    private readonly ushort[][] quantTables = new ushort[2][];
    private readonly float[][] reciprocalTables = new float[2][];
    private readonly JpegHuffmanTable?[] dcTables = new JpegHuffmanTable?[2];
    private readonly JpegHuffmanTable?[] acTables = new JpegHuffmanTable?[2];
    private readonly bool[] dcTableWritten = new bool[2];
    private readonly bool[] acTableWritten = new bool[2];

    public JpegEncoderCore(Settings settings)
    {
        this.quality = settings.Quality;
        this.chromaQuality = settings.ChromaQuality;
        this.preset = settings.Preset;
        this.trellis = settings.Trellis;
        this.colorType = settings.ColorType;
        this.interleaved = settings.Interleaved;
        this.restartInterval = settings.RestartInterval;
        this.progressive = settings.Progressive;
        this.progressiveScans = settings.ProgressiveScans;
        this.optimizeHuffman = settings.OptimizeHuffman;
    }

    /// <summary>The resolved encoder options (colour type already adjusted for the pixel type).</summary>
    internal readonly record struct Settings(
        int Quality,
        int ChromaQuality,
        JpegQuantizationPreset Preset,
        bool Trellis,
        JpegEncodingColor ColorType,
        bool Interleaved,
        int RestartInterval,
        bool Progressive,
        int ProgressiveScans,
        bool OptimizeHuffman);

    /// <summary>The frame's components, in frame-header order (valid after <see cref="Initialize"/>).</summary>
    internal Component[] Components => this.components;

    /// <summary>Image width in pixels (valid after <see cref="Initialize"/>).</summary>
    internal int Width => this.width;

    /// <summary>Image height in pixels (valid after <see cref="Initialize"/>).</summary>
    internal int Height => this.height;

    /// <summary>MCUs per MCU row.</summary>
    internal int McusPerRow => this.mcusX;

    /// <summary>MCU rows in the frame.</summary>
    internal int McuRows => this.mcusY;

    /// <summary>Pixel rows per MCU row: 8 times the largest vertical sampling factor.</summary>
    internal int McuHeight => 8 * this.maxV;

    /// <summary>Restart interval in MCUs, 0 for none.</summary>
    internal int RestartInterval => this.restartInterval;

    /// <summary>Whether the frame is progressive (SOF2).</summary>
    internal bool IsProgressive => this.progressive;

    /// <summary>Whether Huffman tables are derived from the image's statistics.</summary>
    internal bool OptimizesHuffmanTables => this.optimizeHuffman;

    /// <summary>Whether all components share one interleaved scan (always true for a single component).</summary>
    internal bool IsSingleScan => this.interleaved || this.components.Length == 1;

    /// <summary>One frame component: sampling factors, tables and (a window of) its quantised coefficient blocks.</summary>
    internal sealed class Component
    {
        public byte Id;
        public int H;
        public int V;
        public int QuantIndex;
        public int TableIndex;

        /// <summary>Component width in samples: ceil(imageWidth * H / maxH).</summary>
        public int CompWidth;

        /// <summary>Component height in samples: ceil(imageHeight * V / maxV).</summary>
        public int CompHeight;

        /// <summary>Blocks per line covered by a non-interleaved scan: ceil(CompWidth / 8).</summary>
        public int BlocksPerLine;

        /// <summary>Block rows covered by a non-interleaved scan: ceil(CompHeight / 8).</summary>
        public int BlocksPerColumn;

        /// <summary>Blocks per line in the MCU-padded grid (mcusX * H).</summary>
        public int BlocksPerLineTotal;

        /// <summary>Block rows in the MCU-padded grid (mcusY * V).</summary>
        public int BlocksPerColumnTotal;

        /// <summary>Quantised coefficients, 64 per block in zigzag order, block rows starting at <see cref="BlockRowBase"/>.</summary>
        public short[] Coefficients = Array.Empty<short>();

        /// <summary>The block row stored at the start of <see cref="Coefficients"/> (0 in full-image mode).</summary>
        public int BlockRowBase;

        public float[] Reciprocals = Array.Empty<float>();

        /// <summary>The rate-distortion quantiser for this component's tables, or null for plain rounding.</summary>
        public JpegTrellisQuantizer? Trellis;

        public int[] DcLookup = Array.Empty<int>();
        public int[] AcLookup = Array.Empty<int>();
        public int Predictor;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int BlockOffset(int bx, int by) => (((by - this.BlockRowBase) * this.BlocksPerLineTotal) + bx) * 64;
    }

    // =====================================================================================================
    // Entry point
    // =====================================================================================================

    public void Encode<TPixel>(Image<TPixel> image, Stream stream)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        this.Initialize(image.Width, image.Height);
        ImageFrame<TPixel> frame = image.Frames.RootFrame;
        this.WriteFrameHeaders(stream, image.Metadata);

        bool sequentialScan = !this.progressive && this.IsSingleScan;
        if (sequentialScan && !this.optimizeHuffman)
        {
            this.EncodeStreaming(frame, stream);
        }
        else if (sequentialScan && !this.trellis)
        {
            this.EncodeRecorded(frame, stream);
        }
        else
        {
            this.EncodeBuffered(frame, stream);
        }

        WriteEndOfImage(stream);
    }

    /// <summary>Validates the dimensions, lays out the components and builds the quantisation tables.</summary>
    /// <exception cref="NotSupportedException">Either dimension exceeds 65 535 pixels.</exception>
    internal void Initialize(int imageWidth, int imageHeight)
    {
        this.width = imageWidth;
        this.height = imageHeight;
        if (this.width > ushort.MaxValue || this.height > ushort.MaxValue)
        {
            throw new NotSupportedException(
                $"JPEG cannot represent a {this.width}x{this.height} image; the format limits each dimension to {ushort.MaxValue} pixels.");
        }

        this.SetupComponents();
        this.SetupQuantization();
    }

    /// <summary>
    /// Writes everything up to (and excluding) the Huffman tables: SOI, the JFIF or Adobe segment, the metadata
    /// segments, the quantisation tables, the frame header and the restart interval.
    /// </summary>
    internal void WriteFrameHeaders(Stream stream, ImageMetadata metadata)
    {
        WriteMarker(stream, 0xD8); // SOI

        // APP0 (JFIF, density taken from the image resolution) followed by the EXIF/XMP/ICC/COM metadata
        // segments. JFIF only describes the JFIF colour models, so Adobe frames get the metadata without it.
        JpegMetadataWriter.Write(stream, metadata, this.colorType is JpegEncodingColor.Luminance || this.IsYCbCr);

        if (this.colorType is JpegEncodingColor.Rgb or JpegEncodingColor.Cmyk or JpegEncodingColor.Ycck)
        {
            // Adobe APP14: "Adobe", version 100, flags 0/0, colour transform (0 = none, 2 = YCCK).
            byte transform = this.colorType == JpegEncodingColor.Ycck ? (byte)2 : (byte)0;
            WriteSegment(stream, 0xEE, new byte[] { (byte)'A', (byte)'d', (byte)'o', (byte)'b', (byte)'e', 0, 100, 0, 0, 0, 0, transform });
        }

        this.WriteQuantTable(stream, 0);
        if (Array.Exists(this.components, c => c.QuantIndex == 1))
        {
            this.WriteQuantTable(stream, 1);
        }

        this.WriteFrameHeader(stream);
        if (this.restartInterval > 0)
        {
            WriteSegment(stream, 0xDD, new[] { (byte)(this.restartInterval >> 8), (byte)this.restartInterval });
        }
    }

    /// <summary>Writes the EOI marker.</summary>
    internal static void WriteEndOfImage(Stream stream) => WriteMarker(stream, 0xD9);

    private bool IsYCbCr => this.colorType is JpegEncodingColor.YCbCrRatio444 or JpegEncodingColor.YCbCrRatio422
        or JpegEncodingColor.YCbCrRatio420 or JpegEncodingColor.YCbCrRatio411 or JpegEncodingColor.YCbCrRatio410;

    // =====================================================================================================
    // Layout and tables
    // =====================================================================================================

    private void SetupComponents()
    {
        (int lumaH, int lumaV) = this.colorType switch
        {
            JpegEncodingColor.YCbCrRatio422 => (2, 1),
            JpegEncodingColor.YCbCrRatio420 => (2, 2),
            JpegEncodingColor.YCbCrRatio411 => (4, 1),
            JpegEncodingColor.YCbCrRatio410 => (4, 2),
            _ => (1, 1),
        };

        this.components = this.colorType switch
        {
            JpegEncodingColor.Luminance => new[] { new Component { Id = 1, H = 1, V = 1, QuantIndex = 0, TableIndex = 0 } },
            JpegEncodingColor.Rgb => new[]
            {
                new Component { Id = (byte)'R', H = 1, V = 1, QuantIndex = 0, TableIndex = 0 },
                new Component { Id = (byte)'G', H = 1, V = 1, QuantIndex = 0, TableIndex = 0 },
                new Component { Id = (byte)'B', H = 1, V = 1, QuantIndex = 0, TableIndex = 0 },
            },
            JpegEncodingColor.Cmyk => new[]
            {
                new Component { Id = 1, H = 1, V = 1, QuantIndex = 0, TableIndex = 0 },
                new Component { Id = 2, H = 1, V = 1, QuantIndex = 0, TableIndex = 0 },
                new Component { Id = 3, H = 1, V = 1, QuantIndex = 0, TableIndex = 0 },
                new Component { Id = 4, H = 1, V = 1, QuantIndex = 0, TableIndex = 0 },
            },
            JpegEncodingColor.Ycck => new[]
            {
                new Component { Id = 1, H = 1, V = 1, QuantIndex = 0, TableIndex = 0 },
                new Component { Id = 2, H = 1, V = 1, QuantIndex = 1, TableIndex = 1 },
                new Component { Id = 3, H = 1, V = 1, QuantIndex = 1, TableIndex = 1 },
                new Component { Id = 4, H = 1, V = 1, QuantIndex = 0, TableIndex = 0 },
            },
            _ => new[]
            {
                new Component { Id = 1, H = lumaH, V = lumaV, QuantIndex = 0, TableIndex = 0 },
                new Component { Id = 2, H = 1, V = 1, QuantIndex = 1, TableIndex = 1 },
                new Component { Id = 3, H = 1, V = 1, QuantIndex = 1, TableIndex = 1 },
            },
        };

        this.maxH = 1;
        this.maxV = 1;
        foreach (Component c in this.components)
        {
            this.maxH = Math.Max(this.maxH, c.H);
            this.maxV = Math.Max(this.maxV, c.V);
        }

        this.mcusX = (this.width + (8 * this.maxH) - 1) / (8 * this.maxH);
        this.mcusY = (this.height + (8 * this.maxV) - 1) / (8 * this.maxV);
        foreach (Component c in this.components)
        {
            c.CompWidth = ((this.width * c.H) + this.maxH - 1) / this.maxH;
            c.CompHeight = ((this.height * c.V) + this.maxV - 1) / this.maxV;
            c.BlocksPerLine = (c.CompWidth + 7) / 8;
            c.BlocksPerColumn = (c.CompHeight + 7) / 8;
            c.BlocksPerLineTotal = this.mcusX * c.H;
            c.BlocksPerColumnTotal = this.mcusY * c.V;
        }
    }

    private void SetupQuantization()
    {
        this.quantTables[0] = JpegQuantizationTables.Scale(JpegQuantizationTables.GetBaseTable(this.preset, 0), this.quality);
        this.quantTables[1] = JpegQuantizationTables.Scale(JpegQuantizationTables.GetBaseTable(this.preset, 1), this.chromaQuality);
        this.reciprocalTables[0] = JpegForwardDct.CreateReciprocalTable(this.quantTables[0]);
        this.reciprocalTables[1] = JpegForwardDct.CreateReciprocalTable(this.quantTables[1]);

        // The trellis first models the rate with the standard AC tables: they are what baseline output without
        // optimisation writes, and image-specific tables do not exist yet when the coefficients are first chosen.
        // With optimised tables, EncodeBuffered then refits the model to the image and runs a second pass.
        var trellisQuantizers = new JpegTrellisQuantizer?[2, 2];
        foreach (Component c in this.components)
        {
            c.Reciprocals = this.reciprocalTables[c.QuantIndex];
            c.Trellis = null;
            if (this.trellis)
            {
                c.Trellis = trellisQuantizers[c.QuantIndex, c.TableIndex] ??= new JpegTrellisQuantizer(
                    this.quantTables[c.QuantIndex],
                    this.reciprocalTables[c.QuantIndex],
                    StandardAcTable(c.TableIndex));
            }
        }
    }

    /// <summary>
    /// Replaces each component's trellis quantiser with one whose rate model is the code-length-optimal AC table
    /// for the coefficients currently buffered (sequential coding statistics over every block of the components
    /// sharing that table).
    /// </summary>
    private void FitTrellisToCoefficients()
    {
        var acFreq = new long[2][];
        var dcScratch = new long[257];
        foreach (Component c in this.components)
        {
            long[] frequencies = acFreq[c.TableIndex] ??= new long[257];
            int predictor = 0;
            int blocks = c.BlocksPerColumnTotal * c.BlocksPerLineTotal;
            for (int b = 0; b < blocks; b++)
            {
                GatherBlockSequential(c.Coefficients.AsSpan(b * 64, 64), ref predictor, dcScratch, frequencies);
            }
        }

        var fitted = new JpegTrellisQuantizer?[2, 2];
        foreach (Component c in this.components)
        {
            c.Trellis = fitted[c.QuantIndex, c.TableIndex] ??= new JpegTrellisQuantizer(
                this.quantTables[c.QuantIndex],
                this.reciprocalTables[c.QuantIndex],
                JpegHuffmanTable.FromFrequencies(acFreq[c.TableIndex]));
        }
    }

    /// <summary>The quantisation table (natural order) a table slot was given, for tests and diagnostics.</summary>
    internal ReadOnlySpan<ushort> QuantTable(int slot) => this.quantTables[slot];

    /// <summary>The Annex K AC Huffman table for a table slot (0 = luminance, 1 = chrominance).</summary>
    internal static JpegHuffmanTable StandardAcTable(int tableIndex)
        => tableIndex == 0
            ? new JpegHuffmanTable(JpegTables.StdAcBits, JpegTables.StdAcValues)
            : new JpegHuffmanTable(JpegTables.StdAcChrominanceBits, JpegTables.StdAcChrominanceValues);

    internal void UseStandardHuffmanTables()
    {
        this.dcTables[0] = new JpegHuffmanTable(JpegTables.StdDcBits, JpegTables.StdDcValues);
        this.acTables[0] = StandardAcTable(0);
        this.dcTables[1] = new JpegHuffmanTable(JpegTables.StdDcChrominanceBits, JpegTables.StdDcChrominanceValues);
        this.acTables[1] = StandardAcTable(1);
        this.BindTables();
    }

    /// <summary>Replaces the tables of every slot that has statistics with the code-length-optimal ones and binds them.</summary>
    internal void UseOptimizedTables(long[]?[] dcFreq, long[]?[] acFreq)
    {
        for (int t = 0; t < 2; t++)
        {
            if (dcFreq[t] is long[] dc)
            {
                this.dcTables[t] = JpegHuffmanTable.FromFrequencies(dc);
                this.dcTableWritten[t] = false;
            }

            if (acFreq[t] is long[] ac)
            {
                this.acTables[t] = JpegHuffmanTable.FromFrequencies(ac);
                this.acTableWritten[t] = false;
            }
        }

        this.BindTables();
    }

    private void BindTables()
    {
        foreach (Component c in this.components)
        {
            c.DcLookup = this.dcTables[c.TableIndex]?.Lookup ?? Array.Empty<int>();
            c.AcLookup = this.acTables[c.TableIndex]?.Lookup ?? Array.Empty<int>();
        }
    }

    // =====================================================================================================
    // Streaming (strip) mode: interleaved baseline with standard tables
    // =====================================================================================================

    private void EncodeStreaming<TPixel>(ImageFrame<TPixel> frame, Stream stream)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        this.UseStandardHuffmanTables();
        this.WriteHuffmanTables(stream, this.components);
        this.WriteScanHeader(stream, this.components, 0, 63, 0, 0);

        int stripRows = this.AllocateStrip();

        using var writer = new JpegBitWriter(stream);
        var state = new ScanState(this.mcusX * this.mcusY, this.restartInterval);
        for (int stripStart = 0; stripStart < this.mcusY; stripStart += stripRows)
        {
            int stripEnd = Math.Min(this.mcusY, stripStart + stripRows);
            this.FillStrip(frame, stripStart, stripEnd);
            this.EncodeSequentialMcuRows(writer, this.components, stripStart, stripEnd, state);
        }

        writer.Flush();
    }

    /// <summary>Allocates the coefficients of one strip for every component and returns its height in MCU rows.</summary>
    private int AllocateStrip()
    {
        long bytesPerMcuRow = 0;
        foreach (Component c in this.components)
        {
            bytesPerMcuRow += (long)c.V * c.BlocksPerLineTotal * 64 * sizeof(short);
        }

        int stripRows = (int)Math.Clamp(TargetStripBytes / Math.Max(1, bytesPerMcuRow), 1, this.mcusY);
        foreach (Component c in this.components)
        {
            c.Coefficients = new short[stripRows * c.V * c.BlocksPerLineTotal * 64];
        }

        return stripRows;
    }

    /// <summary>Computes the coefficients of MCU rows [<paramref name="stripStart"/>, <paramref name="stripEnd"/>) in parallel.</summary>
    private void FillStrip<TPixel>(ImageFrame<TPixel> frame, int stripStart, int stripEnd)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        foreach (Component c in this.components)
        {
            c.BlockRowBase = stripStart * c.V;
        }

        ParallelRowIterator.IterateRows(
            this.width * this.McuHeight,
            stripEnd - stripStart,
            (start, end) => this.FillBlocks(frame, stripStart + start, stripStart + end));
    }

    // =====================================================================================================
    // Recorded (strip) mode: interleaved baseline with optimised tables
    // =====================================================================================================

    /// <summary>
    /// Processes the image in the same strips as <see cref="EncodeStreaming"/>, but records each strip's Huffman
    /// symbols and counts them instead of writing them; the scan is then written with tables fitted to the counts.
    /// </summary>
    private void EncodeRecorded<TPixel>(ImageFrame<TPixel> frame, Stream stream)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        int stripRows = this.AllocateStrip();
        var dcFreq = new long[]?[2];
        var acFreq = new long[]?[2];
        foreach (Component c in this.components)
        {
            dcFreq[c.TableIndex] ??= new long[257];
            acFreq[c.TableIndex] ??= new long[257];
        }

        // Recorded MCU rows, in order: each entry covers the rows from its key up to its End.
        var recorded = new SortedDictionary<int, (JpegSymbolBuffer Symbols, int End)>();
        try
        {
            // The DC prediction each component carries into the strip.
            int[] carried = new int[this.components.Length];
            for (int stripStart = 0; stripStart < this.mcusY; stripStart += stripRows)
            {
                int stripEnd = Math.Min(this.mcusY, stripStart + stripRows);
                this.FillStrip(frame, stripStart, stripEnd);
                if (this.restartInterval > 0)
                {
                    // Restart markers reset the prediction in the middle of rows, so the rows are recorded in order.
                    this.RecordMcuRows(stripStart, stripStart, stripEnd, carried, recorded, dcFreq, acFreq);
                }
                else
                {
                    ParallelRowIterator.IterateRows(
                        this.width * this.McuHeight,
                        stripEnd - stripStart,
                        (start, end) => this.RecordMcuRows(
                            stripStart, stripStart + start, stripStart + end, carried, recorded, dcFreq, acFreq));
                }

                for (int i = 0; i < carried.Length; i++)
                {
                    carried[i] = LastDc(this.components[i], stripEnd);
                }
            }

            this.UseOptimizedTables(dcFreq, acFreq);
            this.WriteHuffmanTables(stream, this.components);
            this.WriteScanHeader(stream, this.components, 0, 63, 0, 0);
            using var writer = new JpegBitWriter(stream);
            var state = new ScanState(this.mcusX * this.mcusY, this.restartInterval);
            foreach ((int start, (JpegSymbolBuffer symbols, int end)) in recorded)
            {
                OperationExecution.Checkpoint();
                symbols.Rewind();
                for (long mcu = (long)(end - start) * this.mcusX; mcu > 0; mcu--)
                {
                    foreach (Component c in this.components)
                    {
                        for (int b = c.H * c.V; b > 0; b--)
                        {
                            symbols.ReplayBlock(writer, c.DcLookup, c.AcLookup);
                        }
                    }

                    if (state.McuDone(this.components))
                    {
                        writer.WriteMarker(state.NextRestartMarker());
                    }
                }
            }

            writer.Flush();
        }
        finally
        {
            foreach ((JpegSymbolBuffer symbols, int _) in recorded.Values)
            {
                symbols.Dispose();
            }
        }
    }

    /// <summary>The DC coefficient of the last block coded before MCU row <paramref name="mcuRow"/>.</summary>
    private static int LastDc(Component c, int mcuRow) => c.Coefficients[c.BlockOffset(c.BlocksPerLineTotal - 1, (mcuRow * c.V) - 1)];

    /// <summary>
    /// Records MCU rows [<paramref name="start"/>, <paramref name="end"/>) of the current strip. Rows depend on the ones
    /// above only through the DC prediction, which is that of the last block above, so ranges can run concurrently.
    /// </summary>
    private void RecordMcuRows(
        int stripStart, int start, int end, int[] carried, SortedDictionary<int, (JpegSymbolBuffer Symbols, int End)> recorded,
        long[]?[] dcFreq, long[]?[] acFreq)
    {
        var symbols = new JpegSymbolBuffer();
        lock (recorded)
        {
            recorded.Add(start, (symbols, end));
        }

        var dc = new[] { new long[257], new long[257] };
        var ac = new[] { new long[257], new long[257] };
        int[] predictors = new int[this.components.Length];
        for (int i = 0; i < predictors.Length; i++)
        {
            predictors[i] = start == stripStart ? carried[i] : LastDc(this.components[i], start);
        }

        long mcu = (long)start * this.mcusX;
        for (int my = start; my < end; my++)
        {
            for (int mx = 0; mx < this.mcusX; mx++, mcu++)
            {
                if (this.restartInterval > 0 && mcu % this.restartInterval == 0)
                {
                    Array.Clear(predictors);
                }

                for (int i = 0; i < predictors.Length; i++)
                {
                    Component c = this.components[i];
                    for (int v = 0; v < c.V; v++)
                    {
                        int offset = c.BlockOffset(mx * c.H, (my * c.V) + v);
                        for (int h = 0; h < c.H; h++, offset += 64)
                        {
                            symbols.AppendBlock(
                                c.Coefficients.AsSpan(offset, 64), ref predictors[i], dc[c.TableIndex], ac[c.TableIndex]);
                        }
                    }
                }
            }
        }

        lock (recorded)
        {
            for (int table = 0; table < 2; table++)
            {
                Add(dcFreq[table], dc[table]);
                Add(acFreq[table], ac[table]);
            }
        }

        static void Add(long[]? total, long[] part)
        {
            for (int i = 0; total is not null && i < part.Length; i++)
            {
                total[i] += part[i];
            }
        }
    }

    // =====================================================================================================
    // Buffered (full-image) mode: progressive, non-interleaved, trellis with optimised tables
    // =====================================================================================================

    private void EncodeBuffered<TPixel>(ImageFrame<TPixel> frame, Stream stream)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        foreach (Component c in this.components)
        {
            long count = (long)c.BlocksPerColumnTotal * c.BlocksPerLineTotal * 64;
            if (count > Array.MaxLength)
            {
                throw new NotSupportedException("The image is too large to buffer its JPEG coefficients.");
            }

            c.Coefficients = new short[count];
            c.BlockRowBase = 0;
        }

        ParallelRowIterator.IterateRows(
            this.width * 8 * this.maxV,
            this.mcusY,
            (start, end) => this.FillBlocks(frame, start, end));

        if (this.trellis && this.optimizeHuffman)
        {
            // The first trellis pass priced its choices with the standard AC tables. The file will carry tables
            // fitted to the image instead, so run the trellis once more with tables fitted to the first pass's
            // choices: its rate estimates then match the codes actually written.
            this.FitTrellisToCoefficients();
            ParallelRowIterator.IterateRows(
                this.width * 8 * this.maxV,
                this.mcusY,
                (start, end) => this.FillBlocks(frame, start, end));
        }

        if (!this.optimizeHuffman)
        {
            this.UseStandardHuffmanTables();
            this.WriteHuffmanTables(stream, this.components);
        }

        if (this.progressive)
        {
            this.EncodeProgressive(stream);
            return;
        }

        // Sequential: one interleaved scan, or one scan per component.
        Component[][] scans = this.interleaved || this.components.Length == 1
            ? new[] { this.components }
            : Array.ConvertAll(this.components, c => new[] { c });

        using var writer = new JpegBitWriter(stream);
        foreach (Component[] scanComponents in scans)
        {
            if (this.optimizeHuffman)
            {
                this.OptimizeSequentialTables(scanComponents);
                this.WriteHuffmanTables(stream, scanComponents);
            }

            this.WriteScanHeader(stream, scanComponents, 0, 63, 0, 0);
            var state = new ScanState(this.McuCount(scanComponents), this.restartInterval);
            if (scanComponents.Length == 1 && this.components.Length > 1)
            {
                EncodeSequentialNonInterleaved(writer, scanComponents[0], state);
            }
            else
            {
                this.EncodeSequentialMcuRows(writer, scanComponents, 0, this.mcusY, state);
            }

            writer.Flush();
        }
    }

    private void EncodeProgressive(Stream stream)
    {
        JpegScanDescriptor[] script = JpegScanScript.Create(this.components, this.IsYCbCr, this.interleaved, this.progressiveScans);
        var encoder = new JpegProgressiveEncoder(this.mcusX, this.mcusY, this.restartInterval, this.optimizeHuffman ? 0x7FFF : 1);
        using var writer = new JpegBitWriter(stream);
        foreach (JpegScanDescriptor scan in script)
        {
            if (this.optimizeHuffman)
            {
                this.OptimizeProgressiveTables(encoder, scan);
                this.WriteHuffmanTables(stream, scan.Components, scan.Ss == 0 && scan.Ah == 0, scan.Ss > 0);
            }

            this.WriteScanHeader(stream, scan.Components, scan.Ss, scan.Se, scan.Ah, scan.Al);
            encoder.EncodeScan(writer, scan, null, null);
            writer.Flush();
        }
    }

    private int McuCount(Component[] scanComponents)
        => scanComponents.Length == 1 && this.components.Length > 1
            ? scanComponents[0].BlocksPerLine * scanComponents[0].BlocksPerColumn
            : this.mcusX * this.mcusY;

    // ----- Huffman table optimisation -----

    private void OptimizeSequentialTables(Component[] scanComponents)
    {
        var dcFreq = new long[2][];
        var acFreq = new long[2][];
        foreach (Component c in scanComponents)
        {
            dcFreq[c.TableIndex] ??= new long[257];
            acFreq[c.TableIndex] ??= new long[257];
        }

        foreach (Component c in scanComponents)
        {
            c.Predictor = 0;
        }

        var state = new ScanState(this.McuCount(scanComponents), this.restartInterval);
        if (scanComponents.Length == 1 && this.components.Length > 1)
        {
            Component c = scanComponents[0];
            for (int by = 0; by < c.BlocksPerColumn; by++)
            {
                for (int bx = 0; bx < c.BlocksPerLine; bx++)
                {
                    GatherBlockSequential(c.Coefficients.AsSpan(c.BlockOffset(bx, by), 64), ref c.Predictor, dcFreq[c.TableIndex], acFreq[c.TableIndex]);
                    state.McuDone(scanComponents);
                }
            }
        }
        else
        {
            for (int my = 0; my < this.mcusY; my++)
            {
                for (int mx = 0; mx < this.mcusX; mx++)
                {
                    foreach (Component c in scanComponents)
                    {
                        for (int v = 0; v < c.V; v++)
                        {
                            for (int h = 0; h < c.H; h++)
                            {
                                GatherBlockSequential(
                                    c.Coefficients.AsSpan(c.BlockOffset((mx * c.H) + h, (my * c.V) + v), 64),
                                    ref c.Predictor,
                                    dcFreq[c.TableIndex],
                                    acFreq[c.TableIndex]);
                            }
                        }
                    }

                    state.McuDone(scanComponents);
                }
            }
        }

        foreach (Component c in scanComponents)
        {
            c.Predictor = 0;
        }

        this.UseOptimizedTables(dcFreq, acFreq);
    }

    private void OptimizeProgressiveTables(JpegProgressiveEncoder encoder, JpegScanDescriptor scan)
    {
        var dcFreq = new long[2][];
        var acFreq = new long[2][];
        bool needsDc = scan.Ss == 0 && scan.Ah == 0; // DC refinement scans emit raw bits only.
        bool needsAc = scan.Ss > 0;
        foreach (Component c in scan.Components)
        {
            if (needsDc)
            {
                dcFreq[c.TableIndex] ??= new long[257];
            }

            if (needsAc)
            {
                acFreq[c.TableIndex] ??= new long[257];
            }
        }

        if (!needsDc && !needsAc)
        {
            return;
        }

        encoder.EncodeScan(null, scan, dcFreq, acFreq);
        this.UseOptimizedTables(dcFreq, acFreq);
    }

    // =====================================================================================================
    // Front end: colour conversion, subsampling, DCT, quantisation
    // =====================================================================================================

    /// <summary>
    /// Computes the quantised coefficient blocks of MCU rows [<paramref name="mcuRowStart"/>, <paramref name="mcuRowEnd"/>)
    /// for every component. Safe to call concurrently for disjoint row ranges.
    /// </summary>
    private void FillBlocks<TPixel>(ImageFrame<TPixel> frame, int mcuRowStart, int mcuRowEnd)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        int mcuHeight = this.McuHeight;
        using BandBuffers bands = this.RentBands();
        for (int my = mcuRowStart; my < mcuRowEnd; my++)
        {
            for (int r = 0; r < mcuHeight; r++)
            {
                int y = (my * mcuHeight) + r;
                if (y < this.height)
                {
                    this.ConvertRow(frame.GetRowSpan(y), bands, r);
                }
                else
                {
                    this.ReplicateRow(bands, r);
                }
            }

            this.TransformMcuRow(bands, my);
        }
    }

    /// <summary>
    /// Pooled working storage for one MCU row of the front end: a full-resolution sample band per component, a
    /// subsampled band for each component below full resolution, a pixel conversion scratch row and a DCT block.
    /// </summary>
    internal sealed class BandBuffers : IDisposable
    {
        public BandBuffers(short[][] full, short[]?[] sub, int paddedWidth, Rgba32[] scratch)
        {
            this.Full = full;
            this.Sub = sub;
            this.PaddedWidth = paddedWidth;
            this.Scratch = scratch;
        }

        public short[][] Full { get; }

        public short[]?[] Sub { get; }

        public int PaddedWidth { get; }

        public Rgba32[] Scratch { get; }

        public float[] Block { get; } = new float[64];

        public void Dispose()
        {
            ArrayPool<Rgba32>.Shared.Return(this.Scratch);
            for (int i = 0; i < this.Full.Length; i++)
            {
                ArrayPool<short>.Shared.Return(this.Full[i]);
                if (this.Sub[i] is short[] sub)
                {
                    ArrayPool<short>.Shared.Return(sub);
                }
            }
        }
    }

    /// <summary>Rents the working storage for converting and transforming one MCU row at a time.</summary>
    internal BandBuffers RentBands()
    {
        int mcuHeight = this.McuHeight;
        int paddedWidth = this.mcusX * 8 * this.maxH;
        int compCount = this.components.Length;
        var full = new short[compCount][];
        var sub = new short[compCount][];
        for (int i = 0; i < compCount; i++)
        {
            full[i] = ArrayPool<short>.Shared.Rent(mcuHeight * paddedWidth);
            Component c = this.components[i];
            if (c.H != this.maxH || c.V != this.maxV)
            {
                sub[i] = ArrayPool<short>.Shared.Rent(8 * c.V * this.mcusX * 8 * c.H);
            }
        }

        return new BandBuffers(full, sub, paddedWidth, ArrayPool<Rgba32>.Shared.Rent(this.width));
    }

    /// <summary>
    /// Converts one pixel row (exactly the image width) into full-resolution component samples at row
    /// <paramref name="bandRow"/> of the band, replicating the last sample up to the MCU boundary.
    /// </summary>
    internal void ConvertRow<TPixel>(ReadOnlySpan<TPixel> src, BandBuffers bands, int bandRow)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        short[][] full = bands.Full;
        int paddedWidth = bands.PaddedWidth;
        int rowOffset = bandRow * paddedWidth;
        Rgba32[] scratch = bands.Scratch;
        switch (this.colorType)
        {
            case JpegEncodingColor.Luminance:
                JpegColorConverter.ToLuminance(src, full[0].AsSpan(rowOffset, this.width), scratch);
                break;
            case JpegEncodingColor.Rgb:
                JpegColorConverter.ToRgb(src, full[0].AsSpan(rowOffset, this.width), full[1].AsSpan(rowOffset, this.width), full[2].AsSpan(rowOffset, this.width), scratch);
                break;
            case JpegEncodingColor.Cmyk:
                JpegColorConverter.ToInvertedCmyk(
                    src, full[0].AsSpan(rowOffset, this.width), full[1].AsSpan(rowOffset, this.width),
                    full[2].AsSpan(rowOffset, this.width), full[3].AsSpan(rowOffset, this.width), scratch);
                break;
            case JpegEncodingColor.Ycck:
                JpegColorConverter.ToYcck(
                    src, full[0].AsSpan(rowOffset, this.width), full[1].AsSpan(rowOffset, this.width),
                    full[2].AsSpan(rowOffset, this.width), full[3].AsSpan(rowOffset, this.width), scratch);
                break;
            default:
                JpegColorConverter.ToYCbCr(src, full[0].AsSpan(rowOffset, this.width), full[1].AsSpan(rowOffset, this.width), full[2].AsSpan(rowOffset, this.width), scratch);
                break;
        }

        // Right edge: replicate the last sample up to the MCU boundary.
        if (paddedWidth > this.width)
        {
            for (int i = 0; i < full.Length; i++)
            {
                short[] band = full[i];
                band.AsSpan(rowOffset + this.width, paddedWidth - this.width).Fill(band[rowOffset + this.width - 1]);
            }
        }
    }

    /// <summary>Bottom edge: fills band row <paramref name="bandRow"/> (at least 1) with a copy of the row above it.</summary>
    internal void ReplicateRow(BandBuffers bands, int bandRow)
    {
        int paddedWidth = bands.PaddedWidth;
        int rowOffset = bandRow * paddedWidth;
        foreach (short[] band in bands.Full)
        {
            Array.Copy(band, rowOffset - paddedWidth, band, rowOffset, paddedWidth);
        }
    }

    /// <summary>
    /// Subsamples the converted band where needed and forward-transforms and quantises every block of MCU row
    /// <paramref name="mcuRow"/> into each component's coefficient buffer.
    /// </summary>
    internal void TransformMcuRow(BandBuffers bands, int mcuRow)
    {
        for (int i = 0; i < this.components.Length; i++)
        {
            Component c = this.components[i];
            short[] band;
            int bandWidth;
            if (bands.Sub[i] is short[] sub)
            {
                band = sub;
                bandWidth = this.mcusX * 8 * c.H;
                Downsample(bands.Full[i], bands.PaddedWidth, band, bandWidth, 8 * c.V, this.maxH / c.H, this.maxV / c.V);
            }
            else
            {
                band = bands.Full[i];
                bandWidth = bands.PaddedWidth;
            }

            this.TransformBand(c, band, bandWidth, mcuRow, bands.Block);
        }
    }

    /// <summary>
    /// Box-averages <paramref name="hf"/> x <paramref name="vf"/> full-resolution samples into one output sample.
    /// The 2x1 and 2x2 cases alternate the rounding bias between neighbouring outputs (0/1 and 1/2) as libjpeg's
    /// h2v1/h2v2 downsamplers do, which keeps the filter from drifting the whole plane in one direction; other
    /// factors round half up. Samples are signed and carry fractional bits, so the shifts are arithmetic.
    /// </summary>
    private static void Downsample(short[] source, int sourceWidth, short[] dest, int destWidth, int destRows, int hf, int vf)
    {
        int shift = BitOperations.Log2((uint)(hf * vf));
        int half = (hf * vf) >> 1;
        for (int oy = 0; oy < destRows; oy++)
        {
            int outRow = oy * destWidth;
            int inRow = oy * vf * sourceWidth;
            if (hf == 2 && vf == 1)
            {
                int done = DownsamplePairs(source, inRow, inRow, dest, outRow, destWidth, firstBias: 0, shift: 1);
                int bias = 0;
                for (int ox = done; ox < destWidth; ox++)
                {
                    int i = inRow + (ox << 1);
                    dest[outRow + ox] = (short)((source[i] + source[i + 1] + bias) >> 1);
                    bias ^= 1;
                }
            }
            else if (hf == 2 && vf == 2)
            {
                int done = DownsamplePairs(source, inRow, inRow + sourceWidth, dest, outRow, destWidth, firstBias: 1, shift: 2);
                int bias = 1;
                for (int ox = done; ox < destWidth; ox++)
                {
                    int i = inRow + (ox << 1);
                    int j = i + sourceWidth;
                    dest[outRow + ox] = (short)((source[i] + source[i + 1] + source[j] + source[j + 1] + bias) >> 2);
                    bias ^= 3;
                }
            }
            else
            {
                for (int ox = 0; ox < destWidth; ox++)
                {
                    int sum = 0;
                    int i = inRow + (ox * hf);
                    for (int v = 0; v < vf; v++)
                    {
                        for (int h = 0; h < hf; h++)
                        {
                            sum += source[i + h];
                        }

                        i += sourceWidth;
                    }

                    dest[outRow + ox] = (short)((sum + half) >> shift);
                }
            }
        }
    }

    /// <summary>
    /// The vector part of the 2x1 and 2x2 cases: averages horizontal pairs of one row (<paramref name="shift"/> 1) or of
    /// two rows added together (<paramref name="shift"/> 2). Returns the number of outputs written, always even, so the
    /// scalar loop resumes with the bias it starts with.
    /// </summary>
    private static int DownsamplePairs(
        short[] source, int firstRow, int secondRow, short[] dest, int outRow, int destWidth, int firstBias, int shift)
    {
        if (!SimdConfig.Vector128Enabled)
        {
            return 0;
        }

        ReadOnlySpan<short> top = source.AsSpan(firstRow, destWidth * 2);
        ReadOnlySpan<short> bottom = source.AsSpan(secondRow, destWidth * 2);
        ref short a = ref MemoryMarshal.GetReference(top);
        ref short b = ref MemoryMarshal.GetReference(bottom);
        ref short d = ref MemoryMarshal.GetReference(dest.AsSpan(outRow, destWidth));
        Vector128<int> bias = Vector128.Create(firstBias, firstBias + 1, firstBias, firstBias + 1);
        int ox = 0;
        for (; ox <= destWidth - 8; ox += 8)
        {
            Vector128<short> left = Vector128.LoadUnsafe(ref a, (nuint)(ox * 2));
            Vector128<short> right = Vector128.LoadUnsafe(ref a, (nuint)((ox * 2) + 8));
            if (shift == 2)
            {
                left += Vector128.LoadUnsafe(ref b, (nuint)(ox * 2));
                right += Vector128.LoadUnsafe(ref b, (nuint)((ox * 2) + 8));
            }

            Vector128.Narrow(
                Vector128.ShiftRightArithmetic(AddPairs(left) + bias, shift),
                Vector128.ShiftRightArithmetic(AddPairs(right) + bias, shift)).StoreUnsafe(ref d, (nuint)ox);
        }

        return ox;
    }

    /// <summary>Adds each even element to the odd one after it, widening to 32 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> AddPairs(Vector128<short> value)
        => Vector128.ShiftRightArithmetic(Vector128.ShiftLeft(value.AsInt32(), 16), 16)
            + Vector128.ShiftRightArithmetic(value.AsInt32(), 16);

    /// <summary>Forward-transforms and quantises every block of a component inside one MCU row.</summary>
    private void TransformBand(Component c, short[] band, int bandWidth, int mcuRow, float[] block)
    {
        short[] coefficients = c.Coefficients;
        float[] reciprocals = c.Reciprocals;
        JpegTrellisQuantizer? trellis = c.Trellis;
        int blocksPerLine = c.BlocksPerLineTotal;
        Span<float> work = block;
        for (int v = 0; v < c.V; v++)
        {
            int by = (mcuRow * c.V) + v;
            int bandRow = v * 8;
            for (int bx = 0; bx < blocksPerLine; bx++)
            {
                // Widen the 8x8 block into the float work area. Samples arrive level-shifted already; all that
                // is left is to undo the fixed-point scale the colour converter applied.
                JpegForwardDct.LoadBlock(ref band[(bandRow * bandWidth) + (bx * 8)], bandWidth, work, Unscale);
                JpegForwardDct.Transform(work);
                Span<short> destination = coefficients.AsSpan(c.BlockOffset(bx, by), 64);
                if (trellis is null)
                {
                    JpegForwardDct.Quantize(work, reciprocals, destination);
                }
                else
                {
                    trellis.Quantize(work, destination);
                }
            }
        }
    }

    // =====================================================================================================
    // Sequential (baseline) entropy coding
    // =====================================================================================================

    /// <summary>Restart bookkeeping shared by the sequential encoders.</summary>
    internal sealed class ScanState
    {
        private readonly int totalMcus;
        private readonly int restartInterval;
        private int mcusDone;
        private int nextRestartMarker;

        public ScanState(int totalMcus, int restartInterval)
        {
            this.totalMcus = totalMcus;
            this.restartInterval = restartInterval;
        }

        /// <summary>Counts one finished MCU; returns true when a restart marker must follow it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool McuDone(Component[] scanComponents)
        {
            this.mcusDone++;
            if (this.restartInterval <= 0 || this.mcusDone >= this.totalMcus || this.mcusDone % this.restartInterval != 0)
            {
                return false;
            }

            foreach (Component c in scanComponents)
            {
                c.Predictor = 0;
            }

            return true;
        }

        public byte NextRestartMarker()
        {
            byte marker = (byte)(0xD0 + (this.nextRestartMarker & 7));
            this.nextRestartMarker++;
            return marker;
        }
    }

    internal void EncodeSequentialMcuRows(JpegBitWriter writer, Component[] scanComponents, int mcuRowStart, int mcuRowEnd, ScanState state)
    {
        for (int my = mcuRowStart; my < mcuRowEnd; my++)
        {
            for (int mx = 0; mx < this.mcusX; mx++)
            {
                foreach (Component c in scanComponents)
                {
                    short[] coefficients = c.Coefficients;
                    int[] dc = c.DcLookup;
                    int[] ac = c.AcLookup;
                    for (int v = 0; v < c.V; v++)
                    {
                        int by = (my * c.V) + v;
                        int bx = mx * c.H;
                        int offset = c.BlockOffset(bx, by);
                        for (int h = 0; h < c.H; h++, offset += 64)
                        {
                            writer.EncodeSequentialBlock(coefficients.AsSpan(offset, 64), ref c.Predictor, dc, ac);
                        }
                    }
                }

                if (state.McuDone(scanComponents))
                {
                    writer.WriteMarker(state.NextRestartMarker());
                }
            }
        }
    }

    private static void EncodeSequentialNonInterleaved(JpegBitWriter writer, Component c, ScanState state)
    {
        var scanComponents = new[] { c };
        for (int by = 0; by < c.BlocksPerColumn; by++)
        {
            for (int bx = 0; bx < c.BlocksPerLine; bx++)
            {
                writer.EncodeSequentialBlock(c.Coefficients.AsSpan(c.BlockOffset(bx, by), 64), ref c.Predictor, c.DcLookup, c.AcLookup);
                if (state.McuDone(scanComponents))
                {
                    writer.WriteMarker(state.NextRestartMarker());
                }
            }
        }
    }

    /// <summary>Counts the symbols <see cref="JpegBitWriter.EncodeSequentialBlock"/> would emit for the block.</summary>
    internal static void GatherBlockSequential(ReadOnlySpan<short> block, ref int predictor, long[] dcFreq, long[] acFreq)
    {
        int dc = block[0];
        int diff = dc - predictor;
        predictor = dc;
        dcFreq[32 - BitOperations.LeadingZeroCount((uint)Math.Abs(diff))]++;

        ulong mask = JpegCoefficientMask.NonZero(ref MemoryMarshal.GetReference(block)) & ~1UL;
        int previous = 0;
        while (mask != 0)
        {
            int k = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            int run = k - previous - 1;
            previous = k;
            while (run > 15)
            {
                acFreq[0xF0]++;
                run -= 16;
            }

            int nbits = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs((int)block[k]));
            acFreq[(run << 4) | nbits]++;
        }

        if (previous < 63)
        {
            acFreq[0x00]++;
        }
    }

    // =====================================================================================================
    // Segment writing
    // =====================================================================================================

    private void WriteQuantTable(Stream stream, int id)
    {
        ushort[] table = this.quantTables[id];
        var payload = new byte[65];
        payload[0] = (byte)id; // 8-bit precision, table id.
        for (int i = 0; i < 64; i++)
        {
            payload[1 + i] = (byte)table[JpegTables.ZigZag[i]];
        }

        WriteSegment(stream, 0xDB, payload);
    }

    private void WriteFrameHeader(Stream stream)
    {
        int count = this.components.Length;
        var sof = new byte[6 + (count * 3)];
        sof[0] = 8; // Sample precision.
        sof[1] = (byte)(this.height >> 8);
        sof[2] = (byte)this.height;
        sof[3] = (byte)(this.width >> 8);
        sof[4] = (byte)this.width;
        sof[5] = (byte)count;
        for (int i = 0; i < count; i++)
        {
            Component c = this.components[i];
            sof[6 + (i * 3)] = c.Id;
            sof[7 + (i * 3)] = (byte)((c.H << 4) | c.V);
            sof[8 + (i * 3)] = (byte)c.QuantIndex;
        }

        WriteSegment(stream, this.progressive ? (byte)0xC2 : (byte)0xC0, sof);
    }

    /// <summary>Writes DHT segments for the tables the given components use that have not been written since they were (re)defined.</summary>
    internal void WriteHuffmanTables(Stream stream, Component[] scanComponents, bool dc = true, bool ac = true)
    {
        foreach (Component c in scanComponents)
        {
            int t = c.TableIndex;
            if (dc && !this.dcTableWritten[t] && this.dcTables[t] is JpegHuffmanTable dcTable)
            {
                WriteSegment(stream, 0xC4, dcTable.ToSegmentPayload((byte)t));
                this.dcTableWritten[t] = true;
            }

            if (ac && !this.acTableWritten[t] && this.acTables[t] is JpegHuffmanTable acTable)
            {
                WriteSegment(stream, 0xC4, acTable.ToSegmentPayload((byte)(0x10 | t)));
                this.acTableWritten[t] = true;
            }
        }
    }

    internal void WriteScanHeader(Stream stream, Component[] scanComponents, int ss, int se, int ah, int al)
    {
        // A progressive scan codes either DC or AC coefficients, never both, and a DC refinement scan emits raw
        // bits with no table at all. Naming a table that the scan does not use would oblige us to define it up
        // front, so the unused selector is zeroed instead, as libjpeg does.
        bool selectsDc = !this.progressive || (ss == 0 && ah == 0);
        bool selectsAc = !this.progressive || ss > 0;

        int count = scanComponents.Length;
        var sos = new byte[4 + (count * 2)];
        sos[0] = (byte)count;
        for (int i = 0; i < count; i++)
        {
            Component c = scanComponents[i];
            sos[1 + (i * 2)] = c.Id;
            sos[2 + (i * 2)] = (byte)(((selectsDc ? c.TableIndex : 0) << 4) | (selectsAc ? c.TableIndex : 0));
        }

        sos[1 + (count * 2)] = (byte)ss;
        sos[2 + (count * 2)] = (byte)se;
        sos[3 + (count * 2)] = (byte)((ah << 4) | al);
        WriteSegment(stream, 0xDA, sos);
    }

    private static void WriteMarker(Stream stream, byte marker)
    {
        Span<byte> bytes = stackalloc byte[] { 0xFF, marker };
        stream.Write(bytes);
    }

    private static void WriteSegment(Stream stream, byte marker, ReadOnlySpan<byte> payload)
    {
        int length = payload.Length + 2;
        Span<byte> header = stackalloc byte[] { 0xFF, marker, (byte)(length >> 8), (byte)length };
        stream.Write(header);
        stream.Write(payload);
    }
}
