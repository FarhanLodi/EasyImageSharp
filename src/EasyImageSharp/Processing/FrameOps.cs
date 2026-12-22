using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using EasyImageSharp.PixelFormats;

namespace EasyImageSharp.Processing;

/// <summary>Static facts about a pixel format that processing operations branch on.</summary>
internal static class PixelFormatInfo<TPixel>
    where TPixel : unmanaged, IPixel<TPixel>
{
    /// <summary>Whether <typeparamref name="TPixel"/> stores an alpha channel (a transparent pixel survives a round trip).</summary>
    public static readonly bool HasAlpha = TPixel.FromRgba32(Rgba32.Transparent).ToRgba32().A != byte.MaxValue;
}

/// <summary>sRGB transfer-function tables shared by the companding resize and transform paths.</summary>
internal static class SrgbCompanding
{
    /// <summary>Linear-light value (scaled to 0..255) of each 8-bit sRGB code.</summary>
    public static readonly float[] ToLinear255 = BuildDecodeTable();

    /// <summary>Encodes a linear-light value in 0..255 back to an sRGB value in 0..255 (unclamped, unrounded).</summary>
    public static float ToSrgb255(float linear255)
    {
        float v = linear255 / 255f;
        if (v <= 0f)
        {
            return 0f;
        }

        if (v >= 1f)
        {
            return 255f;
        }

        float s = v <= 0.0031308f ? 12.92f * v : (1.055f * MathF.Pow(v, 1f / 2.4f)) - 0.055f;
        return s * 255f;
    }

    private static float[] BuildDecodeTable()
    {
        var table = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float c = i / 255f;
            float linear = c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
            table[i] = linear * 255f;
        }

        return table;
    }
}

/// <summary>Geometric operations on single frames.</summary>
internal static class FrameOps
{
    // ----- Resize -----

    /// <summary>
    /// Bytes of horizontally filtered rows one resize chunk may hold. Chunks are sized so this working set
    /// stays cache resident; the only cost of splitting is that the few rows shared with the next chunk are
    /// filtered twice.
    /// </summary>
    private const int ResizeChunkBudgetBytes = 1 << 21;

    /// <summary>
    /// Resizes with the given kernel. <paramref name="premultiplyAlpha"/> weights colours by alpha while filtering
    /// (only when the format has alpha); <paramref name="compand"/> filters in linear light. Opaque formats without
    /// companding take the historical straight-RGB path, so their output is unchanged.
    /// </summary>
    public static ImageFrame<TPixel> Resize<TPixel>(
        ImageFrame<TPixel> source, int width, int height, IResampler sampler, bool premultiplyAlpha = true, bool compand = false)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        Guard.MustBePositive(width, nameof(width));
        Guard.MustBePositive(height, nameof(height));
        ArgumentNullException.ThrowIfNull(sampler);
        if (!(sampler.Radius > 0f) || !float.IsFinite(sampler.Radius) || sampler.Radius > 1048576f)
            throw new ArgumentException("Resampler radius must be finite, positive, and no greater than 1048576.", nameof(sampler));
        if (width == source.Width && height == source.Height)
        {
            return source;
        }

