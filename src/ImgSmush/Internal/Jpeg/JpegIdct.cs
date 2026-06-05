// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Jpeg;

/// <summary>
/// The JPEG dequantization order (zigzag) and the 8x8 inverse DCT (ITU-T T.81 §A.3.3).
/// </summary>
/// <remarks>
/// VP8 ships only a 4x4 integer transform, so JPEG's 8x8 inverse DCT is implemented fresh.
/// The standard fixes the <em>forward</em> DCT but only constrains the inverse to an accuracy
/// tolerance (T.83), so decoders legitimately differ by a unit or two; this uses a separable
/// floating-point IDCT (a precomputed cosine basis applied to rows then columns) for accuracy,
/// then the §A.3.1 level shift (+128) and a clamp to <c>[0,255]</c>.
/// </remarks>
internal static class JpegIdct
{
    /// <summary>Maps a zigzag coefficient position to its natural (row-major) 8x8 index.</summary>
    internal static readonly int[] ZigZag =
    {
        0, 1, 8, 16, 9, 2, 3, 10,
        17, 24, 32, 25, 18, 11, 4, 5,
        12, 19, 26, 33, 40, 48, 41, 34,
        27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36,
        29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46,
        53, 60, 61, 54, 47, 55, 62, 63,
    };

    // Basis[x*8 + u] = C(u) * cos((2x+1)*u*pi/16), C(0) = 1/sqrt(2) else 1. One pass per
    // dimension; the overall 1/4 normalisation (T.81 eq. A.3.3) is applied after both passes.
    private static readonly float[] Basis = BuildBasis();

    private static float[] BuildBasis()
    {
        var b = new float[64];
        for (var x = 0; x < 8; x++)
        {
            for (var u = 0; u < 8; u++)
            {
                var cu = u == 0 ? Math.Sqrt(0.5) : 1.0;
                b[(x * 8) + u] = (float)(cu * Math.Cos((((2 * x) + 1) * u * Math.PI) / 16.0));
            }
        }

        return b;
    }

    /// <summary>
    /// Inverse-transforms one block of 64 dequantized coefficients (natural order) and writes
    /// the reconstructed 8x8 samples into <paramref name="plane"/> at <paramref name="offset"/>,
    /// row pitch <paramref name="stride"/>.
    /// </summary>
    internal static void Inverse(ReadOnlySpan<int> coef, byte[] plane, int offset, int stride)
    {
        // DC-only blocks (a flat 8x8) are common; fill directly and skip the transform.
        var acAllZero = true;
        for (var i = 1; i < 64; i++)
        {
            if (coef[i] != 0)
            {
                acAllZero = false;
                break;
            }
        }

        if (acAllZero)
        {
            var dc = Clamp((int)MathF.Round(0.125f * coef[0]) + 128);
            for (var y = 0; y < 8; y++)
            {
                var row = offset + (y * stride);
                for (var x = 0; x < 8; x++)
                {
                    plane[row + x] = dc;
                }
            }

            return;
        }

        Span<float> tmp = stackalloc float[64];

        // Pass 1: 1-D inverse DCT along each row (the horizontal frequencies u).
        for (var v = 0; v < 8; v++)
        {
            var row = v * 8;
            for (var x = 0; x < 8; x++)
            {
                var s = 0f;
                for (var u = 0; u < 8; u++)
                {
                    s += Basis[(x * 8) + u] * coef[row + u];
                }

                tmp[row + x] = s;
            }
        }

        // Pass 2: 1-D inverse DCT down each column (the vertical frequencies v), normalise, emit.
        for (var x = 0; x < 8; x++)
        {
            for (var y = 0; y < 8; y++)
            {
                var s = 0f;
                for (var v = 0; v < 8; v++)
                {
                    s += Basis[(y * 8) + v] * tmp[(v * 8) + x];
                }

                plane[offset + (y * stride) + x] = Clamp((int)MathF.Round(0.25f * s) + 128);
            }
        }
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
