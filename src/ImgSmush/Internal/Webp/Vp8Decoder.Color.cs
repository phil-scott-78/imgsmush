// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace ImgSmush.Internal.Webp;

/// <summary>Colour output for <see cref="Vp8Decoder"/>: chroma upsampling, YUV-&gt;RGB and alpha.</summary>
internal sealed partial class Vp8Decoder
{
    /// <summary>
    /// Crops the padded reconstruction to the visible size, upsamples 4:2:0 chroma with the
    /// libwebp "fancy" (9-3-3-1) filter, converts to RGB and writes opaque RGBA. The per-pixel
    /// integer YUV-&gt;RGB is vectorised 8 pixels at a time (<see cref="Vector256{T}"/>) using the
    /// exact same fixed-point ops as <see cref="Vp8Color.YuvToRgb"/>, so the output is bit-identical.
    /// </summary>
    private byte[] EmitRgba()
    {
        var rgba = new byte[_width * _height * 4];

        // Per-output-pixel chroma via separable 4-tap (3:1) interpolation, matching libwebp's
        // fancy upsampler: a sample's neighbours are the nearest chroma columns/rows on each
        // side, with the boundary collapsing to the edge sample (weights baked into the phase).
        // Clamp the upsample to the VISIBLE chroma extent (not the padded plane), so the last
        // visible chroma sample is replicated at the right/bottom edge — matching libwebp.
        var visChromaW = (_width + 1) / 2;
        var visChromaH = (_height + 1) / 2;

        // The upsampled chroma for the current row, fed to the vectorised conversion.
        var uRow = new int[_width];
        var vRow = new int[_width];
        var simd = Vector256.IsHardwareAccelerated && _width >= Vector256<int>.Count;

        for (var y = 0; y < _height; y++)
        {
            var yRow = (y + 1) * _sY;
            var (cy0, cy1, wTop) = ChromaPhase(y, visChromaH);

            for (var x = 0; x < _width; x++)
            {
                var (cx0, cx1, wLeft) = ChromaPhase(x, visChromaW);
                uRow[x] = Interp(_u, _sC, cx0, cx1, cy0, cy1, wLeft, wTop);
                vRow[x] = Interp(_v, _sC, cx0, cx1, cy0, cy1, wLeft, wTop);
            }

            var rgbaRow = y * _width * 4;
            var x2 = 0;

            if (simd)
            {
                x2 = ConvertRowSimd(rgba, rgbaRow, yRow, uRow, vRow);
            }

            for (; x2 < _width; x2++)
            {
                var (r, g, b) = Vp8Color.YuvToRgb(_y[yRow + x2 + 1], uRow[x2], vRow[x2]);
                var o = rgbaRow + (x2 * 4);
                rgba[o] = r;
                rgba[o + 1] = g;
                rgba[o + 2] = b;
                rgba[o + 3] = 255;
            }
        }

        return rgba;
    }

    // Fixed-point YUV->RGB coefficients (libwebp Q6/Q8), broadcast for the vector path.
    private static readonly Vector256<int> CYY = Vector256.Create(19077);
    private static readonly Vector256<int> CVR = Vector256.Create(26149);
    private static readonly Vector256<int> CUG = Vector256.Create(6419);
    private static readonly Vector256<int> CVG = Vector256.Create(13320);
    private static readonly Vector256<int> CUB = Vector256.Create(33050);
    private static readonly Vector256<int> CR = Vector256.Create(14234);
    private static readonly Vector256<int> CG = Vector256.Create(8708);
    private static readonly Vector256<int> CB = Vector256.Create(17685);
    private static readonly Vector256<int> Opaque = Vector256.Create(unchecked((int)0xFF000000));
    private static readonly Vector256<int> Max255 = Vector256.Create(255);

    /// <summary>Converts whole 8-pixel groups of a row; returns the first un-converted x (the tail).</summary>
    private int ConvertRowSimd(byte[] rgba, int rgbaRow, int yRow, int[] uRow, int[] vRow)
    {
        const int w = 8; // Vector256<int>.Count
        var x = 0;
        ref var lumaBase = ref _y[yRow + 1];
        for (; x + w <= _width; x += w)
        {
            var luma = WidenBytesToInt(ref Unsafe.Add(ref lumaBase, x));
            var u = Vector256.LoadUnsafe(ref uRow[x]);
            var v = Vector256.LoadUnsafe(ref vRow[x]);

            var y1 = (luma * CYY) >> 8;                                  // MultHi(y, 19077)
            var r = ((y1 + ((v * CVR) >> 8)) - CR) >> 6;
            var g = ((((y1 - ((u * CUG) >> 8)) - ((v * CVG) >> 8)) + CG)) >> 6;
            var b = ((y1 + ((u * CUB) >> 8)) - CB) >> 6;

            r = Vector256.Min(Vector256.Max(r, Vector256<int>.Zero), Max255);
            g = Vector256.Min(Vector256.Max(g, Vector256<int>.Zero), Max255);
            b = Vector256.Min(Vector256.Max(b, Vector256<int>.Zero), Max255);

            var packed = r | (g << 8) | (b << 16) | Opaque;
            packed.AsByte().StoreUnsafe(ref rgba[rgbaRow + (x * 4)]);
        }

        return x;
    }

