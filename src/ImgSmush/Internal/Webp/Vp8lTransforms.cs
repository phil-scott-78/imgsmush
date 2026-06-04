// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Webp;

/// <summary>
/// The four <em>inverse</em> VP8L transforms (WebP Lossless Spec §3): predictor,
/// cross-color, subtract-green, and color-indexing. Each is the read-side mirror of a
/// forward transform the encoder may have applied; the decoder runs them in the reverse
/// of the order they appear in the stream. ARGB is packed as
/// <c>(A&lt;&lt;24)|(R&lt;&lt;16)|(G&lt;&lt;8)|B</c>, matching the rest of the codec.
/// </summary>
internal static class Vp8lTransforms
{
    /// <summary>Width (or height) of a transform's sub-sampled tile grid (Spec §3).</summary>
    internal static int SubSampleSize(int size, int samplingBits) =>
        (size + (1 << samplingBits) - 1) >> samplingBits;

    /// <summary>
    /// Inverse predictor transform: each pixel is reconstructed by adding its residual to
    /// the value predicted from already-decoded neighbours. The top-left pixel predicts
    /// from opaque black, the rest of the top row from the left neighbour, and the left
    /// column from the top neighbour (Spec §3.2). Operates in place.
    /// </summary>
    internal static void InversePredictor(uint[] data, int width, int height, uint[] modes, int bits)
    {
        var tilesPerRow = SubSampleSize(width, bits);

        // (0,0): predict from opaque black.
        data[0] = AddPixels(data[0], 0xFF000000u);

        // Remainder of the first row: predict from the left neighbour.
        for (var x = 1; x < width; x++)
        {
            data[x] = AddPixels(data[x], data[x - 1]);
        }

        for (var y = 1; y < height; y++)
        {
            var rowStart = y * width;

            // First column: predict from the top neighbour.
            data[rowStart] = AddPixels(data[rowStart], data[rowStart - width]);

            var tileRow = (y >> bits) * tilesPerRow;
            for (var x = 1; x < width; x++)
            {
                var pos = rowStart + x;

                // The mode is the low 4 bits of the green channel (the reference uses the same
                // 4-bit mask); the 14 defined modes are 0..13 and 14/15 fall through to black.
                var mode = (int)((modes[tileRow + (x >> bits)] >> 8) & 0x0F);
                var left = data[pos - 1];
                var top = data[pos - width];
                var topLeft = data[pos - width - 1];

                // For the rightmost pixel (x == width-1) this reads the leftmost pixel of
                // the current row — already reconstructed — exactly as libwebp's row-based
                // predictor does by reading one past the row above.
                var topRight = data[pos - width + 1];

                data[pos] = AddPixels(data[pos], Predict(mode, left, top, topLeft, topRight));
            }
        }
    }

    /// <summary>
    /// Inverse cross-color transform (Spec §3.3): undoes the green-from-red, green-from-blue,
    /// and (corrected-)red-from-blue de-correlation. Green and alpha are unchanged.
    /// </summary>
    internal static void InverseColor(uint[] data, int width, int height, uint[] elements, int bits)
    {
        var tilesPerRow = SubSampleSize(width, bits);
        for (var y = 0; y < height; y++)
        {
            var tileRow = (y >> bits) * tilesPerRow;
            var rowStart = y * width;
            for (var x = 0; x < width; x++)
            {
                var cte = elements[tileRow + (x >> bits)];
                var greenToRed = (sbyte)(cte & 0xFF);
                var greenToBlue = (sbyte)((cte >> 8) & 0xFF);
                var redToBlue = (sbyte)((cte >> 16) & 0xFF);

                var pix = data[rowStart + x];
                var green = (sbyte)(pix >> 8);
                var red = (int)((pix >> 16) & 0xFF);
                var blue = (int)(pix & 0xFF);

                red = (red + ColorTransformDelta(greenToRed, green)) & 0xFF;
                blue = (blue + ColorTransformDelta(greenToBlue, green)) & 0xFF;
                blue = (blue + ColorTransformDelta(redToBlue, (sbyte)red)) & 0xFF; // uses the corrected red

                data[rowStart + x] = (pix & 0xFF00FF00u) | ((uint)red << 16) | (uint)blue;
            }
        }
    }

