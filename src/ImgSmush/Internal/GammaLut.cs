// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace ImgSmush.Internal;

/// <summary>
/// Forward (byte -&gt; gamma-corrected float) and inverse (float -&gt; byte) gamma
/// tables, constructed once per quantize call. <c>Gamma == 0</c> selects the
/// engine default, whose exact transfer function is chosen by
/// <see cref="EngineTuning.GammaMode"/>: either a single power law (2.2) or the
/// IEC 61966-2-1 sRGB piecewise curve. A user-supplied <c>Gamma != 0</c> always
/// uses a strict power law and ignores the mode. See Spec 01 §2.
/// </summary>
internal readonly struct GammaLut
{
    /// <summary>The effective sRGB-approximation gamma used when Gamma == 0.</summary>
    public const double DefaultGamma = 2.2; // tunable against oracle

    // --- IEC 61966-2-1 sRGB transfer-function constants ---
    // Encoding (linear -> sRGB):  v = 12.92*L              for L <= LinearThreshold
    //                             v = 1.055*L^(1/2.4)-0.055 otherwise
    // Decoding (sRGB -> linear):  L = v / 12.92            for v <= EncodedThreshold
    //                             L = ((v+0.055)/1.055)^2.4 otherwise
    private const double SrgbLinearThreshold = 0.0031308;  // breakpoint in linear space
    private const double SrgbEncodedThreshold = 0.04045;   // breakpoint in encoded space
    private const double SrgbSlope = 12.92;
    private const double SrgbA = 0.055;
    private const double SrgbExponent = 2.4;

    private readonly float[] _forward;
    private readonly double _gamma;
    private readonly bool _srgb;

    private GammaLut(float[] forward, double gamma, bool srgb)
    {
        _forward = forward;
        _gamma = gamma;
        _srgb = srgb;
    }

    /// <summary>
    /// 256-entry forward table: byte index -&gt; gamma-corrected float.
    /// </summary>
    public ReadOnlySpan<float> Forward => _forward;

    /// <summary>
    /// The effective gamma in use (the resolved value, never 0).
    /// </summary>
    /// <remarks>
    /// In <see cref="GammaMode.SrgbPiecewise"/> mode this is only the NOMINAL
    /// approximating exponent (2.2) recorded for reference; it MUST NOT be used as
    /// the inverse-power exponent (i.e. do not call <c>Math.Pow(v, Gamma)</c> in
    /// sRGB mode). The forward table is the piecewise sRGB encode and the inverse
    /// path uses the piecewise sRGB decode, neither of which is the exact inverse
    /// of a <c>v^Gamma</c> power law. Use <see cref="InverseChannel"/> for the
    /// correct round trip; it internally selects the piecewise decode when this
    /// LUT was built in sRGB mode.
    /// </remarks>
    public double Gamma => _gamma;

    /// <summary>
    /// Inverse path: converts a straight-alpha gamma-corrected float in
    /// <c>[0, 1]</c> to a byte. See Spec 01 §2.3.
    /// The decoding direction undoes the forward encoding
    /// (<c>linear = decode(clamp(v))</c>) before scaling to 8 bits with
    /// round-half-away-from-zero. Uses the sRGB piecewise inverse when this LUT
    /// was built in <see cref="GammaMode.SrgbPiecewise"/> mode, otherwise the
    /// power-law inverse <c>v^gamma</c>.
    /// </summary>
    /// <param name="v">Straight-alpha gamma-corrected channel value.</param>
    /// <returns>The 8-bit channel value.</returns>
    public byte InverseChannel(float v)
    {
        double clamped = Math.Clamp(v, 0f, 1f);
        double linear = _srgb ? SrgbDecode(clamped) : Math.Pow(clamped, _gamma);
        double scaled = Math.Round(linear * 255.0, MidpointRounding.AwayFromZero);
        // Guard against tiny FP overshoot past the clamp bound.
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

    /// <summary>
    /// Builds the gamma tables. <c>gamma == 0</c> selects the engine default,
    /// whose curve is chosen by <see cref="EngineTuning.GammaMode"/>:
    /// <see cref="GammaMode.PowerLaw2_2"/> uses a strict power law
    /// <c>Forward[i] = (i / 255)^(1/2.2)</c>; <see cref="GammaMode.SrgbPiecewise"/>
    /// uses the IEC 61966-2-1 sRGB encoding curve (treating <c>i/255</c> as the
    /// linear value). A user-supplied <c>gamma &gt; 0</c> always uses the power
    /// law and ignores the mode. See Spec 01 §2.2.
    /// </summary>
    /// <param name="gamma">User gamma; <c>0</c> =&gt; engine default.</param>
    /// <returns>The constructed look-up tables.</returns>
    public static GammaLut Build(double gamma)
    {
        // Only the engine default (gamma == 0) consults the sRGB-piecewise mode;
        // an explicit user gamma is always a strict power law.
        bool srgb = gamma <= 0.0 && EngineTuning.GammaMode == GammaMode.SrgbPiecewise;

        if (srgb)
        {
            var forwardSrgb = new float[256];
            for (int i = 0; i < forwardSrgb.Length; i++)
            {
                forwardSrgb[i] = (float)SrgbEncode(i / 255.0);
            }

            // DefaultGamma recorded as the nominal approximating exponent; the
            // inverse uses the piecewise decode, not this value.
            return new GammaLut(forwardSrgb, DefaultGamma, srgb: true);
        }

        double g = gamma <= 0.0 ? DefaultGamma : gamma;
        double exp = 1.0 / g;

        var forward = new float[256];
        for (int i = 0; i < forward.Length; i++)
        {
            forward[i] = (float)Math.Pow(i / 255.0, exp);
        }

        return new GammaLut(forward, g, srgb: false);
    }

    /// <summary>
    /// IEC 61966-2-1 sRGB encoding (linear light -&gt; display-referred), the
    /// piecewise analogue of <c>x^(1/2.2)</c>.
    /// </summary>
    private static double SrgbEncode(double linear)
    {
        if (linear <= SrgbLinearThreshold)
        {
            return SrgbSlope * linear;
        }

        return (1.0 + SrgbA) * Math.Pow(linear, 1.0 / SrgbExponent) - SrgbA;
    }

    /// <summary>
    /// IEC 61966-2-1 sRGB decoding (display-referred -&gt; linear light), the
    /// inverse of <see cref="SrgbEncode"/>.
    /// </summary>
    private static double SrgbDecode(double encoded)
    {
        if (encoded <= SrgbEncodedThreshold)
        {
            return encoded / SrgbSlope;
        }

        return Math.Pow((encoded + SrgbA) / (1.0 + SrgbA), SrgbExponent);
    }
}
