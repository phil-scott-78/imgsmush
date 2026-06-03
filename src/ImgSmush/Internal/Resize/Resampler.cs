// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Numerics;

namespace ImgSmush.Internal.Resize;

/// <summary>
/// Separable, downscale-only image resampler. All blending happens in LINEAR LIGHT
/// with PREMULTIPLIED ALPHA: the source is decoded sRGB-&gt;linear once into a
/// premultiplied float "master", each target is produced by a horizontal then a
/// vertical 1-D pass over that master, and the result is clamped, un-premultiplied,
/// and re-encoded to sRGB bytes.
/// </summary>
/// <remarks>
/// <para>
/// Premultiplying in linear space stops the (possibly garbage) RGB of transparent
/// texels from bleeding across alpha edges. Clamping the premultiplied RGB to
/// <c>[0, alpha]</c> BEFORE un-premultiplying tames the negative/over-range ringing
/// of cubic/Lanczos filters (an un-clamped negative would make
/// <see cref="SrgbLinearLut.EncodeToByte"/> see a clamped-to-zero value, but an
/// over-range positive could otherwise exceed 1 after the divide).
/// </para>
/// <para>
/// Both passes are parallelized over OUTPUT ROWS (each writes a disjoint, contiguous
/// output row), matching the row-parallel pattern used elsewhere in the engine and
/// avoiding the false-sharing of a column-parallel vertical pass.
/// </para>
/// </remarks>
internal static class Resampler
{
    /// <summary>
    /// Total output pixels at or below which a pass runs sequentially (avoids
    /// thread-pool overhead on small images). Results are identical either way.
    /// </summary>
    private const int ParallelPixelThreshold = 4096;

    /// <summary>
    /// A source image decoded once into premultiplied linear-light float RGBA,
    /// row-major, 4 floats per pixel. Reused to derive many downscaled targets
    /// without re-decoding the original.
    /// </summary>
    internal readonly struct LinearMaster
    {
        public LinearMaster(float[] data, int width, int height)
        {
            Data = data;
            Width = width;
            Height = height;
        }

        /// <summary>Premultiplied linear RGBA, length <c>Width*Height*4</c>.</summary>
        public float[] Data { get; }

        public int Width { get; }

        public int Height { get; }
    }

    /// <summary>
    /// Decodes a tightly-packed RGBA8 image to a premultiplied linear-light master.
    /// </summary>
    public static LinearMaster DecodeMaster(ReadOnlySpan<byte> rgba, int width, int height)
    {
        var pixelCount = width * height;
        var data = new float[pixelCount * 4];
        ReadOnlySpan<float> decode = SrgbLinearLut.Decode;

        for (var p = 0; p < pixelCount; p++)
        {
            var o = p * 4;
            var a = rgba[o + 3] / 255f;
            data[o] = decode[rgba[o]] * a;
            data[o + 1] = decode[rgba[o + 1]] * a;
            data[o + 2] = decode[rgba[o + 2]] * a;
            data[o + 3] = a;
        }

        return new LinearMaster(data, width, height);
    }

    /// <summary>
    /// Resamples a master to <paramref name="dw"/> x <paramref name="dh"/> (must be
    /// &lt;= the master dimensions) and returns tightly-packed RGBA8 bytes.
    /// </summary>
    public static byte[] ResampleFromMaster(in LinearMaster master, int dw, int dh, ResampleFilter filter)
    {
        var sw = master.Width;
        var sh = master.Height;
        var src = master.Data;

        var outBytes = new byte[dw * dh * 4];

        // No resize on either axis: straight encode of the master.
        if (dw == sw && dh == sh)
        {
            EncodeToRgba8(src, dw, dh, outBytes);
            return outBytes;
        }

        // --- Horizontal pass (skip when width is unchanged) ---
        float[]? rented = null;
        float[] vInput;
        if (dw == sw)
        {
            vInput = src;
        }
        else
        {
            var tx = WeightTable.Build(sw, dw, filter);
            rented = ArrayPool<float>.Shared.Rent(dw * sh * 4);
            HorizontalPass(src, sw, sh, tx, rented, dw);
            vInput = rented;
        }

        try
        {
            // --- Vertical pass + encode (identity-encode when height is unchanged) ---
            if (dh == sh)
            {
                EncodeToRgba8(vInput, dw, dh, outBytes);
            }
            else
            {
                var ty = WeightTable.Build(sh, dh, filter);
                VerticalPassAndEncode(vInput, dw, ty, outBytes, dh);
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<float>.Shared.Return(rented);
            }
        }

        return outBytes;
    }

