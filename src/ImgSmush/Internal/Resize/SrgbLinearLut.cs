// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Resize;

/// <summary>
/// True-sRGB linear-light transfer for the resampler: a byte-&gt;linear decode table
/// and a linear-&gt;byte encode function.
/// </summary>
/// <remarks>
/// <para>
/// High-quality downscaling must AVERAGE IN LINEAR LIGHT (physical intensity),
/// otherwise blending two sRGB-encoded values produces the well-known
/// "downscaled images look too dark / colored fringes" artefact. This LUT
/// implements the exact IEC 61966-2-1 sRGB transfer function.
/// </para>
/// <para>
/// This is DELIBERATELY separate from <see cref="GammaLut"/>. The quantizer's
/// <see cref="GammaLut.Forward"/> table is a PERCEPTUAL space (a power-law 2.2 or
/// the sRGB encode of <c>i/255</c> treated as linear), tuned for its colour-distance
/// metric - it is the wrong transfer for energy-correct area averaging. The
/// constants below mirror the (private) sRGB constants in <see cref="GammaLut"/>;
/// they are intentionally duplicated so the resampler stays self-contained and the
/// quantizer is untouched.
/// </para>
/// <para>
/// Alpha is a linear coverage value (opacity), NOT a tristimulus channel, so it is
/// never passed through this transfer - only R, G, B are decoded/encoded.
/// </para>
/// </remarks>
internal static class SrgbLinearLut
{
    // --- IEC 61966-2-1 sRGB transfer-function constants (mirror GammaLut). ---
    private const double SrgbLinearThreshold = 0.0031308;  // breakpoint in linear space
    private const double SrgbEncodedThreshold = 0.04045;   // breakpoint in encoded space
    private const double SrgbSlope = 12.92;
    private const double SrgbA = 0.055;
    private const double SrgbExponent = 2.4;

    /// <summary>
    /// 256-entry decode table: sRGB byte -&gt; linear-light float in <c>[0, 1]</c>.
    /// Built once at type initialization; immutable and thread-safe to share.
    /// </summary>
    public static readonly float[] Decode = BuildDecode();

    /// <summary>
    /// Encodes a linear-light float to an 8-bit sRGB channel value, clamping to
    /// <c>[0, 1]</c> and rounding half-away-from-zero (matching
    /// <see cref="GammaLut.InverseChannel"/> / <see cref="FPixel.ToRgba8"/>).
    /// </summary>
    /// <param name="linear">Linear-light channel value (may overshoot; it is clamped).</param>
    /// <returns>The 8-bit channel value.</returns>
    public static byte EncodeToByte(float linear)
    {
        var l = Math.Clamp((double)linear, 0.0, 1.0);
        var encoded = SrgbEncode(l);
        var scaled = Math.Round(encoded * 255.0, MidpointRounding.AwayFromZero);
        if (scaled <= 0.0)
        {
            return 0;
        }

        if (scaled >= 255.0)
        {
            return 255;
        }

        return (byte)scaled;
    }

    private static float[] BuildDecode()
    {
        var table = new float[256];
        for (var i = 0; i < table.Length; i++)
        {
            table[i] = (float)SrgbDecode(i / 255.0);
        }

        return table;
    }

    /// <summary>sRGB decode (display-referred -&gt; linear light).</summary>
    private static double SrgbDecode(double encoded)
    {
        if (encoded <= SrgbEncodedThreshold)
        {
            return encoded / SrgbSlope;
        }

        return Math.Pow((encoded + SrgbA) / (1.0 + SrgbA), SrgbExponent);
    }

    /// <summary>sRGB encode (linear light -&gt; display-referred).</summary>
    private static double SrgbEncode(double linear)
    {
        if (linear <= SrgbLinearThreshold)
        {
            return SrgbSlope * linear;
        }

        return ((1.0 + SrgbA) * Math.Pow(linear, 1.0 / SrgbExponent)) - SrgbA;
    }
}