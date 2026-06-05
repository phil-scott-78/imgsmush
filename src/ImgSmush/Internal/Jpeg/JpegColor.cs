// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace ImgSmush.Internal.Jpeg;

/// <summary>
/// JFIF <em>full-range</em> YCbCr to RGB conversion (the inverse of the JFIF colour
/// transform). Unlike VP8's studio-swing BT.601, JFIF luma and chroma use the full
/// <c>[0,255]</c> range, so these are the standard JFIF / libjpeg Q16 coefficients, not
/// the VP8 ones. A per-output-row conversion is vectorised eight pixels at a time
/// (<see cref="Vector256{T}"/>) using exactly the same fixed-point ops as the scalar path,
/// so the two agree bit-for-bit.
/// </summary>
internal static class JpegColor
{
    // libjpeg jdcolor.c Q16 coefficients (SCALEBITS = 16, ONE_HALF = 1 << 15):
    //   R = Y + 1.40200*(Cr-128)
    //   G = Y - 0.34414*(Cb-128) - 0.71414*(Cr-128)
    //   B = Y + 1.77200*(Cb-128)
    private const int CrR = 91881;   // FIX(1.40200)
    private const int CbB = 116130;  // FIX(1.77200)
    private const int CrG = -46802;  // -FIX(0.71414)
    private const int CbG = -22554;  // -FIX(0.34414)
    private const int Half = 1 << 15;

    /// <summary>Converts one full-range YCbCr triple to RGB.</summary>
    internal static (byte R, byte G, byte B) ToRgb(int y, int cb, int cr)
    {
        cb -= 128;
        cr -= 128;
        var r = y + (((CrR * cr) + Half) >> 16);
        var g = y + (((CbG * cb) + (CrG * cr) + Half) >> 16);
        var b = y + (((CbB * cb) + Half) >> 16);
        return (Clamp(r), Clamp(g), Clamp(b));
    }

    /// <summary>
    /// Converts a whole row of upsampled YCbCr samples to opaque RGBA, returning the first
    /// pixel the (optional) vector path did not cover so the caller finishes the tail.
    /// </summary>
    internal static int ConvertRow(byte[] rgba, int rgbaOffset, int[] yRow, int[] cbRow, int[] crRow, int width)
    {
        var x = 0;
        if (Vector256.IsHardwareAccelerated && width >= Vector256<int>.Count)
        {
            x = ConvertRowSimd(rgba, rgbaOffset, yRow, cbRow, crRow, width);
        }

        for (; x < width; x++)
        {
            var (r, g, b) = ToRgb(yRow[x], cbRow[x], crRow[x]);
            var o = rgbaOffset + (x * 4);
            rgba[o] = r;
            rgba[o + 1] = g;
            rgba[o + 2] = b;
            rgba[o + 3] = 255;
        }

        return x;
    }

    private static readonly Vector256<int> VCrR = Vector256.Create(CrR);
    private static readonly Vector256<int> VCbB = Vector256.Create(CbB);
    private static readonly Vector256<int> VCrG = Vector256.Create(CrG);
    private static readonly Vector256<int> VCbG = Vector256.Create(CbG);
    private static readonly Vector256<int> VHalf = Vector256.Create(Half);
    private static readonly Vector256<int> V128 = Vector256.Create(128);
    private static readonly Vector256<int> VMax = Vector256.Create(255);
    private static readonly Vector256<int> VOpaque = Vector256.Create(unchecked((int)0xFF000000));

    private static int ConvertRowSimd(byte[] rgba, int rgbaOffset, int[] yRow, int[] cbRow, int[] crRow, int width)
    {
        const int w = 8; // Vector256<int>.Count
        var x = 0;
        for (; x + w <= width; x += w)
        {
            var y = Vector256.LoadUnsafe(ref yRow[x]);
            var cb = Vector256.LoadUnsafe(ref cbRow[x]) - V128;
            var cr = Vector256.LoadUnsafe(ref crRow[x]) - V128;

            var r = y + (((cr * VCrR) + VHalf) >> 16);
            var g = y + (((cb * VCbG) + (cr * VCrG) + VHalf) >> 16);
            var b = y + (((cb * VCbB) + VHalf) >> 16);

            r = Vector256.Min(Vector256.Max(r, Vector256<int>.Zero), VMax);
            g = Vector256.Min(Vector256.Max(g, Vector256<int>.Zero), VMax);
            b = Vector256.Min(Vector256.Max(b, Vector256<int>.Zero), VMax);

            var packed = r | (g << 8) | (b << 16) | VOpaque;
            packed.AsByte().StoreUnsafe(ref rgba[rgbaOffset + (x * 4)]);
        }

        return x;
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
