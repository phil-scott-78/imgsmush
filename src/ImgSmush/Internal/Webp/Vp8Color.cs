// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room VP8 lossy encoder. The RGB<->YUV conversion is the
// BT.601 limited-range transform; the integer coefficients are libwebp's well-known
// Q16/Q6 approximation of BT.601 (used so our YUV decodes back consistently in any
// conforming decoder). BT.601 is the authority; libwebp only fixes the rounding.
// libwebp / dwebp / ImageSharp are black-box oracles only. See LICENSE.

namespace ImgSmush.Internal.Webp;

/// <summary>
/// A VP8 planar YCbCr 4:2:0 image: a full-resolution luma plane plus half-resolution
/// chroma planes, padded out to whole 16x16 macroblocks by edge replication so partial
/// macroblocks at the right/bottom edges are always complete. The visible
/// <see cref="Width"/>/<see cref="Height"/> are what the decoder crops to.
/// </summary>
internal sealed class Vp8YuvImage
{
    internal Vp8YuvImage(int width, int height)
    {
        Width = width;
        Height = height;
        MbWidth = (width + 15) / 16;
        MbHeight = (height + 15) / 16;
        PaddedWidth = MbWidth * 16;
        PaddedHeight = MbHeight * 16;
        ChromaWidth = PaddedWidth / 2;
        ChromaHeight = PaddedHeight / 2;
        Y = new byte[PaddedWidth * PaddedHeight];
        U = new byte[ChromaWidth * ChromaHeight];
        V = new byte[ChromaWidth * ChromaHeight];
    }

    /// <summary>Visible image width in pixels.</summary>
    internal int Width { get; }

    /// <summary>Visible image height in pixels.</summary>
    internal int Height { get; }

    /// <summary>Macroblock columns (luma width / 16).</summary>
    internal int MbWidth { get; }

    /// <summary>Macroblock rows (luma height / 16).</summary>
    internal int MbHeight { get; }

    /// <summary>Luma plane width, a multiple of 16.</summary>
    internal int PaddedWidth { get; }

    /// <summary>Luma plane height, a multiple of 16.</summary>
    internal int PaddedHeight { get; }

    /// <summary>Chroma plane width (= <see cref="PaddedWidth"/> / 2).</summary>
    internal int ChromaWidth { get; }

    /// <summary>Chroma plane height (= <see cref="PaddedHeight"/> / 2).</summary>
    internal int ChromaHeight { get; }

    /// <summary>Luma plane, <see cref="PaddedWidth"/> x <see cref="PaddedHeight"/>.</summary>
    internal byte[] Y { get; }

    /// <summary>Cb (U) plane, <see cref="ChromaWidth"/> x <see cref="ChromaHeight"/>.</summary>
    internal byte[] U { get; }

    /// <summary>Cr (V) plane, <see cref="ChromaWidth"/> x <see cref="ChromaHeight"/>.</summary>
    internal byte[] V { get; }
}

/// <summary>
/// RGB &lt;-&gt; YCbCr 4:2:0 conversion for the VP8 lossy path (BT.601 limited range).
/// </summary>
internal static class Vp8Color
{
    private const int YuvFix = 16;             // RGB->YUV fixed-point bits
    private const int YuvHalf = 1 << (YuvFix - 1);
    private const int YuvFix2 = 6;             // YUV->RGB fixed-point bits

    /// <summary>Converts a tightly-packed RGBA image to a padded YCbCr 4:2:0 image.</summary>
    /// <param name="rgba">Tightly-packed R,G,B,A bytes, row-major, width*height*4 long.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>The planar YCbCr image.</returns>
    internal static Vp8YuvImage FromRgba(ReadOnlySpan<byte> rgba, int width, int height)
    {
        var image = new Vp8YuvImage(width, height);
        int pw = image.PaddedWidth;
        int ph = image.PaddedHeight;

        // Luma: per pixel, edge-replicated into the padded region.
        for (int py = 0; py < ph; py++)
        {
            int sy = py < height ? py : height - 1;
            int rowBase = py * pw;
            for (int px = 0; px < pw; px++)
            {
                int sx = px < width ? px : width - 1;
                int o = ((sy * width) + sx) * 4;
                image.Y[rowBase + px] = (byte)RgbToY(rgba[o], rgba[o + 1], rgba[o + 2]);
            }
        }

        // Chroma: one sample per 2x2 luma block, from the (edge-replicated) RGB.
        int cw = image.ChromaWidth;
        int ch = image.ChromaHeight;
        for (int cy = 0; cy < ch; cy++)
        {
            for (int cx = 0; cx < cw; cx++)
            {
                int sumR = 0;
                int sumG = 0;
                int sumB = 0;
                for (int dy = 0; dy < 2; dy++)
                {
                    int py = (cy * 2) + dy;
                    int sy = py < height ? py : height - 1;
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int px = (cx * 2) + dx;
                        int sx = px < width ? px : width - 1;
                        int o = ((sy * width) + sx) * 4;
                        sumR += rgba[o];
                        sumG += rgba[o + 1];
                        sumB += rgba[o + 2];
                    }
                }

                int ci = (cy * cw) + cx;
                image.U[ci] = (byte)RgbSumToU(sumR, sumG, sumB);
                image.V[ci] = (byte)RgbSumToV(sumR, sumG, sumB);
            }
        }

        return image;
    }

    /// <summary>BT.601 luma of one RGB pixel (libwebp Q16 coefficients).</summary>
    internal static int RgbToY(int r, int g, int b)
    {
        int luma = (16839 * r) + (33059 * g) + (6420 * b);
        return (luma + YuvHalf + (16 << YuvFix)) >> YuvFix;
    }

    /// <summary>BT.601 Cb from the RGB sum of a 2x2 block.</summary>
    internal static int RgbSumToU(int sumR, int sumG, int sumB)
    {
        int u = (-9719 * sumR) - (19081 * sumG) + (28800 * sumB);
        return ClipUv(u);
    }

    /// <summary>BT.601 Cr from the RGB sum of a 2x2 block.</summary>
    internal static int RgbSumToV(int sumR, int sumG, int sumB)
    {
        int v = (28800 * sumR) - (24116 * sumG) - (4684 * sumB);
        return ClipUv(v);
    }

    /// <summary>Inverse BT.601 YCbCr-&gt;RGB of one pixel (libwebp Q6 coefficients).</summary>
    /// <param name="y">Luma.</param>
    /// <param name="u">Cb.</param>
    /// <param name="v">Cr.</param>
    /// <returns>The packed (R, G, B) bytes.</returns>
    internal static (byte R, byte G, byte B) YuvToRgb(int y, int u, int v)
    {
        int y1 = MultHi(y, 19077);
        int r = y1 + MultHi(v, 26149) - 14234;
        int g = y1 - MultHi(u, 6419) - MultHi(v, 13320) + 8708;
        int b = y1 + MultHi(u, 33050) - 17685;
        return ((byte)Clip8(r), (byte)Clip8(g), (byte)Clip8(b));
    }

    private static int MultHi(int v, int coeff) => (v * coeff) >> 8;

    private static int Clip8(int v)
    {
        int shifted = v >> YuvFix2;
        return shifted < 0 ? 0 : shifted > 255 ? 255 : shifted;
    }

    private static int ClipUv(int uv)
    {
        // Average over the 2x2 block (>>2) folded into the fixed-point shift (>>16).
        int result = (uv + (YuvHalf << 2) + (128 << (YuvFix + 2))) >> (YuvFix + 2);
        return result < 0 ? 0 : result > 255 ? 255 : result;
    }
}
