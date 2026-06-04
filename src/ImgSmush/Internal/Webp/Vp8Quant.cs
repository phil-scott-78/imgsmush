// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Webp;

/// <summary>
/// VP8 quantization (RFC 6386 §14.1). A base quantizer index in <c>[0, 127]</c>
/// selects per-block-type DC/AC step sizes; the dequantized coefficient is simply
/// <c>quantizedLevel * step</c>, exactly as the decoder reconstructs it.
/// </summary>
internal readonly struct Vp8Quant
{
    private static readonly int[] DcQLookup =
    {
        4, 5, 6, 7, 8, 9, 10, 10, 11, 12, 13, 14, 15, 16, 17, 17,
        18, 19, 20, 20, 21, 21, 22, 22, 23, 23, 24, 25, 25, 26, 27, 28,
        29, 30, 31, 32, 33, 34, 35, 36, 37, 37, 38, 39, 40, 41, 42, 43,
        44, 45, 46, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58,
        59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74,
        75, 76, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89,
        91, 93, 95, 96, 98, 100, 101, 102, 104, 106, 108, 110, 112, 114, 116, 118,
        122, 124, 126, 128, 130, 132, 134, 136, 138, 140, 143, 145, 148, 151, 154, 157,
    };

    private static readonly int[] AcQLookup =
    {
        4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19,
        20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35,
        36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51,
        52, 53, 54, 55, 56, 57, 58, 60, 62, 64, 66, 68, 70, 72, 74, 76,
        78, 80, 82, 84, 86, 88, 90, 92, 94, 96, 98, 100, 102, 104, 106, 108,
        110, 112, 114, 116, 119, 122, 125, 128, 131, 134, 137, 140, 143, 146, 149, 152,
        155, 158, 161, 164, 167, 170, 173, 177, 181, 185, 189, 193, 197, 201, 205, 209,
        213, 217, 221, 225, 229, 234, 239, 245, 249, 254, 259, 264, 269, 274, 279, 284,
    };

    private Vp8Quant(int y1Dc, int y1Ac, int y2Dc, int y2Ac, int uvDc, int uvAc)
    {
        Y1Dc = y1Dc;
        Y1Ac = y1Ac;
        Y2Dc = y2Dc;
        Y2Ac = y2Ac;
        UvDc = uvDc;
        UvAc = uvAc;
    }

    /// <summary>Luma DC step.</summary>
    internal int Y1Dc { get; }

    /// <summary>Luma AC step.</summary>
    internal int Y1Ac { get; }

    /// <summary>Y2 (luma-DC WHT) DC step.</summary>
    internal int Y2Dc { get; }

    /// <summary>Y2 (luma-DC WHT) AC step.</summary>
    internal int Y2Ac { get; }

    /// <summary>Chroma DC step.</summary>
    internal int UvDc { get; }

    /// <summary>Chroma AC step.</summary>
    internal int UvAc { get; }

    /// <summary>
    /// Builds the six quantization step sizes for a base quantizer index (RFC §14.1),
    /// with all per-type deltas zero (single segment, v1).
    /// </summary>
    /// <param name="baseQIndex">Base quantizer index, clamped to [0, 127].</param>
    /// <returns>The per-block-type quantization steps.</returns>
    internal static Vp8Quant ForBaseIndex(int baseQIndex)
    {
        var q = Math.Clamp(baseQIndex, 0, 127);

        var y1Dc = DcQLookup[q];
        var y1Ac = AcQLookup[q];
        var y2Dc = DcQLookup[q] * 2;
        var y2Ac = AcQLookup[q] * 155 / 100;
        if (y2Ac < 8)
        {
            y2Ac = 8;
        }

        var uvDc = DcQLookup[q];
        if (uvDc > 132)
        {
            uvDc = 132;
        }

        var uvAc = AcQLookup[q];
        return new Vp8Quant(y1Dc, y1Ac, y2Dc, y2Ac, uvDc, uvAc);
    }

    /// <summary>
    /// Builds the six quantization steps for a general frame (RFC §14.1): a per-segment base
    /// index plus the five signed per-type deltas from the frame header. Each per-type index is
    /// clamped to [0, 127] before the lookup. <see cref="ForBaseIndex"/> is the all-zero-delta case.
    /// </summary>
    internal static Vp8Quant FromHeader(
        int baseIndex, int yDcDelta, int y2DcDelta, int y2AcDelta, int uvDcDelta, int uvAcDelta)
    {
        static int Clamp(int i) => Math.Clamp(i, 0, 127);

        var y1Dc = DcQLookup[Clamp(baseIndex + yDcDelta)];
        var y1Ac = AcQLookup[Clamp(baseIndex)];
        var y2Dc = DcQLookup[Clamp(baseIndex + y2DcDelta)] * 2;
        var y2Ac = AcQLookup[Clamp(baseIndex + y2AcDelta)] * 155 / 100;
        if (y2Ac < 8)
        {
            y2Ac = 8;
        }

        var uvDc = DcQLookup[Clamp(baseIndex + uvDcDelta)];
        if (uvDc > 132)
        {
            uvDc = 132;
        }

        var uvAc = AcQLookup[Clamp(baseIndex + uvAcDelta)];
        return new Vp8Quant(y1Dc, y1Ac, y2Dc, y2Ac, uvDc, uvAc);
    }

    /// <summary>
    /// Quantizes a coefficient to a signed level using round-to-nearest. The encoder
    /// is free to choose the rounding/bias; the decoder only multiplies back by
    /// <paramref name="step"/>.
    /// </summary>
    /// <param name="coefficient">The transform coefficient.</param>
    /// <param name="step">The quantization step size.</param>
    /// <returns>The quantized level.</returns>
    internal static int Quantize(int coefficient, int step)
    {
        if (coefficient >= 0)
        {
            return (coefficient + (step / 2)) / step;
        }

        return -((-coefficient + (step / 2)) / step);
    }

    /// <summary>Dequantizes a level back to a coefficient: <c>level * step</c> (decoder-exact).</summary>
    /// <param name="level">The quantized level.</param>
    /// <param name="step">The quantization step size.</param>
    /// <returns>The reconstructed coefficient.</returns>
    internal static int Dequantize(int level, int step) => level * step;
}