        return sampler is NearestNeighborResampler
            ? NearestResize(source, width, height)
            : WeightedResize(source, width, height, sampler, premultiplyAlpha && PixelFormatInfo<TPixel>.HasAlpha, compand);
    }

    private static ImageFrame<TPixel> NearestResize<TPixel>(ImageFrame<TPixel> source, int width, int height)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        ImageFrame<TPixel> dest = FrameFactory.CreateUninitialized<TPixel>(width, height);
        int sourceWidth = source.Width;
        int sourceHeight = source.Height;
        bool sameWidth = width == sourceWidth;
        int[] columns = ArrayPool<int>.Shared.Rent(width);
        try
        {
            if (!sameWidth)
            {
                for (int x = 0; x < width; x++)
                {
                    columns[x] = Math.Min((int)(((long)x * sourceWidth) / width), sourceWidth - 1);
                }
            }

            ParallelRowIterator.IterateRows(width, height, (startRow, endRow) =>
            {
                for (int y = startRow; y < endRow; y++)
                {
                    Span<TPixel> sourceRow = source.GetRowSpan(Math.Min((int)(((long)y * sourceHeight) / height), sourceHeight - 1));
                    Span<TPixel> destRow = dest.GetRowSpan(y);
                    if (sameWidth)
                    {
                        sourceRow.CopyTo(destRow);
                        continue;
                    }

                    for (int x = 0; x < width; x++)
                    {
                        destRow[x] = sourceRow[columns[x]];
                    }
                }
            });
        }
        finally
        {
            ArrayPool<int>.Shared.Return(columns);
        }

        return dest;
    }

    private static ImageFrame<TPixel> WeightedResize<TPixel>(
        ImageFrame<TPixel> source, int width, int height, IResampler sampler, bool premultiply, bool compand)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        ImageFrame<TPixel> dest = FrameFactory.CreateUninitialized<TPixel>(width, height);
        var horizontal = ResizeKernelMap.Build(source.Width, width, sampler);
        var vertical = ResizeKernelMap.Build(source.Height, height, sampler);

        // L8 carries a single channel, so filtering it as four is three quarters wasted work.
        bool singleChannel = typeof(TPixel) == typeof(L8);
        int channels = singleChannel ? 1 : 4;
        int budgetRows = Math.Clamp(
            (int)(ResizeChunkBudgetBytes / Math.Max(1L, (long)width * channels * sizeof(float))),
            vertical.MaxLength,
            source.Height);
        (int Y0, int Y1)[] chunks = PlanResizeChunks(vertical, height, budgetRows);

        // Every chunk filters the source rows it needs and writes only its own destination rows, so the
        // chunks are independent and the arithmetic per output pixel is unchanged by the split.
        int pixelsPerChunk = (int)Math.Min(int.MaxValue, (long)width * height / chunks.Length);
        ParallelRowIterator.IterateRows(Math.Max(1, pixelsPerChunk), chunks.Length, (startChunk, endChunk) =>
        {
            for (int c = startChunk; c < endChunk; c++)
            {
                (int y0, int y1) = chunks[c];
                if (singleChannel)
                {
                    ResizeChunkSingleChannel(source, dest, horizontal, vertical, y0, y1, compand);
                }
                else
                {
                    ResizeChunkColor(source, dest, horizontal, vertical, y0, y1, premultiply, compand);
                }
            }
        });

        return dest;
    }

    /// <summary>Splits the destination rows into runs whose source windows fit inside the row budget.</summary>
    private static (int Y0, int Y1)[] PlanResizeChunks(ResizeKernelMap vertical, int height, int budgetRows)
    {
        var chunks = new List<(int, int)>();
        int y = 0;
        while (y < height)
        {
            int end = y + 1;

            // Start is non-decreasing, so the rows a run needs are Start[end] + Length[end] - Start[y].
            while (end < height && vertical.Start[end] + vertical.Length[end] - vertical.Start[y] <= budgetRows)
            {
                end++;
            }

            chunks.Add((y, end));
            y = end;
        }

        return chunks.ToArray();
    }

    /// <summary>Filters destination rows <c>[y0, y1)</c> of an RGBA-shaped format.</summary>
    private static void ResizeChunkColor<TPixel>(
        ImageFrame<TPixel> source, ImageFrame<TPixel> dest, ResizeKernelMap horizontal, ResizeKernelMap vertical,
        int y0, int y1, bool premultiply, bool compand)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        int width = dest.Width;
        int sourceWidth = source.Width;
        int firstRow = vertical.Start[y0];
        int rowCount = vertical.Start[y1 - 1] + vertical.Length[y1 - 1] - firstRow;

        Vector4[] filtered = ArrayPool<Vector4>.Shared.Rent(rowCount * width);
        Rgba32[] sourceRgba = ArrayPool<Rgba32>.Shared.Rent(sourceWidth);
        Vector4[] sourceVectors = ArrayPool<Vector4>.Shared.Rent(sourceWidth);
        Vector4[] accumulator = ArrayPool<Vector4>.Shared.Rent(width);
        Rgba32[] destRgba = ArrayPool<Rgba32>.Shared.Rent(width);
        try
        {
            Span<Rgba32> sourceRow = sourceRgba.AsSpan(0, sourceWidth);
            Span<Vector4> sourceVectorRow = sourceVectors.AsSpan(0, sourceWidth);
            for (int r = 0; r < rowCount; r++)
            {
                OperationExecution.Checkpoint();
                if (PixelOps.IsHighPrecision<TPixel>())
                {
                    Span<TPixel> pixels = source.GetRowSpan(firstRow + r);
                    for (int x = 0; x < sourceWidth; x++)
                        sourceVectorRow[x] = HighPrecisionSampling.Load(pixels[x].ToScaledVector4(), premultiply, compand);
                }
                else
                {
                    PixelOps.ToRgba32<TPixel>(source.GetRowSpan(firstRow + r), sourceRow);
                    LoadRow(sourceRow, sourceVectorRow, premultiply, compand);
                }
                HorizontalPass(sourceVectorRow, filtered.AsSpan(r * width, width), horizontal);
            }

            Span<Vector4> accumulate = accumulator.AsSpan(0, width);
            Span<Rgba32> destRow = destRgba.AsSpan(0, width);
            for (int y = y0; y < y1; y++)
            {
                OperationExecution.Checkpoint();
                VerticalPass(filtered, firstRow, width, vertical, y, accumulate);
                if (PixelOps.IsHighPrecision<TPixel>())
                {
                    Span<TPixel> pixels = dest.GetRowSpan(y);
                    for (int x = 0; x < width; x++)
                        pixels[x] = TPixel.FromScaledVector4(HighPrecisionSampling.Store(accumulate[x], premultiply, compand));
                    continue;
                }
                StoreRow(accumulate, destRow, premultiply, compand);

                PixelOps.FromRgba32<TPixel>(destRow, dest.GetRowSpan(y));
            }
        }
        finally
        {
            ArrayPool<Rgba32>.Shared.Return(destRgba);
            ArrayPool<Vector4>.Shared.Return(accumulator);
            ArrayPool<Vector4>.Shared.Return(sourceVectors);
            ArrayPool<Rgba32>.Shared.Return(sourceRgba);
            ArrayPool<Vector4>.Shared.Return(filtered);
        }
    }

    /// <summary>
    /// Filters destination rows <c>[y0, y1)</c> of <see cref="L8"/>. Because the three colour channels of a
    /// grayscale pixel hold the same value they also filter to the same value, so one channel is carried and
    /// the result is expanded through the same <c>Rgba32</c> round trip the colour path uses, via a table.
    /// </summary>
    private static void ResizeChunkSingleChannel<TPixel>(
        ImageFrame<TPixel> source, ImageFrame<TPixel> dest, ResizeKernelMap horizontal, ResizeKernelMap vertical,
        int y0, int y1, bool compand)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        int width = dest.Width;
        int sourceWidth = source.Width;
        int firstRow = vertical.Start[y0];
        int rowCount = vertical.Start[y1 - 1] + vertical.Length[y1 - 1] - firstRow;

        float[] filtered = ArrayPool<float>.Shared.Rent(rowCount * width);
        float[] sourceValues = ArrayPool<float>.Shared.Rent(sourceWidth);
        float[] accumulator = ArrayPool<float>.Shared.Rent(width);
        try
        {
            Span<float> sourceRow = sourceValues.AsSpan(0, sourceWidth);
            float[] toLinear = SrgbCompanding.ToLinear255;
            for (int r = 0; r < rowCount; r++)
            {
                ReadOnlySpan<byte> samples = MemoryMarshal.AsBytes(source.GetRowSpan(firstRow + r));
                if (compand)
                {
                    for (int x = 0; x < sourceWidth; x++)
                    {
                        sourceRow[x] = toLinear[samples[x]];
                    }
                }
                else
                {
                    for (int x = 0; x < sourceWidth; x++)
                    {
                        sourceRow[x] = samples[x];
                    }
                }

                HorizontalPassSingleChannel(sourceRow, filtered.AsSpan(r * width, width), horizontal);
            }

            TPixel[] lut = GrayLut<TPixel>.Table;
            Span<float> accumulate = accumulator.AsSpan(0, width);
            for (int y = y0; y < y1; y++)
            {
                int start = vertical.Start[y] - firstRow;
                int length = vertical.Length[y];
                ReadOnlySpan<float> weights = vertical.Weights.AsSpan(vertical.Offset[y], length);
                AccumulateRows(filtered.AsSpan(start * width, length * width), accumulate, weights);

                Span<TPixel> destRow = dest.GetRowSpan(y);
                for (int x = 0; x < width; x++)
                {
                    float value = compand ? SrgbCompanding.ToSrgb255(accumulate[x]) : accumulate[x];
                    destRow[x] = lut[(byte)Math.Clamp((int)(value + 0.5f), 0, 255)];
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(accumulator);
            ArrayPool<float>.Shared.Return(sourceValues);
            ArrayPool<float>.Shared.Return(filtered);
        }
    }

    /// <summary>Maps a filtered grey level onto the pixel format exactly as the colour path's round trip does.</summary>
    private static class GrayLut<TPixel>
        where TPixel : unmanaged, IPixel<TPixel>
    {
        public static readonly TPixel[] Table = Build();

        private static TPixel[] Build()
        {
            var table = new TPixel[256];
            for (int v = 0; v < 256; v++)
            {
                table[v] = TPixel.FromRgba32(new Rgba32((byte)v, (byte)v, (byte)v, byte.MaxValue));
            }

            return table;
        }
    }

    /// <summary>
    /// Applies the horizontal kernel to one source row. Even and odd taps are summed separately and added at the end,
    /// which lets a 256-bit register carry two taps at a time; the 128-bit path adds in the same order, so the result
    /// does not depend on the machine.
    /// </summary>
    internal static void HorizontalPass(ReadOnlySpan<Vector4> source, Span<Vector4> destination, ResizeKernelMap map)
    {
        ref Vector4 samples = ref MemoryMarshal.GetReference(source);
        ref float weights = ref MemoryMarshal.GetReference(map.Weights.AsSpan());
        bool wide = Avx2.IsSupported && SimdConfig.Vector256Enabled;
        for (int x = 0; x < destination.Length; x++)
        {
            ref Vector4 window = ref Unsafe.Add(ref samples, (uint)map.Start[x]);
            ref float tap = ref Unsafe.Add(ref weights, (uint)map.Offset[x]);
            int length = map.Length[x];
            int i = 0;
            Vector4 even;
            Vector4 odd;
            if (wide)
            {
                Vector256<float> sum = Vector256<float>.Zero;
                ref float window1 = ref Unsafe.As<Vector4, float>(ref window);
                for (; i <= length - 2; i += 2)
                {
                    // Two weights, each repeated over the four channels of its pixel.
                    Vector256<float> pair = Avx2.PermuteVar8x32(
                        Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<double>(ref Unsafe.As<float, byte>(ref Unsafe.Add(ref tap, (uint)i))))
                            .AsSingle().ToVector256Unsafe(),
                        Vector256.Create(0, 0, 0, 0, 1, 1, 1, 1));
                    sum += Vector256.LoadUnsafe(ref window1, (nuint)(uint)(i * 4)) * pair;
                }

                even = sum.GetLower().AsVector4();
                odd = sum.GetUpper().AsVector4();
            }
            else
            {
                even = Vector4.Zero;
                odd = Vector4.Zero;
                for (; i <= length - 2; i += 2)
                {
                    even += Unsafe.Add(ref window, (uint)i) * Unsafe.Add(ref tap, (uint)i);
                    odd += Unsafe.Add(ref window, (uint)(i + 1)) * Unsafe.Add(ref tap, (uint)(i + 1));
                }
            }

            if (i < length)
            {
                even += Unsafe.Add(ref window, (uint)i) * Unsafe.Add(ref tap, (uint)i);
            }

            destination[x] = even + odd;
        }
    }

    /// <summary>Applies the horizontal kernel to one single-channel source row.</summary>
    private static void HorizontalPassSingleChannel(ReadOnlySpan<float> source, Span<float> destination, ResizeKernelMap map)
    {
        ref float samples = ref MemoryMarshal.GetReference(source);
        ref float weights = ref MemoryMarshal.GetReference(map.Weights.AsSpan());
        for (int x = 0; x < destination.Length; x++)
        {
            ref float window = ref Unsafe.Add(ref samples, (uint)map.Start[x]);
            ref float tap = ref Unsafe.Add(ref weights, (uint)map.Offset[x]);
            int length = map.Length[x];
            float sum = 0f;
            for (int i = 0; i < length; i++)
            {
                sum += Unsafe.Add(ref window, (uint)i) * Unsafe.Add(ref tap, (uint)i);
            }

            destination[x] = sum;
        }
    }

    /// <summary>
    /// Applies the vertical kernel to one destination row. Taps are accumulated whole-row at a time, in the
    /// same ascending order the per-pixel loop used, which keeps the sum bit-identical while letting each
    /// tap run as a straight-line vector loop over contiguous memory.
    /// </summary>
    private static void VerticalPass(
        Vector4[] filtered, int firstRow, int width, ResizeKernelMap map, int y, Span<Vector4> accumulator)
    {
        int length = map.Length[y];
        AccumulateRows(
            MemoryMarshal.Cast<Vector4, float>(filtered.AsSpan((map.Start[y] - firstRow) * width, length * width)),
            MemoryMarshal.Cast<Vector4, float>(accumulator[..width]),
            map.Weights.AsSpan(map.Offset[y], length));
    }

    /// <summary>
    /// Sums consecutive rows of <paramref name="rows"/>, each scaled by its weight, into <paramref name="accumulator"/>.
    /// Four rows are folded in per pass over the accumulator, in ascending order, so the result is bit-identical to calling
    /// <see cref="AccumulateScaled"/> once per row but reads and writes the accumulator a quarter as often.
    /// </summary>
    internal static void AccumulateRows(ReadOnlySpan<float> rows, Span<float> accumulator, ReadOnlySpan<float> weights)
    {
        int count = accumulator.Length;
        int row = 0;
        if (SimdConfig.Vector256Enabled && count >= Vector256<float>.Count)
        {
            for (; row <= weights.Length - 4; row += 4)
            {
                ReadOnlySpan<float> group = rows.Slice(row * count, 4 * count);
                ref float r0 = ref MemoryMarshal.GetReference(group);
                ref float acc = ref MemoryMarshal.GetReference(accumulator);
                Vector256<float> w0 = Vector256.Create(weights[row]);
                Vector256<float> w1 = Vector256.Create(weights[row + 1]);
                Vector256<float> w2 = Vector256.Create(weights[row + 2]);
                Vector256<float> w3 = Vector256.Create(weights[row + 3]);
                nuint stride = (nuint)count;
                int i = 0;
                for (; i <= count - Vector256<float>.Count; i += Vector256<float>.Count)
                {
                    nuint at = (nuint)i;
                    Vector256<float> sum = Vector256.LoadUnsafe(ref r0, at) * w0;
                    if (row > 0)
                    {
                        sum += Vector256.LoadUnsafe(ref acc, at);
                    }

                    sum += Vector256.LoadUnsafe(ref r0, at + stride) * w1;
                    sum += Vector256.LoadUnsafe(ref r0, at + (2 * stride)) * w2;
                    sum += Vector256.LoadUnsafe(ref r0, at + (3 * stride)) * w3;
                    sum.StoreUnsafe(ref acc, at);
                }

                for (; i < count; i++)
                {
                    float sum = group[i] * weights[row];
                    if (row > 0)
                    {
                        sum += accumulator[i];
                    }

                    sum += group[i + count] * weights[row + 1];
                    sum += group[i + (2 * count)] * weights[row + 2];
                    sum += group[i + (3 * count)] * weights[row + 3];
                    accumulator[i] = sum;
                }
            }
        }

        for (; row < weights.Length; row++)
        {
            AccumulateScaled(rows.Slice(row * count, count), accumulator, weights[row], row == 0);
        }
    }

    /// <summary>
    /// <c>accumulator += source * weight</c>, or <c>accumulator = source * weight</c> for the first tap.
    /// Float addition is commutative, so folding the running sum in from the right leaves the result exact.
    /// </summary>
    internal static void AccumulateScaled(ReadOnlySpan<float> source, Span<float> accumulator, float weight, bool first)
    {
        int count = source.Length;
        ref float src = ref MemoryMarshal.GetReference(source);
        ref float acc = ref MemoryMarshal.GetReference(accumulator);
        int i = 0;

        if (SimdConfig.Vector256Enabled && count >= Vector256<float>.Count)
        {
            Vector256<float> scale = Vector256.Create(weight);
            for (; i <= count - Vector256<float>.Count; i += Vector256<float>.Count)
            {
                Vector256<float> value = Vector256.LoadUnsafe(ref src, (nuint)i) * scale;
                if (!first)
                {
                    value += Vector256.LoadUnsafe(ref acc, (nuint)i);
                }

                value.StoreUnsafe(ref acc, (nuint)i);
            }
        }

        if (SimdConfig.Vector128Enabled)
        {
            Vector128<float> scale = Vector128.Create(weight);
            for (; i <= count - Vector128<float>.Count; i += Vector128<float>.Count)
            {
                Vector128<float> value = Vector128.LoadUnsafe(ref src, (nuint)i) * scale;
                if (!first)
                {
                    value += Vector128.LoadUnsafe(ref acc, (nuint)i);
                }

                value.StoreUnsafe(ref acc, (nuint)i);
            }
        }

        for (; i < count; i++)
        {
            float value = Unsafe.Add(ref src, (uint)i) * weight;
            Unsafe.Add(ref acc, (uint)i) = first ? value : Unsafe.Add(ref acc, (uint)i) + value;
        }
    }

    /// <summary>Whether every pixel of the row has full alpha.</summary>
    private static bool IsOpaque(ReadOnlySpan<Rgba32> row)
    {
        ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<Rgba32, uint>(row);
        uint alpha = Unsafe.BitCast<Rgba32, uint>(new Rgba32(0, 0, 0, byte.MaxValue));
        ref uint first = ref MemoryMarshal.GetReference(pixels);
        int x = 0;
        if (SimdConfig.Vector128Enabled)
        {
            Vector128<uint> mask = Vector128.Create(alpha);
            for (; x <= pixels.Length - 8; x += 8)
            {
                Vector128<uint> both = Vector128.LoadUnsafe(ref first, (nuint)x) & Vector128.LoadUnsafe(ref first, (nuint)(x + 4));
                if ((both & mask) != mask)
                {
                    return false;
                }
            }
        }

        for (; x < pixels.Length; x++)
        {
            if ((pixels[x] & alpha) != alpha)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Expands a row of pixels into filter-space vectors (0..255 range, optionally linear light and/or premultiplied).</summary>
    internal static void LoadRow(ReadOnlySpan<Rgba32> source, Span<Vector4> destination, bool premultiply, bool compand)
    {
        if (!compand && (!premultiply || IsOpaque(source)))
        {
            // Weighting by an alpha of one changes nothing, so an opaque row needs no weighting.
            PixelOps.WidenToSingle(source, MemoryMarshal.Cast<Vector4, float>(destination));
            return;
        }

        float[] toLinear = SrgbCompanding.ToLinear255;
        for (int i = 0; i < source.Length; i++)
        {
            Rgba32 p = source[i];
            Vector4 v = compand
                ? new Vector4(toLinear[p.R], toLinear[p.G], toLinear[p.B], p.A)
                : new Vector4(p.R, p.G, p.B, p.A);
            if (premultiply)
            {
                float a = p.A / 255f;
                v = new Vector4(v.X * a, v.Y * a, v.Z * a, v.W);
            }

            destination[i] = v;
        }
    }

    /// <summary>Converts a row of filtered vectors back to pixels; every pixel equals what <see cref="StorePixel"/> returns.</summary>
    internal static void StoreRow(ReadOnlySpan<Vector4> source, Span<Rgba32> destination, bool premultiply, bool compand)
    {
        int x = 0;
        if (!compand && SimdConfig.Vector128Enabled)
        {
            ref float values = ref Unsafe.As<Vector4, float>(ref MemoryMarshal.GetReference(source));
            ref byte pixels = ref Unsafe.As<Rgba32, byte>(ref MemoryMarshal.GetReference(destination[..source.Length]));
            for (; x <= source.Length - 4; x += 4)
            {
                nuint at = (nuint)(x * 4);
                Vector128<int> p0 = ToChannels(Vector128.LoadUnsafe(ref values, at), premultiply);
                Vector128<int> p1 = ToChannels(Vector128.LoadUnsafe(ref values, at + 4), premultiply);
                Vector128<int> p2 = ToChannels(Vector128.LoadUnsafe(ref values, at + 8), premultiply);
                Vector128<int> p3 = ToChannels(Vector128.LoadUnsafe(ref values, at + 12), premultiply);
                Vector128.Narrow(Vector128.Narrow(p0, p1).AsUInt16(), Vector128.Narrow(p2, p3).AsUInt16()).StoreUnsafe(ref pixels, at);
            }
        }

        for (; x < source.Length; x++)
        {
            destination[x] = StorePixel(source[x], premultiply, compand);
        }
    }

    /// <summary>The four channels of one pixel, 0 to 255, as <see cref="StorePixel"/> rounds and clamps them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> ToChannels(Vector128<float> value, bool premultiplied)
    {
        Vector128<int> keep = Vector128<int>.AllBitsSet;
        if (premultiplied)
        {
            Vector128<float> alpha = Vector128.Shuffle(value, Vector128.Create(3, 3, 3, 3));
            keep = Vector128.GreaterThanOrEqual(alpha, Vector128.Create(0.5f)).AsInt32();
            Vector128<float> colour = value * (Vector128.Create(255f) / alpha);
            value = Vector128.ConditionalSelect(Vector128.Create(-1, -1, -1, 0).AsSingle(), colour, value);
        }

        Vector128<int> rounded = Vector128.ConvertToInt32(value + Vector128.Create(0.5f)) & keep;
        return Vector128.Min(Vector128.Max(rounded, Vector128<int>.Zero), Vector128.Create(255));
    }

    /// <summary>Converts a filtered vector back to a pixel, undoing premultiplication and companding as requested.</summary>
    internal static Rgba32 StorePixel(Vector4 value, bool premultiply, bool compand)
    {
        if (premultiply)
        {
            // An alpha that rounds to zero carries no usable colour: emit canonical transparent black.
            if (value.W < 0.5f)
            {
                return Rgba32.Transparent;
            }

            float scale = 255f / value.W;
            value = new Vector4(value.X * scale, value.Y * scale, value.Z * scale, value.W);
        }

        if (compand)
        {
            value = new Vector4(
                SrgbCompanding.ToSrgb255(value.X),
                SrgbCompanding.ToSrgb255(value.Y),
                SrgbCompanding.ToSrgb255(value.Z),
                value.W);
        }

        return ToRgba32(value);
    }

    internal static Rgba32 ToRgba32(Vector4 value) => new(
        (byte)Math.Clamp((int)(value.X + 0.5f), 0, 255),
        (byte)Math.Clamp((int)(value.Y + 0.5f), 0, 255),
        (byte)Math.Clamp((int)(value.Z + 0.5f), 0, 255),
        (byte)Math.Clamp((int)(value.W + 0.5f), 0, 255));

    // ----- Rotation / flipping -----

    /// <summary>Side of the square block a transposing rotation works on, so both images stay in cache.</summary>
    private const int TransposeBlock = 32;

    public static ImageFrame<TPixel> Rotate90<TPixel>(ImageFrame<TPixel> source)
        where TPixel : unmanaged, IPixel<TPixel>
        => Transpose(source, flipRows: true);

    public static ImageFrame<TPixel> Rotate270<TPixel>(ImageFrame<TPixel> source)
        where TPixel : unmanaged, IPixel<TPixel>
        => Transpose(source, flipRows: false);

    /// <summary>
    /// Transposes the frame, reversing either the source rows (a quarter turn clockwise) or the source
    /// columns (counter-clockwise). Both images are walked in square blocks: a naive double loop strides the
    /// full width of one of them on every step, which misses the cache on all but the narrowest images.
    /// </summary>
    private static ImageFrame<TPixel> Transpose<TPixel>(ImageFrame<TPixel> source, bool flipRows)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        int width = source.Height;
        int height = source.Width;
        ImageFrame<TPixel> dest = FrameFactory.CreateUninitialized<TPixel>(width, height);
        int sourceHeight = source.Height;
        int sourceWidth = source.Width;

        ParallelRowIterator.IterateRows(width, height, (startRow, endRow) =>
        {
            for (int y0 = startRow; y0 < endRow; y0 += TransposeBlock)
            {
                int yEnd = Math.Min(y0 + TransposeBlock, endRow);
                for (int x0 = 0; x0 < width; x0 += TransposeBlock)
                {
                    int xEnd = Math.Min(x0 + TransposeBlock, width);
                    for (int y = y0; y < yEnd; y++)
                    {
                        Span<TPixel> destRow = dest.GetRowSpan(y);
                        int sourceX = flipRows ? y : sourceWidth - 1 - y;
                        for (int x = x0; x < xEnd; x++)
                        {
                            Span<TPixel> sourceRow = source.GetRowSpan(flipRows ? sourceHeight - 1 - x : x);
                            destRow[x] = sourceRow[sourceX];
                        }
                    }
                }
            }
        });

        return dest;
    }

    public static ImageFrame<TPixel> Rotate180<TPixel>(ImageFrame<TPixel> source)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        int width = source.Width;
        int height = source.Height;
        ImageFrame<TPixel> dest = FrameFactory.CreateUninitialized<TPixel>(width, height);
        ParallelRowIterator.IterateRows(width, height, (startRow, endRow) =>
        {
            for (int y = startRow; y < endRow; y++)
            {
                Span<TPixel> destRow = dest.GetRowSpan(y);
                source.GetRowSpan(height - 1 - y).CopyTo(destRow);
                destRow.Reverse();
            }
        });

        return dest;
    }

    /// <summary>Rotates clockwise by an arbitrary angle with bilinear sampling, expanding the canvas.</summary>
    public static ImageFrame<TPixel> RotateArbitrary<TPixel>(ImageFrame<TPixel> source, float degrees, Rgba32 background)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        if (!float.IsFinite(degrees))
        {
            throw new ArgumentOutOfRangeException(nameof(degrees), "Rotation angle must be finite.");
        }

        double radians = degrees * Math.PI / 180.0;
        double cos = Math.Cos(radians);
        double sin = Math.Sin(radians);
        int w = source.Width;
        int h = source.Height;
        double expandedWidth = Math.Ceiling(Math.Abs(w * cos) + Math.Abs(h * sin));
        double expandedHeight = Math.Ceiling(Math.Abs(w * sin) + Math.Abs(h * cos));
        if (expandedWidth > int.MaxValue || expandedHeight > int.MaxValue)
        {
            throw new InvalidImageContentException("Rotated dimensions exceed the supported buffer size.");
        }

        int newW = Math.Max(1, (int)expandedWidth);
        int newH = Math.Max(1, (int)expandedHeight);

        // Validate and allocate the destination before allocating any scratch storage.
        var dest = FrameFactory.CreateUninitialized<TPixel>(newW, newH);
        if (PixelOps.IsHighPrecision<TPixel>())
        {
            RotateHighPrecision(source, dest, cos, sin, background);
            return dest;
        }

        // Pre-convert the source to Rgba32 for fast repeated sampling.
        var src = new Rgba32[w * h];
        for (int y = 0; y < h; y++)
        {
            PixelOps.ToRgba32<TPixel>(source.GetRowSpan(y), src.AsSpan(y * w, w));
        }

        double halfDestW = newW / 2.0;
        double halfDestH = newH / 2.0;
        double halfSrcW = w / 2.0;
        double halfSrcH = h / 2.0;

        ParallelRowIterator.IterateRows(newW, newH, (startRow, endRow) =>
        {
            var destRow = new Rgba32[newW];
            for (int dy = startRow; dy < endRow; dy++)
            {
                double ty = dy + 0.5 - halfDestH;
                for (int dx = 0; dx < newW; dx++)
                {
                    double tx = dx + 0.5 - halfDestW;
                    double sx = (cos * tx) + (sin * ty) + halfSrcW - 0.5;
                    double sy = (-sin * tx) + (cos * ty) + halfSrcH - 0.5;
                    destRow[dx] = BilinearSample(src, w, h, sx, sy, background);
                }

                PixelOps.FromRgba32<TPixel>(destRow, dest.GetRowSpan(dy));
            }
        });

        return dest;
    }

    // Read source pixels directly: this avoids a full-image scratch copy and preserves HDR and
    // 16-bit detail. Legacy byte formats retain their historical straight-alpha interpolation.
    private static void RotateHighPrecision<TPixel>(ImageFrame<TPixel> source, ImageFrame<TPixel> dest,
        double cos, double sin, Rgba32 background)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        Vector4 fill = background.ToScaledVector4();
        bool hasAlpha = PixelFormatInfo<TPixel>.HasAlpha;
        ParallelRowIterator.IterateRows(dest.Width, dest.Height, (startRow, endRow) =>
        {
            for (int y = startRow; y < endRow; y++)
            {
                Span<TPixel> row = dest.GetRowSpan(y);
                double ty = y + 0.5 - (dest.Height / 2.0);
                for (int x = 0; x < dest.Width; x++)
                {
                    double tx = x + 0.5 - (dest.Width / 2.0);
                    double sx = (cos * tx) + (sin * ty) + (source.Width / 2.0) - 0.5;
                    double sy = (-sin * tx) + (cos * ty) + (source.Height / 2.0) - 0.5;
                    int x0 = (int)Math.Floor(sx);
                    int y0 = (int)Math.Floor(sy);
                    float fx = (float)(sx - x0);
                    float fy = (float)(sy - y0);
                    Vector4 top = Vector4.Lerp(Sample(x0, y0), Sample(x0 + 1, y0), fx);
                    Vector4 bottom = Vector4.Lerp(Sample(x0, y0 + 1), Sample(x0 + 1, y0 + 1), fx);
                    Vector4 value = Vector4.Lerp(top, bottom, fy);
                    if (hasAlpha)
                    {
                        value = value.W > 0f
                            ? new Vector4(value.X / value.W, value.Y / value.W, value.Z / value.W, value.W)
                            : Vector4.Zero;
                    }

                    row[x] = TPixel.FromScaledVector4(value);
                }
            }
        });

        Vector4 Sample(int x, int y)
        {
            Vector4 value = (uint)x < (uint)source.Width && (uint)y < (uint)source.Height
                ? source.GetRowSpan(y)[x].ToScaledVector4()
                : fill;
            return hasAlpha ? new Vector4(value.X * value.W, value.Y * value.W, value.Z * value.W, value.W) : value;
        }
    }

    private static Rgba32 BilinearSample(Rgba32[] src, int width, int height, double x, double y, Rgba32 background)
    {
        int x0 = (int)Math.Floor(x);
        int y0 = (int)Math.Floor(y);
        if (x0 < -1 || y0 < -1 || x0 >= width || y0 >= height)
        {
            return background;
        }

        float fx = (float)(x - x0);
        float fy = (float)(y - y0);

        Vector4 p00 = SampleOrBackground(src, width, height, x0, y0, background);
        Vector4 p10 = SampleOrBackground(src, width, height, x0 + 1, y0, background);
        Vector4 p01 = SampleOrBackground(src, width, height, x0, y0 + 1, background);
        Vector4 p11 = SampleOrBackground(src, width, height, x0 + 1, y0 + 1, background);

        Vector4 top = Vector4.Lerp(p00, p10, fx);
        Vector4 bottom = Vector4.Lerp(p01, p11, fx);
        return ToRgba32(Vector4.Lerp(top, bottom, fy));
    }

    private static Vector4 SampleOrBackground(Rgba32[] src, int width, int height, int x, int y, Rgba32 background)
    {
        Rgba32 p = (uint)x < (uint)width && (uint)y < (uint)height ? src[(y * width) + x] : background;
        return new Vector4(p.R, p.G, p.B, p.A);
    }

    public static ImageFrame<TPixel> Flip<TPixel>(ImageFrame<TPixel> source, FlipMode mode)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        int width = source.Width;
        int height = source.Height;
        ImageFrame<TPixel> dest = FrameFactory.CreateUninitialized<TPixel>(width, height);
        bool horizontal = mode == FlipMode.Horizontal;
        ParallelRowIterator.IterateRows(width, height, (startRow, endRow) =>
        {
            for (int y = startRow; y < endRow; y++)
            {
                Span<TPixel> destRow = dest.GetRowSpan(y);
                source.GetRowSpan(horizontal ? y : height - 1 - y).CopyTo(destRow);
                if (horizontal)
                {
                    destRow.Reverse();
                }
            }
        });

        return dest;
    }

    // ----- Crop / pad / composite -----

    public static ImageFrame<TPixel> Crop<TPixel>(ImageFrame<TPixel> source, Rectangle bounds)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        if (bounds.Width <= 0 || bounds.Height <= 0
            || bounds.X < 0 || bounds.Y < 0
            || bounds.Right > source.Width || bounds.Bottom > source.Height)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bounds), bounds, $"Crop rectangle must lie inside the image bounds {source.Width}x{source.Height}.");
        }

        // Uninitialized is safe: every destination row is copied in full below.
        ImageFrame<TPixel> dest = FrameFactory.CreateUninitialized<TPixel>(bounds.Width, bounds.Height);
        for (int y = 0; y < bounds.Height; y++)
        {
            source.GetRowSpan(bounds.Y + y).Slice(bounds.X, bounds.Width).CopyTo(dest.GetRowSpan(y));
        }

        return dest;
    }

    /// <summary>Centers the source on a canvas of the given size; crops when the canvas is smaller.</summary>
    /// <summary>Centers the source on a canvas of the given size; crops when the canvas is smaller.</summary>
    public static ImageFrame<TPixel> PadToCanvas<TPixel>(ImageFrame<TPixel> source, int width, int height, Rgba32 background)
        where TPixel : unmanaged, IPixel<TPixel>
        => PlaceOnCanvas(source, width, height, (width - source.Width) / 2, (height - source.Height) / 2, background);

    /// <summary>
    /// Places the source on a canvas of the given size with its top-left corner at (<paramref name="offsetX"/>,
    /// <paramref name="offsetY"/>); parts outside the canvas are clipped and the rest is filled with
    /// <paramref name="background"/>. Negative offsets therefore crop.
    /// </summary>
    public static ImageFrame<TPixel> PlaceOnCanvas<TPixel>(
        ImageFrame<TPixel> source, int width, int height, int offsetX, int offsetY, Rgba32 background)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        Guard.MustBePositive(width, nameof(width));
        Guard.MustBePositive(height, nameof(height));

        // Uninitialized is safe: either the background fill below covers the whole canvas, or the source covers
        // it (copyWidth == width and copyHeight == height) and every row is copied in full.
        ImageFrame<TPixel> dest = FrameFactory.CreateUninitialized<TPixel>(width, height);
        int srcStartX = Math.Max(0, -offsetX);
        int srcStartY = Math.Max(0, -offsetY);
        int destStartX = Math.Max(0, offsetX);
        int destStartY = Math.Max(0, offsetY);
        int copyWidth = Math.Min(source.Width - srcStartX, width - destStartX);
        int copyHeight = Math.Min(source.Height - srcStartY, height - destStartY);

        // Only paint the background where the source does not fully cover the canvas.
        if (copyWidth < width || copyHeight < height)
        {
            dest.PixelSpan.Fill(TPixel.FromRgba32(background));
        }

        if (copyWidth <= 0 || copyHeight <= 0)
        {
            return dest; // The source lies entirely outside the canvas.
        }

        for (int y = 0; y < copyHeight; y++)
        {
            source.GetRowSpan(srcStartY + y).Slice(srcStartX, copyWidth)
                .CopyTo(dest.GetRowSpan(destStartY + y)[destStartX..]);
        }

        return dest;
    }

    /// <summary>Offset of <paramref name="content"/> inside <paramref name="canvas"/> along one axis for an anchor.</summary>
    public static int AnchorOffset(AnchorPositionMode anchor, bool horizontal, int canvas, int content)
    {
        bool start = horizontal
            ? anchor is AnchorPositionMode.Left or AnchorPositionMode.TopLeft or AnchorPositionMode.BottomLeft
            : anchor is AnchorPositionMode.Top or AnchorPositionMode.TopLeft or AnchorPositionMode.TopRight;
        bool end = horizontal
            ? anchor is AnchorPositionMode.Right or AnchorPositionMode.TopRight or AnchorPositionMode.BottomRight
            : anchor is AnchorPositionMode.Bottom or AnchorPositionMode.BottomLeft or AnchorPositionMode.BottomRight;
        if (start)
        {
            return 0;
        }

        if (end)
        {
            return canvas - content;
        }

        return (canvas - content) / 2;
    }

    // ----- Entropy crop -----

    /// <summary>
    /// Finds the bounding box of "interesting" content: the Sobel gradient magnitude of the luminance is normalised
    /// so a full-contrast step edge scores 1.0, and every pixel scoring at least <paramref name="threshold"/> is
    /// kept. Returns the full frame when nothing exceeds the threshold.
    /// </summary>
    public static Rectangle EntropyCropBounds<TPixel>(ImageFrame<TPixel> source, float threshold)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        int width = source.Width;
        int height = source.Height;
        Rectangle full = new(0, 0, width, height);
        if (width < 3 || height < 3)
        {
            return full;
        }

        var gray = new byte[width * height];
        ParallelRowIterator.IterateRows(width, height, (startRow, endRow) =>
        {
            var row = new Rgba32[width];
            for (int y = startRow; y < endRow; y++)
            {
                PixelOps.ToRgba32<TPixel>(source.GetRowSpan(y), row);
                int offset = y * width;
                for (int x = 0; x < width; x++)
                {
                    gray[offset + x] = PixelOps.Luminance8(row[x]);
                }
            }
        });

        // A black-to-white step gives |gx| = 4 * 255, so dividing by 4 * 255 maps a full-contrast edge to 1.
        float cutoff = Math.Clamp(threshold, 0f, 1f) * 4f * 255f;
        float cutoffSquared = cutoff * cutoff;
        int minX = int.MaxValue;
        int minY = int.MaxValue;
        int maxX = -1;
        int maxY = -1;
        object gate = new();
        ParallelRowIterator.IterateRows(width, height, (startRow, endRow) =>
        {
            int localMinX = int.MaxValue;
            int localMinY = int.MaxValue;
            int localMaxX = -1;
            int localMaxY = -1;
            for (int y = startRow; y < endRow; y++)
            {
                int up = Math.Max(0, y - 1) * width;
                int mid = y * width;
                int down = Math.Min(height - 1, y + 1) * width;
                for (int x = 0; x < width; x++)
                {
                    int left = Math.Max(0, x - 1);
                    int right = Math.Min(width - 1, x + 1);
                    int gx = (gray[up + right] + (2 * gray[mid + right]) + gray[down + right])
                        - (gray[up + left] + (2 * gray[mid + left]) + gray[down + left]);
                    int gy = (gray[down + left] + (2 * gray[down + x]) + gray[down + right])
                        - (gray[up + left] + (2 * gray[up + x]) + gray[up + right]);
                    if (((float)gx * gx) + ((float)gy * gy) >= cutoffSquared)
                    {
                        if (x < localMinX)
                        {
                            localMinX = x;
                        }

                        if (x > localMaxX)
                        {
                            localMaxX = x;
                        }

                        if (y < localMinY)
                        {
                            localMinY = y;
                        }

                        localMaxY = y;
                    }
                }
            }

            if (localMaxX >= 0)
            {
                lock (gate)
                {
                    minX = Math.Min(minX, localMinX);
                    minY = Math.Min(minY, localMinY);
                    maxX = Math.Max(maxX, localMaxX);
                    maxY = Math.Max(maxY, localMaxY);
                }
            }
        });

        if (maxX < 0)
        {
            return full;
        }

        return new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    /// <summary>
    /// Source-over compositing of <paramref name="source"/> onto <paramref name="background"/> using
    /// straight (non-premultiplied) alpha. With an opaque background this is
    /// <c>src * a + bg * (1 - a)</c> per channel with alpha 255.
    /// </summary>
    public static Rgba32 SourceOver(Rgba32 source, Rgba32 background)
    {
        if (source.A == byte.MaxValue || background.A == 0)
        {
            return source;
        }

        float sourceAlpha = source.A / 255f;
        float backgroundWeight = (background.A / 255f) * (1f - sourceAlpha);
        float outAlpha = sourceAlpha + backgroundWeight;
        if (outAlpha <= 0f)
        {
            return Rgba32.Transparent;
        }

        Vector4 blended = ((new Vector4(source.R, source.G, source.B, 0f) * sourceAlpha)
            + (new Vector4(background.R, background.G, background.B, 0f) * backgroundWeight)) / outAlpha;
        return ToRgba32(new Vector4(blended.X, blended.Y, blended.Z, outAlpha * 255f));
    }

    public static void DrawImage<TPixel>(ImageFrame<TPixel> destination, Image source, Point location, float opacity)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        int startX = Math.Max(0, location.X);
        int startY = Math.Max(0, location.Y);
        int endX = Math.Min(destination.Width, location.X + source.Width);
        int endY = Math.Min(destination.Height, location.Y + source.Height);

        for (int y = startY; y < endY; y++)
        {
            Span<TPixel> destRow = destination.GetRowSpan(y);
            for (int x = startX; x < endX; x++)
            {
                Rgba32 src = source.GetPixelRgba32(x - location.X, y - location.Y);
                float alpha = src.A / 255f * opacity;
                if (alpha <= 0f)
                {
                    continue;
                }

                Rgba32 dst = destRow[x].ToRgba32();
                float inverse = 1f - alpha;
                destRow[x] = TPixel.FromRgba32(new Rgba32(
                    (byte)Math.Clamp((int)((src.R * alpha) + (dst.R * inverse) + 0.5f), 0, 255),
                    (byte)Math.Clamp((int)((src.G * alpha) + (dst.G * inverse) + 0.5f), 0, 255),
                    (byte)Math.Clamp((int)((src.B * alpha) + (dst.B * inverse) + 0.5f), 0, 255),
                    (byte)Math.Clamp((int)((alpha * 255f) + (dst.A * inverse) + 0.5f), 0, 255)));
            }
        }
    }
}
