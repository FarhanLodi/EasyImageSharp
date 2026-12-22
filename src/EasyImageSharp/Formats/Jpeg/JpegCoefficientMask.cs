using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace EasyImageSharp.Formats.Jpeg;

/// <summary>
/// Finds the nonzero coefficients of a block. Most of the 63 AC coefficients of a typical block are zero, so walking
/// the set bits of a mask is several times faster than testing every coefficient.
/// </summary>
internal static class JpegCoefficientMask
{
    /// <summary>Returns a mask whose bit <c>k</c> is set when coefficient <c>k</c> of the 64 at <paramref name="block"/> is nonzero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong NonZero(ref short block)
    {
        if (!SimdConfig.Vector128Enabled)
        {
            return NonZeroScalar(ref block);
        }

        return ~(Zeros(ref block, 0) | ((ulong)Zeros(ref block, 16) << 16)
            | ((ulong)Zeros(ref block, 32) << 32) | ((ulong)Zeros(ref block, 48) << 48));
    }

    private static ulong NonZeroScalar(ref short block)
    {
        ulong mask = 0;
        for (int k = 0; k < 64; k++)
        {
            if (Unsafe.Add(ref block, k) != 0)
            {
                mask |= 1UL << k;
            }
        }

        return mask;
    }

    /// <summary>One bit per coefficient, set where it is zero, for the 16 coefficients from <paramref name="offset"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Zeros(ref short block, nuint offset)
    {
        Vector128<short> low = Vector128.Equals(Vector128.LoadUnsafe(ref block, offset), Vector128<short>.Zero);
        Vector128<short> high = Vector128.Equals(Vector128.LoadUnsafe(ref block, offset + 8), Vector128<short>.Zero);
        Vector128<sbyte> packed = Sse2.IsSupported ? Sse2.PackSignedSaturate(low, high) : Vector128.Narrow(low, high);
        return packed.ExtractMostSignificantBits();
    }
}
