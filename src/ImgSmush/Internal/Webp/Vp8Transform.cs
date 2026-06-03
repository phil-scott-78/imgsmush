// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room VP8 lossy encoder written from RFC 6386. The
// INVERSE transforms are transcribed verbatim from RFC 6386 §14.3 (they define how
// the decoder reconstructs pixels, so the encoder must reconstruct identically). The
// matching FORWARD transforms are the encoder's own choice - any forward that
// reconstructs well through dequant + the spec inverse is valid. libwebp / dwebp /
// ImageSharp are black-box oracles only. See LICENSE.

namespace ImgSmush.Internal.Webp;

/// <summary>
/// The VP8 4x4 integer transforms (RFC 6386 §14): the DCT used for luma/chroma
/// residual blocks and the Walsh-Hadamard transform (WHT) used for the 16 luma DC
/// coefficients (the "Y2" block). Blocks are 16-element row-major spans (stride 4).
/// </summary>
internal static class Vp8Transform
{
    // RFC 6386 §14.3 inverse-DCT constants.
    private const int CosPi8SqrtMinus1 = 20091;
    private const int SinPi8Sqrt2 = 35468;

    /// <summary>Forward 4x4 DCT of a residual block (rows then columns).</summary>
    /// <param name="input">16 residual samples, row-major.</param>
    /// <param name="output">16 DCT coefficients, row-major.</param>
    internal static void ForwardDct(ReadOnlySpan<int> input, Span<int> output)
    {
        Span<int> tmp = stackalloc int[16];

        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int a1 = (input[o + 0] + input[o + 3]) * 8;
            int b1 = (input[o + 1] + input[o + 2]) * 8;
            int c1 = (input[o + 1] - input[o + 2]) * 8;
            int d1 = (input[o + 0] - input[o + 3]) * 8;
            tmp[o + 0] = a1 + b1;
            tmp[o + 2] = a1 - b1;
            tmp[o + 1] = ((c1 * 2217) + (d1 * 5352) + 14500) >> 12;
            tmp[o + 3] = ((d1 * 2217) - (c1 * 5352) + 7500) >> 12;
        }

