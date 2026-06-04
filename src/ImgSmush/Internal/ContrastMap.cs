// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal;

/// <summary>
/// Per-pixel edge / detail weighting used to modulate the strength of Floyd-Steinberg
/// error diffusion so that flat regions are not dithered into visible noise while edges
/// and textured detail keep the full dither benefit. High weight marks edges / detail;
/// low weight marks flat areas.
/// </summary>
/// <remarks>
/// <para>
/// The measure is a cheap luminance-gradient magnitude. <see cref="RemapDither"/> owns a
/// sliding two-row luminance window and queries this helper per pixel, so the weights are
/// produced on the fly — there is no full <c>width*height</c> map.
/// </para>
/// <para>
/// <b>Approximation note.</b> The "luminance" here is deliberately computed in GAMMA
/// (display-referred) space: the Rec. 601 weights are applied to the already
/// gamma-corrected channels from <see cref="GammaLut.Forward"/>, not to linear-light
/// values, and scaled by alpha so transparent regions read low-contrast. Perceptually
/// correct luma would weight LINEAR light, but this signal only needs to be a cheap,
/// monotonic edge/detail gate, so the gamma-space approximation is intentional.
/// </para>
/// <para>
/// The per-pixel weight is the forward-difference gradient magnitude
/// <c>|dLum/dx| + |dLum/dy|</c> (border pixels reuse the nearest in-bounds neighbour),
/// run through a linear ramp that saturates at <see cref="EdgeReference"/> and floored at
/// <see cref="Floor"/> so smooth gradients still receive a little dither.
/// </para>
/// </remarks>
internal static class ContrastMap
{
    /// <summary>
    /// Luminance gradient magnitude (in <c>[0, 1]</c> luminance units) at which the edge
    /// response saturates to <c>1.0</c>. Smaller =&gt; full strength on weaker edges. Tunable.
    /// </summary>
    private const float EdgeReference = 0.18f;

    /// <summary>
    /// Minimum edge weight applied everywhere, so flat-but-banded regions (e.g. smooth
    /// gradients) still receive a little dithering. Tunable.
    /// </summary>
    private const float Floor = 0.30f;

    // Rec. 601 luma coefficients (standard, public-domain constants).
    private const float LumaR = 0.299f;
    private const float LumaG = 0.587f;
    private const float LumaB = 0.114f;

    /// <summary>
    /// Computes one row of gamma-space, alpha-scaled Rec. 601 luminance into
    /// <paramref name="dest"/> (length <paramref name="width"/>).
    /// </summary>
    /// <param name="rgba">Row-major RGBA8 pixels, length &gt;= width*height*4.</param>
    /// <param name="lut">Gamma tables; luminance uses the gamma-corrected channels.</param>
    /// <param name="row">Zero-based row index to read.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="dest">Destination luminance buffer for this row.</param>
    public static void ComputeRowLuma(
        ReadOnlySpan<byte> rgba, in GammaLut lut, int row, int width, Span<float> dest)
    {
        var forward = lut.Forward;
        var o = row * width * 4;
        for (var x = 0; x < width; x++)
        {
            var b = o + (x * 4);
            var a = rgba[b + 3] / 255f;
            var l = (LumaR * forward[rgba[b]]) +
                      (LumaG * forward[rgba[b + 1]]) +
                      (LumaB * forward[rgba[b + 2]]);
            dest[x] = l * a;
        }
    }

    /// <summary>
    /// Edge weight in <c>[Floor, 1]</c> for a pixel, from its own luminance and its right
    /// and down neighbours' luminance (border pixels pass their own value for the missing
    /// neighbour, yielding a zero gradient in that direction).
    /// </summary>
    public static float EdgeWeight(float here, float right, float down)
    {
        var grad = MathF.Abs(right - here) + MathF.Abs(down - here);

        // Linear ramp to EdgeReference, then clamp; apply the floor.
        var edge = grad / EdgeReference;
        if (edge > 1f)
        {
            edge = 1f;
        }

        return Floor + ((1f - Floor) * edge);
    }
}