    private static void HorizontalPass(float[] src, int sw, int sh, WeightTable tx, float[] dst, int dw)
    {
        var windows = tx.Windows;
        var weights = tx.Weights;

        void Row(int y)
        {
            var srcRow = y * sw * 4;
            var dstRow = y * dw * 4;
            for (var x = 0; x < dw; x++)
            {
                var win = windows[x];
                var wOff = win.Offset;
                var sBase = srcRow + (win.Start * 4);
                Vector4 acc = default;
                for (var k = 0; k < win.Count; k++)
                {
                    var s = sBase + (k * 4);
                    acc += new Vector4(src[s], src[s + 1], src[s + 2], src[s + 3]) * weights[wOff + k];
                }

                var d = dstRow + (x * 4);
                dst[d] = acc.X;
                dst[d + 1] = acc.Y;
                dst[d + 2] = acc.Z;
                dst[d + 3] = acc.W;
            }
        }

        RunRows(sh, dw, Row);
    }

    private static void VerticalPassAndEncode(float[] src, int dw, WeightTable ty, byte[] dst, int dh)
    {
        var windows = ty.Windows;
        var weights = ty.Weights;
        var rowStride = dw * 4;

        void Row(int y)
        {
            var win = windows[y];
            var wOff = win.Offset;
            var dstRow = y * rowStride;
            for (var x = 0; x < dw; x++)
            {
                var xBase = x * 4;
                Vector4 acc = default;
                for (var k = 0; k < win.Count; k++)
                {
                    var s = ((win.Start + k) * rowStride) + xBase;
                    acc += new Vector4(src[s], src[s + 1], src[s + 2], src[s + 3]) * weights[wOff + k];
                }

                EncodePixel(acc, dst, dstRow + xBase);
            }
        }

        RunRows(dh, dw, Row);
    }

    private static void EncodeToRgba8(float[] linear, int width, int height, byte[] dst)
    {
        var stride = width * 4;

        void Row(int y)
        {
            var baseIdx = y * stride;
            for (var x = 0; x < width; x++)
            {
                var o = baseIdx + (x * 4);
                EncodePixel(new Vector4(linear[o], linear[o + 1], linear[o + 2], linear[o + 3]), dst, o);
            }
        }

        RunRows(height, width, Row);
    }

    /// <summary>
    /// Converts one premultiplied linear pixel to sRGB8: clamp premultiplied RGB to
    /// <c>[0, alpha]</c> (tames filter ringing), un-premultiply, sRGB-encode.
    /// </summary>
    private static void EncodePixel(Vector4 premul, byte[] dst, int o)
    {
        var aOut = Math.Clamp(premul.W, 0f, 1f);
        if (aOut < 1e-6f)
        {
            dst[o] = 0;
            dst[o + 1] = 0;
            dst[o + 2] = 0;
            dst[o + 3] = 0;
            return;
        }

        var inv = 1f / aOut;
        var pr = Math.Clamp(premul.X, 0f, aOut);
        var pg = Math.Clamp(premul.Y, 0f, aOut);
        var pb = Math.Clamp(premul.Z, 0f, aOut);

        dst[o] = SrgbLinearLut.EncodeToByte(pr * inv);
        dst[o + 1] = SrgbLinearLut.EncodeToByte(pg * inv);
        dst[o + 2] = SrgbLinearLut.EncodeToByte(pb * inv);

        var aScaled = MathF.Round(aOut * 255f, MidpointRounding.AwayFromZero);
        dst[o + 3] = (byte)aScaled;
    }

    /// <summary>
    /// Runs <paramref name="body"/> over output rows, sequentially for small images
    /// and via <see cref="Parallel.For(int, int, Action{int})"/> otherwise. Each row
    /// is independent, so the output is identical either way.
    /// </summary>
    private static void RunRows(int rows, int pixelsPerRow, Action<int> body)
    {
        if ((long)rows * pixelsPerRow < ParallelPixelThreshold)
        {
            for (var y = 0; y < rows; y++)
            {
                body(y);
            }
        }
        else
        {
            Parallel.For(0, rows, body);
        }
    }
}