    // Zero-extends 8 contiguous bytes to a Vector256<int> (cross-platform widening, no gather).
    private static Vector256<int> WidenBytesToInt(ref byte src)
    {
        var eight = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref src)).AsByte();
        (var lo16, _) = Vector128.Widen(eight);          // low 8 bytes -> 8 ushorts
        (var lo32, var hi32) = Vector128.Widen(lo16);    // 8 ushorts -> 4 + 4 uints
        return Vector256.Create(lo32.AsInt32(), hi32.AsInt32());
    }

    // For an output coordinate, the two chroma samples that straddle it and the weight (3 or 1,
    // out of 4) on the first. Output sample 2k sits at 3:1 toward chroma k (and k-1); 2k+1 at
    // 3:1 toward chroma k (and k+1). Boundaries clamp to the edge sample.
    private static (int C0, int C1, int WFirst) ChromaPhase(int outCoord, int chromaSize)
    {
        if ((outCoord & 1) == 0)
        {
            var k = outCoord >> 1;
            var prev = k > 0 ? k - 1 : 0;
            return (k, prev, 3); // 3 on k, 1 on the previous sample
        }
        else
        {
            var k = outCoord >> 1;
            var next = k + 1 < chromaSize ? k + 1 : k;
            return (k, next, 3); // 3 on k, 1 on the next sample
        }
    }

    private static int Interp(byte[] plane, int stride, int cx0, int cx1, int cy0, int cy1, int wxFirst, int wyFirst)
    {
        // Bordered plane: chroma (cy, cx) lives at (cy + 1, cx + 1).
        int tl = plane[((cy0 + 1) * stride) + cx0 + 1];
        int tr = plane[((cy0 + 1) * stride) + cx1 + 1];
        int bl = plane[((cy1 + 1) * stride) + cx0 + 1];
        int br = plane[((cy1 + 1) * stride) + cx1 + 1];

        var wxSecond = 4 - wxFirst;
        var wySecond = 4 - wyFirst;
        var top = (tl * wxFirst) + (tr * wxSecond);
        var bot = (bl * wxFirst) + (br * wxSecond);
        return ((top * wyFirst) + (bot * wySecond) + 8) >> 4;
    }

    /// <summary>Applies an optional <c>ALPH</c> chunk's alpha plane to the RGBA buffer.</summary>
    private void ApplyAlpha(byte[] rgba, ReadOnlySpan<byte> alph)
    {
        if (alph.IsEmpty)
        {
            return; // EmitRgba already wrote opaque alpha.
        }

        if (alph.Length < 1)
        {
            throw new InvalidDataException("WebP: empty ALPH chunk.");
        }

        var method = alph[0];
        var compression = method & 0x03;
        var filter = (method >> 2) & 0x03;
        var payload = alph[1..];

        byte[] alpha;
        if (compression == 0)
        {
            if (payload.Length < _width * _height)
            {
                throw new InvalidDataException("WebP: ALPH payload too small.");
            }

            alpha = payload[..(_width * _height)].ToArray();
        }
        else if (compression == 1)
        {
            alpha = Vp8lReader.DecodeAlpha(payload.ToArray(), _width, _height);
        }
        else
        {
            throw new InvalidDataException($"WebP: unsupported ALPH compression {compression}.");
        }

        UnfilterAlpha(alpha, filter);

        for (var i = 0; i < _width * _height; i++)
        {
            rgba[(i * 4) + 3] = alpha[i];
        }
    }

    /// <summary>Reverses the ALPH spatial filter (RFC/WebP "Alpha": none/horizontal/vertical/gradient).</summary>
    private void UnfilterAlpha(byte[] alpha, int filter)
    {
        if (filter == 0)
        {
            return;
        }

        for (var y = 0; y < _height; y++)
        {
            var row = y * _width;
            for (var x = 0; x < _width; x++)
            {
                if (x == 0 && y == 0)
                {
                    continue;
                }

                int predictor;
                if (filter == 1) // horizontal
                {
                    predictor = x > 0 ? alpha[row + x - 1] : alpha[row - _width];
                }
                else if (filter == 2) // vertical
                {
                    predictor = y > 0 ? alpha[row - _width + x] : alpha[row + x - 1];
                }
                else // gradient
                {
                    if (x == 0)
                    {
                        predictor = alpha[row - _width];
                    }
                    else if (y == 0)
                    {
                        predictor = alpha[row + x - 1];
                    }
                    else
                    {
                        int left = alpha[row + x - 1];
                        int top = alpha[row - _width + x];
                        int topLeft = alpha[row - _width + x - 1];
                        var g = left + top - topLeft;
                        predictor = g < 0 ? 0 : g > 255 ? 255 : g;
                    }
                }

                alpha[row + x] = (byte)((alpha[row + x] + predictor) & 0xFF);
            }
        }
    }
}
