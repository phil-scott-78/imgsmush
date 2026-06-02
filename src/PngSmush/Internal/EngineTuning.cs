// SPDX-License-Identifier: MIT
// Part of PngSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace PngSmush.Internal;

/// <summary>
/// Selects how the engine linearises 8-bit channels when no user gamma is given
/// (<c>Gamma == 0</c>). A user-supplied <c>Gamma != 0</c> always uses a strict
/// power law and ignores this setting.
/// </summary>
internal enum GammaMode
{
    /// <summary>
    /// The Phase-1 default: a single power law with exponent 2.2.
    /// Forward <c>byte -&gt; float</c> is <c>(i / 255)^(1/2.2)</c>; the inverse is
    /// <c>v^2.2</c>. A well-understood sRGB approximation. See Spec 01 §2.2.
    /// </summary>
    PowerLaw2_2,

    /// <summary>
    /// The exact IEC 61966-2-1 sRGB transfer function: a short linear segment
    /// (slope 12.92) near black spliced to a <c>1.055·x^(1/2.4) − 0.055</c> power
    /// curve above the breakpoint, with the matching piecewise inverse.
    /// </summary>
    SrgbPiecewise,
}

/// <summary>
/// Selects the distance metric used for the k-means assignment step, the
/// nearest-color search, the feedback error, and the final remap. The same
/// metric MUST be used in all four places so the objective the centroid mean
/// minimises matches the assignment metric (see the calibration review's
/// "metric mismatch" finding).
/// </summary>
internal enum KMeansMetric
{
    /// <summary>
    /// The Phase-1 default: the perceptual over-black / over-white worst-case
    /// squared difference summed over RGB. See Spec 01 §3 and
    /// <see cref="FPixel.ColorDifferencePerceptual"/>.
    /// </summary>
    Perceptual,

    /// <summary>
    /// Plain squared Euclidean distance over all four (premultiplied,
    /// gamma-corrected RGB + linear A) channels
    /// (<see cref="System.Numerics.Vector4.DistanceSquared"/>). This is exactly
    /// the objective the weighted centroid mean minimises, so assignment and
    /// update are consistent by construction.
    /// </summary>
    Euclidean,
}

/// <summary>
/// Internal, process-wide engine tuning switches used to MEASURE deferred design
/// decisions (gamma transfer function and k-means metric) against the native
/// oracle during calibration. These deliberately default to the CURRENT Phase-1
/// behaviour so the public engine is unchanged until calibration picks a winner.
/// </summary>
/// <remarks>
/// <para>
/// These are NOT part of the public <see cref="SmushOptions"/> surface;
/// they are an internal calibration knob exposed via <c>InternalsVisibleTo</c>
/// to the calibration tool and the differential test harness only.
/// </para>
/// <para>
/// They are plain static fields (read once per quantize call). The calibration
/// tool runs each configuration sequentially on a single thread, which is the
/// only supported usage; concurrent quantization with differing settings is out
/// of scope.
/// </para>
/// </remarks>
internal static class EngineTuning
{
    /// <summary>
    /// Active gamma mode for <c>Gamma == 0</c>. Defaults to the Phase-1
    /// <see cref="GammaMode.PowerLaw2_2"/> behaviour. <c>volatile</c> so a write
    /// from the (single-threaded) calibration tool is visible to the parallel
    /// quantization workers that read it.
    /// </summary>
    public static volatile GammaMode GammaMode = GammaMode.PowerLaw2_2;

    /// <summary>
    /// Active k-means / nearest-color / remap metric. Defaults to the Phase-1
    /// <see cref="KMeansMetric.Perceptual"/> behaviour. <c>volatile</c> so a write
    /// from the (single-threaded) calibration tool is visible to the parallel
    /// quantization workers that read it.
    /// </summary>
    public static volatile KMeansMetric KMeansMetric = KMeansMetric.Perceptual;

    /// <summary>
    /// Calibration knob for the alpha colour-space (default <c>false</c>):
    /// when <c>true</c> the engine stores RGB premultiplied by linear alpha (the
    /// original Phase-1 behaviour); when <c>false</c> it keeps straight
    /// (non-premultiplied) gamma-corrected RGB. Black-box calibration against the
    /// native oracle showed premultiplication collapses RGB resolution in low-alpha
    /// regions and was the sole cause of the heavy-alpha green-channel gap; keeping
    /// RGB straight closes that gap (Alpha 1.56x -&gt; ~1.03x) with no regression on
    /// the opaque corpus, so straight is now the default. Reset by
    /// <see cref="Reset"/>.
    /// </summary>
    public static volatile bool PremultiplyAlpha = false;

    /// <summary>
    /// Resets all switches to the Phase-1 defaults. Calibration code should call
    /// this in a <c>finally</c> so a sweep never leaks state into later runs.
    /// </summary>
    public static void Reset()
    {
        GammaMode = GammaMode.PowerLaw2_2;
        KMeansMetric = KMeansMetric.Perceptual;
        PremultiplyAlpha = false;
    }
}