    /// <summary>Inverse subtract-green transform (Spec §3.4): add the green channel back into red and blue.</summary>
    internal static void AddGreenToBlueAndRed(uint[] data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            var argb = data[i];
            var green = (argb >> 8) & 0xFF;
            var redBlue = (argb & 0x00FF00FFu) + ((green << 16) | green);
            data[i] = (argb & 0xFF00FF00u) | (redBlue & 0x00FF00FFu);
        }
    }

    /// <summary>
    /// Inverse color-indexing transform (Spec §3.5): expands the bundled green-channel
    /// indices of <paramref name="reduced"/> (width <paramref name="reducedWidth"/>) back
    /// to <paramref name="fullWidth"/> and maps each index through <paramref name="palette"/>.
    /// The palette is padded to <c>1 &lt;&lt; (8 &gt;&gt; bits)</c> entries so any index is in
    /// range — out-of-range source indices resolve to transparent black, as in libwebp.
    /// </summary>
    internal static uint[] ColorIndexingInverse(
        uint[] reduced, int reducedWidth, int fullWidth, int height, uint[] palette, int bits)
    {
        var output = new uint[(long)fullWidth * height];
        var pixelsPerPacked = 1 << bits;
        var bitsPerIndex = 8 >> bits;
        var indexMask = (1 << bitsPerIndex) - 1;

        for (var y = 0; y < height; y++)
        {
            var reducedRow = y * reducedWidth;
            var outRow = y * fullWidth;
            for (var x = 0; x < fullWidth; x++)
            {
                var packed = (int)((reduced[reducedRow + (x >> bits)] >> 8) & 0xFF);
                var index = (packed >> ((x & (pixelsPerPacked - 1)) * bitsPerIndex)) & indexMask;
                output[outRow + x] = palette[index];
            }
        }

        return output;
    }

    /// <summary>
    /// Prefix-sum decodes a delta-coded palette and pads it to <c>1 &lt;&lt; (8 &gt;&gt; bits)</c>
    /// entries with transparent black, matching libwebp's <c>ExpandColorMap</c>.
    /// </summary>
    internal static uint[] BuildColorMap(uint[] deltas, int bits)
    {
        var finalCount = 1 << (8 >> bits);
        var map = new uint[finalCount];
        var count = Math.Min(deltas.Length, finalCount);
        if (count > 0)
        {
            map[0] = deltas[0];
            for (var i = 1; i < count; i++)
            {
                map[i] = AddBytewise(deltas[i], map[i - 1]);
            }
        }

        return map; // entries [count, finalCount) stay 0 (transparent black)
    }

    /// <summary>VP8L per-channel modular add (Spec §3.2): each 8-bit lane wraps independently.</summary>
    internal static uint AddPixels(uint a, uint b)
    {
        var alphaGreen = ((a & 0xFF00FF00u) + (b & 0xFF00FF00u)) & 0xFF00FF00u;
        var redBlue = ((a & 0x00FF00FFu) + (b & 0x00FF00FFu)) & 0x00FF00FFu;
        return alphaGreen | redBlue;
    }

    private static uint AddBytewise(uint a, uint b) => AddPixels(a, b);

    private static int ColorTransformDelta(sbyte transform, sbyte color) => (transform * color) >> 5;

    private static uint Predict(int mode, uint left, uint top, uint topLeft, uint topRight) => mode switch
    {
        0 => 0xFF000000u,
        1 => left,
        2 => top,
        3 => topRight,
        4 => topLeft,
        5 => Average2(Average2(left, topRight), top),
        6 => Average2(left, topLeft),
        7 => Average2(left, top),
        8 => Average2(topLeft, top),
        9 => Average2(top, topRight),
        10 => Average2(Average2(left, topLeft), Average2(top, topRight)),
        11 => Select(top, left, topLeft),
        12 => ClampAddSubtractFull(left, top, topLeft),
        13 => ClampAddSubtractHalf(Average2(left, top), topLeft),
        _ => 0xFF000000u,
    };

    private static uint Average2(uint a, uint b) => (((a ^ b) & 0xFEFEFEFEu) >> 1) + (a & b);

    private static uint Select(uint top, uint left, uint topLeft)
    {
        var sum =
            Sub3((int)(top >> 24), (int)(left >> 24), (int)(topLeft >> 24)) +
            Sub3((int)((top >> 16) & 0xFF), (int)((left >> 16) & 0xFF), (int)((topLeft >> 16) & 0xFF)) +
            Sub3((int)((top >> 8) & 0xFF), (int)((left >> 8) & 0xFF), (int)((topLeft >> 8) & 0xFF)) +
            Sub3((int)(top & 0xFF), (int)(left & 0xFF), (int)(topLeft & 0xFF));
        return sum <= 0 ? top : left;
    }

    private static int Sub3(int a, int b, int c) => Math.Abs(b - c) - Math.Abs(a - c);

    private static uint ClampAddSubtractFull(uint left, uint top, uint topLeft)
    {
        var a = Clip255((int)(left >> 24) + (int)(top >> 24) - (int)(topLeft >> 24));
        var r = Clip255((int)((left >> 16) & 0xFF) + (int)((top >> 16) & 0xFF) - (int)((topLeft >> 16) & 0xFF));
        var g = Clip255((int)((left >> 8) & 0xFF) + (int)((top >> 8) & 0xFF) - (int)((topLeft >> 8) & 0xFF));
        var b = Clip255((int)(left & 0xFF) + (int)(top & 0xFF) - (int)(topLeft & 0xFF));
        return ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    private static uint ClampAddSubtractHalf(uint average, uint topLeft)
    {
        var a = AddSubtractHalf((int)(average >> 24), (int)(topLeft >> 24));
        var r = AddSubtractHalf((int)((average >> 16) & 0xFF), (int)((topLeft >> 16) & 0xFF));
        var g = AddSubtractHalf((int)((average >> 8) & 0xFF), (int)((topLeft >> 8) & 0xFF));
        var b = AddSubtractHalf((int)(average & 0xFF), (int)(topLeft & 0xFF));
        return ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    private static int AddSubtractHalf(int average, int topLeft) => Clip255(average + ((average - topLeft) / 2));

    private static int Clip255(int v) => v < 0 ? 0 : v > 255 ? 255 : v;
}
