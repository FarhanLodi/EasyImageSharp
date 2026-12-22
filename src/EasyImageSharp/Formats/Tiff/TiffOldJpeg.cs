using System.Buffers.Binary;

namespace EasyImageSharp.Formats.Tiff;

/// <summary>
/// The JPEG-related fields of a page with compression 6, the design of the original TIFF 6.0 specification that
/// Technical Note 2 replaced with compression 7.
/// </summary>
internal sealed record TiffOldJpegPage(
    int Width,
    int Height,
    int SegmentWidth,
    int RowsPerSegment,
    long[] Offsets,
    long[]? ByteCounts,
    bool Tiled,
    int Samples,
    long InterchangeOffset,
    long InterchangeLength,
    long RestartInterval,
    long[]? QuantizationTables,
    long[]? DcTables,
    long[]? AcTables,
    int HorizontalSampling,
    int VerticalSampling,
    double[]? ReferenceBlackWhite);

/// <summary>Decodes TIFF pages with old-style JPEG compression (compression 6).</summary>
/// <remarks>
/// Writers disagreed on what the specification meant, so three arrangements occur, and all of them end up as an
/// ordinary JPEG stream for the library's own decoder:
/// <list type="bullet">
/// <item>every strip or tile is a complete JPEG stream;</item>
/// <item>JPEGInterchangeFormat points at a stream whose headers apply to the strips, which hold only
/// entropy-coded data (or which lie inside that stream);</item>
/// <item>there are no JPEG headers at all, and the tables are stored bare at the offsets given by JPEGQTables,
/// JPEGDCTables and JPEGACTables.</item>
/// </list>
/// Strips of entropy-coded data are restart intervals of one image: the coder starts afresh in each of them.
/// </remarks>
internal static class TiffOldJpeg
{
    private const byte MarkerPrefix = 0xFF;
    private const byte Soi = 0xD8;
    private const byte Eoi = 0xD9;
    private const byte Sos = 0xDA;
    private const byte Dqt = 0xDB;
    private const byte Dht = 0xC4;
    private const byte Dri = 0xDD;
    private const byte Sof0 = 0xC0;
    private const byte Rst0 = 0xD0;

    /// <summary>Decodes the whole page into rows of <c>width * samples</c> bytes, 8-bit grey or RGB.</summary>
    public static byte[] DecodePage(ReadOnlySpan<byte> data, TiffOldJpegPage page, DecoderOptions options)
    {
        int rowBytes = page.Width * page.Samples;
        var raw = new byte[rowBytes * page.Height];
        int across = page.Tiled ? CeilingDivide(page.Width, page.SegmentWidth) : 1;
        int segments = checked(across * CeilingDivide(page.Height, page.RowsPerSegment));
        if (page.Offsets.Length < segments)
        {
            throw new InvalidImageContentException("TIFF page declares fewer strips or tiles than its dimensions require.");
        }

        bool mapRange = page.Samples == 3 && page.ReferenceBlackWhite is not null;
        var state = new TiffJpegState(null, options, page.Samples);
        if (IsCompleteStream(Segment(data, page, 0)))
        {
            // Self-contained segments. A tile may stick out of the page, so each one is decoded at its own size.
            int segmentRowBytes = page.SegmentWidth * page.Samples;
            var pixels = new byte[checked(segmentRowBytes * page.RowsPerSegment)];
            for (int s = 0; s < segments; s++)
            {
                OperationExecution.Checkpoint();
                byte[] stream = WithColorTransform(Segment(data, page, s), page.Samples, !mapRange);
                int x = s % across * page.SegmentWidth;
                int y = s / across * page.RowsPerSegment;
                int rows = Math.Min(page.RowsPerSegment, page.Height - y);
                TiffJpeg.DecodeSegment(stream, state, pixels.AsSpan(0, segmentRowBytes * rows), page.SegmentWidth, rows);
                int copy = Math.Min(page.SegmentWidth, page.Width - x) * page.Samples;
                for (int row = 0; row < rows; row++)
                {
                    pixels.AsSpan(row * segmentRowBytes, copy).CopyTo(raw.AsSpan(((y + row) * rowBytes) + (x * page.Samples)));
                }
            }
        }
        else if (page.Tiled && segments > 1)
        {
            throw new NotSupportedException("Old-style JPEG-compressed TIFF pages with several tiles are only supported when every tile is a complete JPEG stream.");
        }
        else
        {
            byte[] stream = AssemblePage(data, page, segments, !mapRange);
            TiffJpeg.DecodeSegment(stream, state, raw, page.Width, page.Height);
        }

        if (mapRange)
        {
            ConvertWithReferenceRange(raw, page.ReferenceBlackWhite!);
        }

        return raw;
    }

