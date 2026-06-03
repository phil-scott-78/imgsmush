// SPDX-License-Identifier: MIT
// Part of ImgSmush - clean-room WebP encoder. The alpha plane of a lossy+alpha WebP
// is carried in a separate ALPH chunk, losslessly: the 8-bit alpha travels in the
// green channel of a VP8L image (WebP Container Spec, "Alpha"). libwebp / dwebp /
// ImageSharp are black-box oracles only. See LICENSE.

namespace ImgSmush.Internal.Webp;

/// <summary>
/// Builds the <c>ALPH</c> chunk payload for a lossy+alpha WebP. v1 uses lossless VP8L
/// compression (method byte C=1) with no spatial filter (F=0) or preprocessing (P=0);
/// the alpha samples are placed in the green channel of an otherwise-zero VP8L image.
/// </summary>
internal static class AlphaEncoder
{
    // ALPH method byte (WebP Container Spec): Rsv(2) | Preprocessing(2) | Filter(2) | Compression(2).
    private const byte MethodLosslessNoFilter = 0x01; // P=0, F=0, C=1 (VP8L)

    /// <summary>Returns true when every pixel is fully opaque (no ALPH chunk needed).</summary>
    /// <param name="rgba">Tightly-packed R,G,B,A bytes.</param>
    /// <param name="width">Image width.</param>
    /// <param name="height">Image height.</param>
    /// <returns>True if all alpha bytes are 255.</returns>
    internal static bool IsOpaque(ReadOnlySpan<byte> rgba, int width, int height)
    {
        long pixels = (long)width * height;
        for (long i = 0; i < pixels; i++)
        {
            if (rgba[(int)(i * 4) + 3] != 255)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Builds the full <c>ALPH</c> chunk payload (method byte + VP8L bitstream) from
    /// the alpha channel of an RGBA image.
    /// </summary>
    /// <param name="rgba">Tightly-packed R,G,B,A bytes, row-major, width*height*4 long.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>The ALPH chunk payload.</returns>
    internal static byte[] EncodeFromRgba(ReadOnlySpan<byte> rgba, int width, int height)
    {
        long pixels = (long)width * height;

        // A VP8L image carrying alpha in green (R = B = 0, A = 255 so alpha_is_used = 0).
        var greenImage = new byte[pixels * 4];
        for (long i = 0; i < pixels; i++)
        {
            int o = (int)(i * 4);
            greenImage[o + 1] = rgba[o + 3]; // green = alpha
            greenImage[o + 3] = 255;
        }

        byte[] vp8l = Vp8lEncoder.EncodeAlphaPlane(greenImage, width, height);

        var payload = new byte[vp8l.Length + 1];
        payload[0] = MethodLosslessNoFilter;
        Array.Copy(vp8l, 0, payload, 1, vp8l.Length);
        return payload;
    }
}
