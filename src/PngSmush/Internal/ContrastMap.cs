// SPDX-License-Identifier: MIT
// Part of PngSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace PngSmush.Internal;

/// <summary>
/// Per-pixel edge / detail importance map in <c>[0, 1]</c>, used to modulate the
/// strength of Floyd-Steinberg error diffusion so that flat regions are not
/// dithered into visible noise while edges and textured detail keep the full
/// dither benefit.
/// </summary>
/// <remarks>
/// <para>
/// This is an original clean-room design, not derived from any GPL source. The
/// measure is a cheap luminance-gradient magnitude:
/// </para>
/// <para>
/// <b>Approximation note.</b> The "luminance" here is deliberately computed in
/// GAMMA (display-referred) space: the Rec. 601 weights are applied to the
/// already gamma-corrected channels from <see cref="GammaLut.Forward"/>, not to
/// linear-light values. Perceptually-correct luma would weight LINEAR light, but
/// this map only needs a cheap, monotonic edge/detail signal to gate dither
/// strength, so the gamma-space approximation is intentional and sufficient.
/// </para>
/// <para>
/// <b>Clean-room record.</b> The two tuning constants below
/// (<see cref="EdgeReference"/> and <see cref="Floor"/>) were chosen by
/// independent visual inspection of the dithered output on the test corpus, NOT
/// derived from or fitted against the native GPL oracle.
/// </para>
/// <list type="number">
/// <item>
/// Convert each input RGBA8 pixel to a perceptual luminance in <c>[0, 1]</c>
/// using the standard Rec. 601 weights (<c>0.299 R + 0.587 G + 0.114 B</c>)
/// applied to the gamma-corrected channels, scaled by alpha so that
/// transparent regions read as low-contrast.
/// </item>
/// <item>
/// For every pixel, take the absolute luminance difference to its right and
/// bottom neighbours (a forward-difference gradient). The local gradient
/// magnitude is <c>|dLum/dx| + |dLum/dy|</c>. Border pixels reuse the nearest
/// in-bounds neighbour so the map is defined everywhere.
/// </item>
/// <item>
/// Map the raw gradient through a soft response curve and clamp to
/// <c>[0, 1]</c>. A gradient at or above <see cref="EdgeReference"/> luminance
/// units saturates to <c>1</c> (a strong edge); flat areas read near
/// <c>0</c>. A small floor (<see cref="Floor"/>) keeps a little dither active
/// even on nearly-flat areas so smooth gradients still benefit.
/// </item>
/// </list>
/// <para>
/// High values mark edges / detail; low values mark flat areas. The map is
/// consumed by <see cref="RemapDither"/>, which multiplies the per-pixel pushed
/// error by this weight (and by the user dithering level).
/// </para>
/// </remarks>
internal sealed class ContrastMap : IImportanceMap
{
    /// <summary>
    /// Luminance gradient magnitude (in <c>[0, 1]</c> luminance units) at which
    /// the edge response saturates to <c>1.0</c>. A smaller value makes the map
    /// reach full strength on weaker edges. Tunable. Chosen by independent visual
    /// inspection for the clean-room record, NOT fitted against the oracle.
    /// </summary>
    private const float EdgeReference = 0.18f;

    /// <summary>
    /// Minimum edge weight applied everywhere, so flat-but-banded regions (e.g.
    /// smooth gradients) still receive a little dithering. Tunable. Chosen by
    /// independent visual inspection for the clean-room record, NOT fitted against
    /// the oracle.
    /// </summary>
    private const float Floor = 0.30f;

    // Rec. 601 luma coefficients (standard, public-domain constants).
    private const float LumaR = 0.299f;
    private const float LumaG = 0.587f;
    private const float LumaB = 0.114f;

    private readonly float[] _weight; // length width*height, values in [0,1]
    private readonly int _width;

    /// <summary>
    /// Builds the contrast map from a tightly-packed RGBA8 image.
    /// </summary>
    /// <param name="rgba">Row-major RGBA8 pixels, length &gt;= width*height*4.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="lut">Gamma tables; luminance uses the gamma-corrected channels.</param>
    public ContrastMap(ReadOnlySpan<byte> rgba, int width, int height, in GammaLut lut)
    {
        _width = width;
        int pixelCount = width * height;
        _weight = new float[pixelCount];
        if (pixelCount == 0)
        {
            return;
        }

        ReadOnlySpan<float> forward = lut.Forward;

        // Pass 1: per-pixel luminance in [0,1]. Computed in GAMMA space (the
        // Rec. 601 weights are applied to lut.Forward[...] gamma-corrected
        // channels, not linear light) -- a deliberate approximation; see the
        // type remarks. Scaled by alpha so transparent regions read low-contrast.
        var lum = new float[pixelCount];
        for (int p = 0; p < pixelCount; p++)
        {
            int o = p * 4;
            float a = rgba[o + 3] / 255f;
            float l = (LumaR * forward[rgba[o]]) +
                      (LumaG * forward[rgba[o + 1]]) +
                      (LumaB * forward[rgba[o + 2]]);
            lum[p] = l * a;
        }

        // Pass 2: forward-difference gradient magnitude -> response curve.
        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width;
            int downBase = (y + 1 < height ? y + 1 : y) * width;
            for (int x = 0; x < width; x++)
            {
                int here = rowBase + x;
                int right = rowBase + (x + 1 < width ? x + 1 : x);
                int down = downBase + x;

                float gx = MathF.Abs(lum[right] - lum[here]);
                float gy = MathF.Abs(lum[down] - lum[here]);
                float grad = gx + gy;

                // Linear ramp to EdgeReference, then clamp; apply the floor.
                float edge = grad / EdgeReference;
                if (edge > 1f)
                {
                    edge = 1f;
                }

                float w = Floor + ((1f - Floor) * edge);
                _weight[here] = w;
            }
        }
    }

    /// <inheritdoc />
    public float GetWeight(int row, int col) => _weight[(row * _width) + col];

    /// <summary>
    /// Direct linear-index accessor for the row-major weight array, avoiding the
    /// multiply in the hot dithering loop.
    /// </summary>
    /// <param name="pixelIndex">Zero-based <c>row * width + col</c> index.</param>
    /// <returns>The edge weight in <c>[0, 1]</c>.</returns>
    public float WeightAt(int pixelIndex) => _weight[pixelIndex];
}