        for (int i = 0; i < 4; i++)
        {
            int a1 = tmp[i + 0] + tmp[i + 12];
            int b1 = tmp[i + 4] + tmp[i + 8];
            int c1 = tmp[i + 4] - tmp[i + 8];
            int d1 = tmp[i + 0] - tmp[i + 12];
            output[i + 0] = (a1 + b1 + 7) >> 4;
            output[i + 8] = (a1 - b1 + 7) >> 4;
            output[i + 4] = (((c1 * 2217) + (d1 * 5352) + 12000) >> 16) + (d1 != 0 ? 1 : 0);
            output[i + 12] = ((d1 * 2217) - (c1 * 5352) + 51000) >> 16;
        }
    }

    /// <summary>Inverse 4x4 DCT (RFC 6386 §14.3), columns then rows. Decoder-exact.</summary>
    /// <param name="input">16 DCT coefficients, row-major.</param>
    /// <param name="output">16 reconstructed residual samples, row-major.</param>
    internal static void InverseDct(ReadOnlySpan<int> input, Span<int> output)
    {
        Span<int> tmp = stackalloc int[16];

        for (int i = 0; i < 4; i++)
        {
            int ip0 = input[i + 0];
            int ip4 = input[i + 4];
            int ip8 = input[i + 8];
            int ip12 = input[i + 12];

            int a1 = ip0 + ip8;
            int b1 = ip0 - ip8;

            int t1 = (ip4 * SinPi8Sqrt2) >> 16;
            int t2 = ip12 + ((ip12 * CosPi8SqrtMinus1) >> 16);
            int c1 = t1 - t2;

            t1 = ip4 + ((ip4 * CosPi8SqrtMinus1) >> 16);
            t2 = (ip12 * SinPi8Sqrt2) >> 16;
            int d1 = t1 + t2;

            tmp[i + 0] = a1 + d1;
            tmp[i + 12] = a1 - d1;
            tmp[i + 4] = b1 + c1;
            tmp[i + 8] = b1 - c1;
        }

        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int ip0 = tmp[o + 0];
            int ip1 = tmp[o + 1];
            int ip2 = tmp[o + 2];
            int ip3 = tmp[o + 3];

            int a1 = ip0 + ip2;
            int b1 = ip0 - ip2;

            int t1 = (ip1 * SinPi8Sqrt2) >> 16;
            int t2 = ip3 + ((ip3 * CosPi8SqrtMinus1) >> 16);
            int c1 = t1 - t2;

            t1 = ip1 + ((ip1 * CosPi8SqrtMinus1) >> 16);
            t2 = (ip3 * SinPi8Sqrt2) >> 16;
            int d1 = t1 + t2;

            output[o + 0] = (a1 + d1 + 4) >> 3;
            output[o + 3] = (a1 - d1 + 4) >> 3;
            output[o + 1] = (b1 + c1 + 4) >> 3;
            output[o + 2] = (b1 - c1 + 4) >> 3;
        }
    }

    /// <summary>Forward 4x4 Walsh-Hadamard transform of the luma DC coefficients (the Y2 block).</summary>
    /// <param name="input">16 luma DC values, row-major.</param>
    /// <param name="output">16 WHT coefficients, row-major.</param>
    internal static void ForwardWht(ReadOnlySpan<int> input, Span<int> output)
    {
        Span<int> tmp = stackalloc int[16];

        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int a1 = (input[o + 0] + input[o + 2]) * 4;
            int d1 = (input[o + 1] + input[o + 3]) * 4;
            int c1 = (input[o + 1] - input[o + 3]) * 4;
            int b1 = (input[o + 0] - input[o + 2]) * 4;
            tmp[o + 0] = a1 + d1 + (a1 != 0 ? 1 : 0);
            tmp[o + 1] = b1 + c1;
            tmp[o + 2] = b1 - c1;
            tmp[o + 3] = a1 - d1;
        }

        for (int i = 0; i < 4; i++)
        {
            int a1 = tmp[i + 0] + tmp[i + 8];
            int b1 = tmp[i + 4] + tmp[i + 12];
            int c1 = tmp[i + 4] - tmp[i + 12];
            int d1 = tmp[i + 0] - tmp[i + 8];
            int a2 = a1 + b1;
            int b2 = d1 + c1;
            int c2 = d1 - c1;
            int d2 = a1 - b1;
            output[i + 0] = (a2 + 3) >> 3;
            output[i + 4] = (b2 + 3) >> 3;
            output[i + 8] = (c2 + 3) >> 3;
            output[i + 12] = (d2 + 3) >> 3;
        }
    }

    /// <summary>Inverse 4x4 Walsh-Hadamard transform (RFC 6386 §14.3). Decoder-exact.</summary>
    /// <param name="input">16 WHT coefficients, row-major.</param>
    /// <param name="output">16 reconstructed luma DC values, row-major.</param>
    internal static void InverseWht(ReadOnlySpan<int> input, Span<int> output)
    {
        Span<int> tmp = stackalloc int[16];

        for (int i = 0; i < 4; i++)
        {
            int a1 = input[i + 0] + input[i + 12];
            int b1 = input[i + 4] + input[i + 8];
            int c1 = input[i + 4] - input[i + 8];
            int d1 = input[i + 0] - input[i + 12];
            tmp[i + 0] = a1 + b1;
            tmp[i + 4] = c1 + d1;
            tmp[i + 8] = a1 - b1;
            tmp[i + 12] = d1 - c1;
        }

        for (int i = 0; i < 4; i++)
        {
            int o = i * 4;
            int a1 = tmp[o + 0] + tmp[o + 3];
            int b1 = tmp[o + 1] + tmp[o + 2];
            int c1 = tmp[o + 1] - tmp[o + 2];
            int d1 = tmp[o + 0] - tmp[o + 3];
            int a2 = a1 + b1;
            int b2 = c1 + d1;
            int c2 = a1 - b1;
            int d2 = d1 - c1;
            output[o + 0] = (a2 + 3) >> 3;
            output[o + 1] = (b2 + 3) >> 3;
            output[o + 2] = (c2 + 3) >> 3;
            output[o + 3] = (d2 + 3) >> 3;
        }
    }
}
