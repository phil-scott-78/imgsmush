// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal;

/// <summary>
/// Selects how the engine linearises 8-bit channels when no user gamma is given
/// (<c>Gamma == 0</c>). A user-supplied <c>Gamma != 0</c> always uses a strict
/// power law and ignores this setting.
/// </summary>
internal enum GammaMode
{
    /// <summary>
    /// The default: a single power law with exponent 2.2.
    /// Forward <c>byte -&gt; float</c> is <c>(i / 255)^(1/2.2)</c>; the inverse is
    /// <c>v^2.2</c>. A well-understood sRGB approximation.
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
/// minimises matches the assignment metric.
/// </summary>
internal enum KMeansMetric
{
    /// <summary>
    /// The default: the perceptual over-black / over-white worst-case squared
    /// difference summed over RGB; see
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
/// Internal, process-wide tuning switches for the gamma transfer function and the
/// k-means metric. They default to the shipping behaviour.
/// </summary>
/// <remarks>
/// <para>
/// These are NOT part of the public <see cref="SmushOptions"/> surface; they are
/// exposed via <c>InternalsVisibleTo</c> to dev-only tooling.
/// </para>
/// <para>
/// They are plain static fields (read once per quantize call); set them only before
/// a quantize call, never concurrently with one.
/// </para>
/// </remarks>
internal static class EngineTuning
{
    /// <summary>
    /// Active gamma mode for <c>Gamma == 0</c>. Defaults to
    /// <see cref="GammaMode.PowerLaw2_2"/>. <c>volatile</c> so a write is visible to
    /// the parallel quantization workers that read it.
    /// </summary>
    public static volatile GammaMode GammaMode = GammaMode.PowerLaw2_2;

    /// <summary>
    /// Active k-means / nearest-color / remap metric. Defaults to
    /// <see cref="KMeansMetric.Perceptual"/>. <c>volatile</c> so a write is visible
    /// to the parallel quantization workers that read it.
    /// </summary>
    public static volatile KMeansMetric KMeansMetric = KMeansMetric.Perceptual;

    /// <summary>
    /// Alpha colour-space switch (default <c>false</c>): when <c>true</c> the engine
    /// stores RGB premultiplied by linear alpha (legacy); when <c>false</c> it keeps
    /// straight (non-premultiplied) gamma-corrected RGB, which preserves colour
    /// resolution in low-alpha regions and is the default. Reset by
    /// <see cref="Reset"/>.
    /// </summary>
    public static volatile bool PremultiplyAlpha = false;

    /// <summary>Resets all switches to their defaults.</summary>
    public static void Reset()
    {
        GammaMode = GammaMode.PowerLaw2_2;
        KMeansMetric = KMeansMetric.Perceptual;
        PremultiplyAlpha = false;
    }
}