    // ----- Building the stream -----

    /// <summary>Builds one JPEG stream for a page whose strips hold bare entropy-coded data.</summary>
    private static byte[] AssemblePage(ReadOnlySpan<byte> data, TiffOldJpegPage page, int segments, bool transformColor)
    {
        // Real strips do not overlap, so together they fit in the file. Without this check a small file could list the
        // same megabytes thousands of times and have them all copied.
        long total = 0;
        for (int s = 0; s < segments; s++)
        {
            total += Segment(data, page, s).Length;
        }

        if (segments > 1 && total > data.Length)
        {
            throw new InvalidImageContentException("Old-style JPEG-compressed TIFF strips overlap.");
        }

        using var stream = new MemoryStream();
        WriteStart(stream, page.Samples, transformColor);

        // The headers are those of the interchange stream when there is one, else those at the front of the first
        // strip, else they are made from the tables the tags point at.
        ReadOnlySpan<byte> interchange = InterchangeStream(data, page);
        ReadOnlySpan<byte> first = Segment(data, page, 0);
        ReadOnlySpan<byte> entropy = default;
        long restartInterval = 0;
        bool strippedFirst = false;
        bool haveScan = !interchange.IsEmpty && CopyHeaders(interchange, stream, out entropy, out restartInterval);
        if (haveScan && segments == 1 && IsInside(page.Offsets[0], page))
        {
            // The strip merely repeats part of the interchange stream, and its bounds are often wrong.
            WriteEntropy(stream, entropy);
            stream.Write([MarkerPrefix, Eoi]);
            return stream.ToArray();
        }

        if (!haveScan)
        {
            if (first.Length >= 2 && first[0] == MarkerPrefix && first[1] is not 0 and not MarkerPrefix)
            {
                haveScan = CopyHeaders(first, stream, out first, out restartInterval);
                strippedFirst = haveScan;
            }

            if (!haveScan)
            {
                WriteHeadersFromTags(data, page, stream);
                restartInterval = page.RestartInterval;
            }
        }

        if (segments > 1)
        {
            // Whatever the headers said about restarts, the strips themselves are the intervals. DRI may precede the
            // scan header only, so it was left out of the copied headers and goes in front of them here.
            ReadSampling(stream.GetBuffer().AsSpan(0, (int)stream.Length), out int h, out int v);
            restartInterval = (long)CeilingDivide(page.Width, 8 * h) * CeilingDivide(page.RowsPerSegment, 8 * v);
        }

        byte[] headers = stream.ToArray();
        stream.SetLength(0);
        stream.Write(headers.AsSpan(0, 2));
        WriteRestartInterval(stream, restartInterval);
        stream.Write(headers.AsSpan(2));

        for (int s = 0; s < segments; s++)
        {
            OperationExecution.Checkpoint();
            if (s > 0)
            {
                stream.Write([MarkerPrefix, (byte)(Rst0 + ((s - 1) & 7))]);
            }

            WriteEntropy(stream, s == 0 && strippedFirst ? first : Segment(data, page, s));
        }

        stream.Write([MarkerPrefix, Eoi]);
        return stream.ToArray();
    }

