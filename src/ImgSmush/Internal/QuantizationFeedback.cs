// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

using ImgSmush;

namespace ImgSmush.Internal;

/// <summary>
/// Selects the best palette from the median-cut and k-means candidates, computes
/// a quality score, and applies the <c>MinQuality</c> gate. See Spec 04 §5.
/// </summary>
internal static class QuantizationFeedback
{
    /// <summary>
    /// Scale applied to the total weighted error before the quality power curve.
    /// Calibrated against the native oracle so the reported quality tracks the
    /// oracle's <c>Quality</c> to within a few points across the corpus. Tunable.
    /// </summary>
    /// <remarks>
    /// The managed total weighted squared error lives in a much smaller numeric
    /// range than a raw normalized error (k-means drives it down to ~1e-4..1e-2),
    /// so the bare <c>1 - error^exp</c> curve read ~90+ for everything. Multiplying
    /// the error by <see cref="QualityErrorScale"/> first re-spreads it across the
    /// full <c>[0, 100]</c> band. CLEAN-ROOM NOTE: this value was fit purely by
    /// BLACK-BOX comparison of the oracle's reported <c>Quality</c> numbers against
    /// ImgSmush's own error metric -- no oracle source or internals were read or
    /// translated. See the calibration notes in the Phase-2 summary and Spec 04
    /// §5.2.
    /// </remarks>
    public const float QualityErrorScale = 325f;

    /// <summary>
    /// Exponent applied to the scaled error when mapping it to a 0..100 quality
    /// score via <c>1 - clamp((error*scale)^exp, 0, 1)</c> (best fit ~0.75).
    /// Tunable. CLEAN-ROOM NOTE: fit purely by BLACK-BOX comparison against the
    /// oracle's reported <c>Quality</c> numbers -- no oracle source or internals
    /// were read or translated.
    /// </summary>
    public const float QualityExponent = 0.75f;

    /// <summary>
    /// Compares two candidate palettes by total weighted error and returns the
    /// better one with its quality score.
    /// </summary>
    /// <param name="medianCutPalette">Raw median-cut palette.</param>
    /// <param name="medianCutError">Total weighted error of the median-cut palette.</param>
    /// <param name="kMeansPalette">Refined k-means palette.</param>
    /// <param name="kMeansError">Total weighted error of the k-means palette.</param>
    /// <param name="histogram">Weighted histogram items (read-only).</param>
    /// <param name="minQuality">Minimum acceptable quality, 0..100.</param>
    /// <returns>The chosen palette and its quality score.</returns>
    /// <exception cref="SmushException">
    /// Thrown when the achieved quality is below
    /// <paramref name="minQuality"/>.
    /// </exception>
    public static (FPixel[] BestPalette, int Quality) SelectBest(
        FPixel[] medianCutPalette,
        float medianCutError,
        FPixel[] kMeansPalette,
        float kMeansError,
        ReadOnlySpan<HistItem> histogram,
        int minQuality)
    {
        // §5.1: retain whichever candidate has the lower total weighted error.
        // Ties favor the median-cut palette (cheaper / no refinement artifacts).
        // Selection uses the UN-weighted error so it always picks the lowest-error
        // straight-RGB palette.
        FPixel[] bestPalette;
        if (medianCutError <= kMeansError)
        {
            bestPalette = medianCutPalette;
        }
        else
        {
            bestPalette = kMeansPalette;
        }

        // Quality is scored from the ALPHA-WEIGHTED error of the chosen palette so
        // that perceptually-invisible colour errors in transparent regions do not
        // depress the reported quality (see ComputeAlphaWeightedError). For fully
        // opaque images this equals the plain weighted error, so opaque quality is
        // unchanged.
        var bestMap = new NearestMap(bestPalette);
        float qualityError = KMeans.ComputeAlphaWeightedError(histogram, bestMap);

        int quality = ErrorToQuality(qualityError);

        // §5.3: honor MinQuality. Signal failure if the best achievable quality
        // is below the requested floor.
        if (quality < minQuality)
        {
            throw new SmushException(
                $"Quality {quality} is below MinQuality {minQuality}.",
                QuantizationFailureReason.QualityBelowMinimum);
        }

        return (bestPalette, quality);
    }

    /// <summary>
    /// Maps a total weighted squared error to a 0..100 quality score using the
    /// calibrated curve <c>1 - clamp((error*QualityErrorScale)^QualityExponent,
    /// 0, 1)</c>. The scale and exponent were fitted against the native oracle's
    /// reported <c>Quality</c> on the differential corpus (gradient, noise,
    /// two-tone, alpha) over MaxColors in {256,128,64,32,16}, both engines
    /// un-dithered; the fit lands within ~3 quality points on average (worst case
    /// the noisy image, where managed reads conservatively lower). See Spec 04
    /// §5.2 and the Phase-2 calibration summary.
    /// </summary>
    /// <param name="error">Total weighted squared error (weights sum to 1).</param>
    /// <returns>Quality in <c>[0, 100]</c>.</returns>
    public static int ErrorToQuality(float error)
    {
        // error is a weighted mean of squared perceptual distances; weights sum to
        // 1 so error in [0, 1]. K-means drives it into a narrow low band, so scale
        // it up before the power curve to re-spread the score across [0, 100].
        float normalizedError = Math.Clamp(error, 0f, 1f);
        float scaled = MathF.Pow(normalizedError * QualityErrorScale, QualityExponent);
        float qualityF = 1f - Math.Clamp(scaled, 0f, 1f);
        int quality = (int)Math.Round(qualityF * 100f, MidpointRounding.AwayFromZero);
        return Math.Clamp(quality, 0, 100);
    }
}