    /// <summary>
    /// Copies the marker segments that matter for decoding - tables, frame and scan header - from
    /// <paramref name="source"/>, which may or may not begin with SOI. Application data and comments are dropped, and
    /// the restart interval is reported instead of copied. Returns false, having copied any tables, if no scan header
    /// is reached; otherwise <paramref name="entropy"/> is what follows it.
    /// </summary>
    private static bool CopyHeaders(
        ReadOnlySpan<byte> source, MemoryStream destination, out ReadOnlySpan<byte> entropy, out long restartInterval)
    {
        entropy = default;
        restartInterval = 0;
        int position = 0;
        while (position + 1 < source.Length && source[position] == MarkerPrefix)
        {
            byte marker = source[position + 1];
            if (marker == MarkerPrefix)
            {
                position++;
                continue;
            }

            if (marker == Soi)
            {
                position += 2;
                continue;
            }

            if (marker == Eoi || position + 4 > source.Length)
            {
                return false;
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(source[(position + 2)..]);
            if (length < 2 || position + 2 + length > source.Length)
            {
                return false;
            }

            ReadOnlySpan<byte> segment = source.Slice(position, length + 2);
            position += segment.Length;
            if (marker == Dri)
            {
                restartInterval = length >= 4 ? BinaryPrimitives.ReadUInt16BigEndian(segment[4..]) : 0;
            }
            else if (marker is Dqt or Dht or Sos or (>= Sof0 and <= 0xCF))
            {
                destination.Write(segment);
            }

            if (marker == Sos)
            {
                entropy = source[position..];
                return true;
            }
        }

        return false;
    }

    /// <summary>Writes baseline headers for the page from the bare tables its tags point at.</summary>
    private static void WriteHeadersFromTags(ReadOnlySpan<byte> data, TiffOldJpegPage page, MemoryStream stream)
    {
        int components = page.Samples;
        if (page.QuantizationTables is not { } quantization || quantization.Length < components
            || page.DcTables is not { } dc || dc.Length < components
            || page.AcTables is not { } ac || ac.Length < components)
        {
            throw new InvalidImageContentException("Old-style JPEG-compressed TIFF page has neither JPEG headers nor a complete set of tables.");
        }

        for (int c = 0; c < components; c++)
        {
            stream.Write([MarkerPrefix, Dqt, 0, 67, (byte)c]);
            stream.Write(Slice(data, quantization[c], 64));
        }

        // Baseline JPEG has two Huffman tables of each class, enough for every known writer: the chroma components
        // share theirs. Distinct tables per component are declared as an extended frame, which allows four.
        bool shared = components < 3 || (SameTable(data, dc[1], dc[2]) && SameTable(data, ac[1], ac[2]));
        for (int c = 0; c < (shared ? Math.Min(components, 2) : components); c++)
        {
            WriteHuffmanTable(stream, (byte)c, HuffmanTable(data, dc[c]));
            WriteHuffmanTable(stream, (byte)(0x10 | c), HuffmanTable(data, ac[c]));
        }

        int width = page.Tiled ? page.SegmentWidth : page.Width;
        int height = page.Tiled ? page.RowsPerSegment : page.Height;
        if (width > ushort.MaxValue || height > ushort.MaxValue)
        {
            throw new InvalidImageContentException("Old-style JPEG-compressed TIFF page is larger than a JPEG stream can be.");
        }

        stream.Write([MarkerPrefix, shared ? Sof0 : (byte)(Sof0 + 1), 0, (byte)(8 + (3 * components)), 8]);
        stream.Write([(byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, (byte)components]);
        for (int c = 0; c < components; c++)
        {
            int sampling = c == 0 && components > 1 ? (page.HorizontalSampling << 4) | page.VerticalSampling : 0x11;
            stream.Write([(byte)(c + 1), (byte)sampling, (byte)c]);
        }

        stream.Write([MarkerPrefix, Sos, 0, (byte)(6 + (2 * components)), (byte)components]);
        for (int c = 0; c < components; c++)
        {
            int table = shared ? Math.Min(c, 1) : c;
            stream.Write([(byte)(c + 1), (byte)((table << 4) | table)]);
        }

        stream.Write([0, 63, 0]);
    }

    private static void WriteHuffmanTable(MemoryStream stream, byte id, ReadOnlySpan<byte> table)
    {
        int length = table.Length + 3;
        stream.Write([MarkerPrefix, Dht, (byte)(length >> 8), (byte)length, id]);
        stream.Write(table);
    }

    /// <summary>SOI and an Adobe segment that settles how the decoder reads three components, whatever their identifiers.</summary>
    private static void WriteStart(MemoryStream stream, int samples, bool transformColor)
    {
        stream.Write([MarkerPrefix, Soi]);
        if (samples == 3)
        {
            stream.Write([MarkerPrefix, 0xEE, 0, 14]);
            stream.Write("Adobe"u8);
            stream.Write([0, 100, 0, 0, 0, 0, transformColor ? (byte)1 : (byte)0]);
        }
    }

    private static void WriteRestartInterval(MemoryStream stream, long interval)
    {
        if (interval is <= 0 or > ushort.MaxValue)
        {
            if (interval > 0)
            {
                throw new NotSupportedException("Old-style JPEG-compressed TIFF strips of more than 65535 blocks are not supported.");
            }

            return;
        }

        stream.Write([MarkerPrefix, Dri, 0, 4, (byte)(interval >> 8), (byte)interval]);
    }

    /// <summary>Writes entropy-coded data without the end-of-image or restart marker it may finish with.</summary>
    private static void WriteEntropy(MemoryStream stream, ReadOnlySpan<byte> entropy)
    {
        while (entropy.Length >= 2 && entropy[^2] == MarkerPrefix && entropy[^1] is >= Rst0 and <= Eoi)
        {
            entropy = entropy[..^2];
        }

        stream.Write(entropy);
    }

    /// <summary>A complete stream with the page's own colour interpretation in place of the application data it came with.</summary>
    private static byte[] WithColorTransform(ReadOnlySpan<byte> segment, int samples, bool transformColor)
    {
        using var stream = new MemoryStream(segment.Length + 32);
        WriteStart(stream, samples, transformColor);
        long headersStart = stream.Length;
        if (!CopyHeaders(segment, stream, out ReadOnlySpan<byte> entropy, out long restartInterval))
        {
            throw new InvalidImageContentException("Old-style JPEG-compressed TIFF segment has no scan header.");
        }

        byte[] all = stream.ToArray();
        stream.SetLength(0);
        stream.Write(all.AsSpan(0, (int)headersStart));
        WriteRestartInterval(stream, restartInterval);
        stream.Write(all.AsSpan((int)headersStart));
        stream.Write(entropy);
        return stream.ToArray();
    }

    // ----- Locating the parts -----

    /// <summary>True when the segment starts with SOI and goes on to a scan header.</summary>
    private static bool IsCompleteStream(ReadOnlySpan<byte> segment)
        => segment.Length > 4 && segment[0] == MarkerPrefix && segment[1] == Soi
            && CopyHeaders(segment, new MemoryStream(), out _, out _);

    /// <summary>The coded bytes of a strip or tile. A missing or overlong byte count, common in these files, means "up to the end".</summary>
    private static ReadOnlySpan<byte> Segment(ReadOnlySpan<byte> data, TiffOldJpegPage page, int index)
    {
        long offset = page.Offsets[index];
        if (offset < 0 || offset >= data.Length)
        {
            throw new InvalidImageContentException("TIFF strip data is truncated.");
        }

        long available = data.Length - offset;
        if (page.ByteCounts is { } counts && index < counts.Length && counts[index] > 0)
        {
            available = Math.Min(available, counts[index]);
        }
        else if (index + 1 < page.Offsets.Length && page.Offsets[index + 1] > offset)
        {
            available = Math.Min(available, page.Offsets[index + 1] - offset);
        }

        return data.Slice((int)offset, (int)available);
    }

    private static ReadOnlySpan<byte> InterchangeStream(ReadOnlySpan<byte> data, TiffOldJpegPage page)
    {
        long offset = page.InterchangeOffset;
        if (offset <= 0 || offset + 2 > data.Length || data[(int)offset] != MarkerPrefix || data[(int)offset + 1] != Soi)
        {
            return default;
        }

        long length = page.InterchangeLength > 0 ? Math.Min(page.InterchangeLength, data.Length - offset) : data.Length - offset;
        return data.Slice((int)offset, (int)length);
    }

    private static bool IsInside(long offset, TiffOldJpegPage page)
        => offset >= page.InterchangeOffset
            && (page.InterchangeLength <= 0 || offset < page.InterchangeOffset + page.InterchangeLength);

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, long offset, int length)
        => offset >= 0 && offset <= data.Length - length
            ? data.Slice((int)offset, length)
            : throw new InvalidImageContentException("Old-style JPEG-compressed TIFF table lies outside the file.");

    /// <summary>Sixteen code counts followed by as many values as they add up to.</summary>
    private static ReadOnlySpan<byte> HuffmanTable(ReadOnlySpan<byte> data, long offset)
    {
        int values = 0;
        foreach (byte count in Slice(data, offset, 16))
        {
            values += count;
        }

        return values <= 256
            ? Slice(data, offset, 16 + values)
            : throw new InvalidImageContentException("Old-style JPEG-compressed TIFF Huffman table is invalid.");
    }

    private static bool SameTable(ReadOnlySpan<byte> data, long first, long second)
        => first == second || HuffmanTable(data, first).SequenceEqual(HuffmanTable(data, second));

    /// <summary>Finds the frame header in assembled headers and returns the largest sampling factors.</summary>
    private static void ReadSampling(ReadOnlySpan<byte> headers, out int horizontal, out int vertical)
    {
        horizontal = vertical = 1;
        int position = 2;
        while (position + 4 <= headers.Length)
        {
            byte marker = headers[position + 1];
            int length = BinaryPrimitives.ReadUInt16BigEndian(headers[(position + 2)..]);
            if (marker is >= Sof0 and <= 0xCF and not Dht and not 0xC8 and not 0xCC && length >= 8)
            {
                int components = headers[position + 9];

                // The scan of a single component is not interleaved: its unit is one block whatever the factors say.
                for (int c = 0; components > 1 && c < components && position + 11 + (3 * c) < headers.Length; c++)
                {
                    byte factors = headers[position + 11 + (3 * c)];
                    horizontal = Math.Max(horizontal, factors >> 4);
                    vertical = Math.Max(vertical, factors & 15);
                }

                return;
            }

            position += 2 + length;
        }
    }

    // ----- Colour -----

    /// <summary>
    /// Converts YCbCr samples whose nominal range is given by ReferenceBlackWhite - in practice the video range,
    /// luma 16 to 235 and chroma 16 to 240 - to RGB in place.
    /// </summary>
    private static void ConvertWithReferenceRange(Span<byte> pixels, double[] reference)
    {
        double lumaScale = 255 / (reference[1] - reference[0]);
        double blueScale = 127 / (reference[3] - reference[2]);
        double redScale = 127 / (reference[5] - reference[4]);
        for (int i = 0; i + 2 < pixels.Length; i += 3)
        {
            double y = (pixels[i] - reference[0]) * lumaScale;
            double cb = (pixels[i + 1] - reference[2]) * blueScale;
            double cr = (pixels[i + 2] - reference[4]) * redScale;
            pixels[i] = ToByte(y + (1.402 * cr));
            pixels[i + 1] = ToByte(y - (0.344136 * cb) - (0.714136 * cr));
            pixels[i + 2] = ToByte(y + (1.772 * cb));
        }
    }

    private static byte ToByte(double value) => (byte)(Math.Clamp(value, 0, 255) + 0.5);

    private static int CeilingDivide(int value, int divisor) => (int)(((long)value + divisor - 1) / divisor);
}
